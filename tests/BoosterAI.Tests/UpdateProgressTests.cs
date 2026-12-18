using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The self-update's phases (#331): download progress with and without Content-Length, stall and network errors,
/// the install phase, Restarting, Try again and the marker that the start after the restart reads. Every request
/// goes to an in-memory handler and the helper is a fake; nothing is downloaded, installed or started.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class UpdateProgressTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-update-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public UpdateProgressTests()
    {
        Directory.CreateDirectory(_root);
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        Directory.Delete(_root, recursive: true);
    }

    private static readonly string Rid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64"; // UpdateViewModel.Platform is x64 in tests (#618)
    private static readonly AppVersion Next = new(9, 1, 0, "");

    private static ReleaseInfo Release(string archiveName = "BoosterAI-9.1.0-linux-x64.tar.gz") => new("v9.1.0", Next, false, UpdateLogic.ReleasesPage,
    [
        new(archiveName, "https://github.com/solwation/booster-ai/releases/download/v9.1.0/" + archiveName),
        new(UpdateLogic.SumsName, "https://github.com/solwation/booster-ai/releases/download/v9.1.0/SHA256SUMS"),
    ]);

    private static byte[] Tarball(int padding)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.NoCompression, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax))
        {
            // Random bytes do not compress, so the archive is about `padding` bytes and arrives in several chunks.
            var body = new byte[padding];
            new Random(331).NextBytes(body);
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "BoosterAI-9.1.0-linux-x64/BoosterAI") { DataStream = new MemoryStream(body) });
        }
        return ms.ToArray();
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(handle(request));
    }

    /// <summary>A stream that cannot seek, so StreamContent sends no Content-Length; optional delays or gates per read.</summary>
    private sealed class SlowStream(byte[] data, Func<int, TimeSpan>? delay = null, int chunk = 16384, Func<int, Task?>? gate = null) : Stream
    {
        private int _pos, _reads;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = _reads++;
            if (delay?.Invoke(read) is { } d && d > TimeSpan.Zero) await Task.Delay(d, ct);
            if (gate?.Invoke(read) is { } g) await g.WaitAsync(ct);
            var n = Math.Min(Math.Min(buffer.Length, chunk), data.Length - _pos);
            data.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Recorder : IProgress<UpdateProgress>
    {
        public readonly List<UpdateProgress> Reports = [];
        public readonly TaskCompletionSource StalledSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Report(UpdateProgress value)
        {
            lock (Reports) Reports.Add(value);
            if (value.Stalled) StalledSeen.TrySetResult();
        }
    }

    private static UpdateClient Client(byte[] archive, bool contentLength, string? sumsOverride = null, Func<int, TimeSpan>? delay = null) =>
        new(new HttpClient(new Handler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/SHA256SUMS", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sumsOverride ?? UpdateLogic.Sha256Hex(new MemoryStream(archive)) + "  BoosterAI-9.1.0-linux-x64.tar.gz\n"),
                };
            HttpContent content = contentLength ? new ByteArrayContent(archive) : new StreamContent(new SlowStream(archive, delay));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        })));

    [Fact]
    public async Task DownloadReportsShareAndSizeWithContentLength()
    {
        var archive = Tarball(200_000);
        var progress = new Recorder();
        var staged = Path.Combine(_root, "BoosterAI.new");
        await Client(archive, contentLength: true).StageAsync(Release(), Release().Assets[0], windows: false, Path.Combine(_root, "work"), staged, progress);

        var downloads = progress.Reports.Where(r => r.Phase == UpdatePhase.Downloading).ToList();
        Assert.True(downloads.Count >= 3, $"{downloads.Count} reports");
        Assert.All(downloads, r => Assert.Equal(archive.Length, r.Total));
        Assert.Equal(0, downloads[0].Received);
        Assert.Equal(archive.Length, downloads[^1].Received);
        Assert.Equal(100, downloads[^1].Percent);
        Assert.True(downloads.Zip(downloads.Skip(1)).All(p => p.Second.Received >= p.First.Received));
        // The install phase (checksum and extraction) follows the download, once.
        Assert.Equal(UpdatePhase.Installing, progress.Reports[^1].Phase);
        Assert.Single(progress.Reports, r => r.Phase == UpdatePhase.Installing);
        Assert.True(File.Exists(staged));
    }

    [Fact]
    public async Task DownloadWithoutContentLengthReportsTheAmountOnly()
    {
        var archive = Tarball(100_000);
        var progress = new Recorder();
        await Client(archive, contentLength: false).StageAsync(Release(), Release().Assets[0], windows: false, Path.Combine(_root, "work"),
            Path.Combine(_root, "BoosterAI.new"), progress);

        var downloads = progress.Reports.Where(r => r.Phase == UpdatePhase.Downloading).ToList();
        Assert.All(downloads, r => { Assert.Null(r.Total); Assert.Null(r.Percent); });
        Assert.Equal(archive.Length, downloads[^1].Received);
        Assert.Equal(UpdatePhase.Installing, progress.Reports[^1].Phase);
    }

    [Fact]
    public async Task AStalledDownloadIsReportedAndThenRecovers()
    {
        var archive = Tarball(60_000);
        var progress = new Recorder();
        var client = new UpdateClient(new HttpClient()) { StallAfter = TimeSpan.FromMilliseconds(100), StallPoll = TimeSpan.FromMilliseconds(20) };

        // The second read waits until the stall is reported (at most 30 s) instead of a fixed time, so on a busy machine
        // its bytes cannot arrive before the first poll after StallAfter (#668).
        await client.CopyWithProgressAsync(new SlowStream(archive, gate: i => i == 1 ? Task.WhenAny(progress.StalledSeen.Task, Task.Delay(TimeSpan.FromSeconds(30))) : null),
            Stream.Null, null, progress);

        var stalled = progress.Reports.FindIndex(r => r.Stalled);
        Assert.True(stalled > 0, "no stalled report");
        // Bytes arriving again clear it.
        Assert.False(progress.Reports[^1].Stalled);
        Assert.Equal(archive.Length, progress.Reports[^1].Received);
    }

    [Fact]
    public async Task ADownloadThatNeverResumesFailsWithANetworkError()
    {
        var client = new UpdateClient(new HttpClient()) { StallAfter = TimeSpan.FromMilliseconds(50), GiveUpAfter = TimeSpan.FromMilliseconds(250), StallPoll = TimeSpan.FromMilliseconds(20) };
        var progress = new Recorder();
        var e = await Assert.ThrowsAsync<UpdateException>(() =>
            client.CopyWithProgressAsync(new SlowStream(new byte[100], i => i == 1 ? TimeSpan.FromHours(1) : TimeSpan.Zero, chunk: 10), Stream.Null, 100, progress));
        Assert.Equal(Loc.Format("update.error.network", Loc.Get("update.error.timeout")), e.Message);
        Assert.Contains(progress.Reports, r => r.Stalled);
    }

    [Fact]
    public async Task AGiveUpReportsTheStallFirstEvenWhenThePollWakesLate()
    {
        // The first poll wakes only after GiveUpAfter, as on a busy machine (#668): the stall is still reported before the error.
        var client = new UpdateClient(new HttpClient()) { StallAfter = TimeSpan.FromMilliseconds(50), GiveUpAfter = TimeSpan.FromMilliseconds(100), StallPoll = TimeSpan.FromMilliseconds(300) };
        var progress = new Recorder();
        await Assert.ThrowsAsync<UpdateException>(() =>
            client.CopyWithProgressAsync(new SlowStream(new byte[100], i => i == 1 ? TimeSpan.FromHours(1) : TimeSpan.Zero, chunk: 10), Stream.Null, 100, progress));
        Assert.True(progress.Reports[^1].Stalled, "no stalled report before the error");
        Assert.Equal(10, progress.Reports[^1].Received);
    }

    [Fact]
    public async Task ATruncatedDownloadFails()
    {
        var e = await Assert.ThrowsAsync<UpdateException>(() =>
            new UpdateClient(new HttpClient()).CopyWithProgressAsync(new MemoryStream(new byte[1000]), Stream.Null, 1_048_576 * 2L, null));
        Assert.StartsWith("nätverksfel: nedladdningen avbröts efter 0,0 av 2,0 MB", e.Message);
    }

    [Fact]
    public async Task AWrongChecksumFailsBeforeExtracting()
    {
        var progress = new Recorder();
        var staged = Path.Combine(_root, "BoosterAI.new");
        var e = await Assert.ThrowsAsync<UpdateException>(() => Client(Tarball(1000), true, new string('0', 64) + "  BoosterAI-9.1.0-linux-x64.tar.gz\n")
            .StageAsync(Release(), Release().Assets[0], false, Path.Combine(_root, "work"), staged, progress));
        Assert.Equal(Loc.Format("update.error.checksum", "BoosterAI-9.1.0-linux-x64.tar.gz"), e.Message);
        Assert.False(File.Exists(staged));
    }

    [Fact]
    public async Task NetworkAndServerErrorsGiveAReason()
    {
        var down = new UpdateClient(new HttpClient(new Handler(_ => throw new HttpRequestException("No such host is known."))));
        var e = await Assert.ThrowsAsync<UpdateException>(() => down.StageAsync(Release(), Release().Assets[0], false, Path.Combine(_root, "w1"), Path.Combine(_root, "a")));
        Assert.Equal("nätverksfel: No such host is known.", e.Message);

        var missing = new UpdateClient(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        e = await Assert.ThrowsAsync<UpdateException>(() => missing.StageAsync(Release(), Release().Assets[0], false, Path.Combine(_root, "w2"), Path.Combine(_root, "b")));
        Assert.Equal("servern svarade 404 för SHA256SUMS", e.Message);
    }

    [Fact]
    public void SizesUseTheUiLanguage()
    {
        Assert.Equal("12,4", UpdateClient.Size(13_002_342));
        Loc.Use("en");
        Assert.Equal("48.0", UpdateClient.Size(50_331_648));
    }

    // ---- UpdateViewModel phases ----

    private sealed class FakeSteps(string marker) : IUpdateSteps
    {
        public bool IsInstalledCopy => true;
        public Func<string> GetMarkerFile { get; set; } = () => marker;
        public string MarkerFile => GetMarkerFile();
        public Func<IProgress<UpdateProgress>, Task> Stage { get; set; } = _ => Task.CompletedTask;
        public Action Launched { get; set; } = () => { };
        public int Stages;
        public Task StageAsync(ReleaseInfo release, ReleaseAsset asset, IProgress<UpdateProgress> progress) { Stages++; return Stage(progress); }
        public void Launch(ReleaseInfo release) => Launched();
    }

    private (UpdateViewModel vm, FakeSteps steps) Offered()
    {
        var steps = new FakeSteps(Path.Combine(_root, UpdateMarker.FileName));
        var vm = new UpdateViewModel(new AppConfig(), () => { }, steps) { Marshal = a => a() };
        vm.Offer(Release($"BoosterAI-9.1.0-{Rid}{(Rid.StartsWith("win-") ? ".zip" : ".tar.gz")}"), installedCopy: true);
        Assert.True(vm.ShowInstall);
        return (vm, steps);
    }

    private sealed record Snap(UpdateBarPhase Phase, string Text, string ProgressText, bool Indeterminate, double Value, bool AnyButton);

    private static Snap Take(UpdateViewModel vm) => new(vm.Phase, vm.Text, vm.ProgressText, vm.ProgressIndeterminate, vm.ProgressValue,
        vm.ShowInstall || vm.ShowRetry || vm.ShowPage || vm.ShowDismiss || vm.ShowClose);

    [Fact]
    public async Task WslInstallationBlocksAppStagingAndRestart()
    {
        var (vm, steps) = Offered();
        vm.MayInstall = () => false;
        Assert.False(await vm.InstallAsync());
        Assert.Equal(0, steps.Stages);
        Assert.False(vm.IsBusy);
        Assert.False(File.Exists(steps.MarkerFile));
        vm.MayInstall = () => true;
        Assert.True(await vm.InstallAsync());
        Assert.Equal(1, steps.Stages);
    }

    [Fact]
    public async Task InstallMovesThroughDownloadInstallAndRestart()
    {
        var (vm, steps) = Offered();
        var snaps = new List<Snap>();
        var markerAtLaunch = false;
        steps.Stage = p =>
        {
            p.Report(new UpdateProgress(UpdatePhase.Downloading, 0, 50_331_648, false));
            snaps.Add(Take(vm));
            p.Report(new UpdateProgress(UpdatePhase.Downloading, 13_002_342, 50_331_648, false));
            snaps.Add(Take(vm));
            p.Report(new UpdateProgress(UpdatePhase.Downloading, 13_002_342, 50_331_648, true));
            snaps.Add(Take(vm));
            p.Report(new UpdateProgress(UpdatePhase.Installing, 0, null, false));
            snaps.Add(Take(vm));
            return Task.CompletedTask;
        };
        steps.Launched = () => markerAtLaunch = File.Exists(steps.MarkerFile);

        Assert.True(await vm.InstallAsync());

        Assert.Equal(UpdateBarPhase.Downloading, snaps[0].Phase);
        Assert.Equal("Laddar ned version 9.1.0 …", snaps[0].Text);
        Assert.False(snaps[0].AnyButton);
        Assert.Equal("26 % · 12,4 av 48,0 MB", snaps[1].ProgressText);
        Assert.False(snaps[1].Indeterminate);
        Assert.Equal(13_002_342 * 100.0 / 50_331_648, snaps[1].Value, 3);
        Assert.Equal("Nedladdningen av version 9.1.0 står still – väntar på nätverket …", snaps[2].Text);
        Assert.Equal(UpdateBarPhase.Installing, snaps[3].Phase);
        Assert.StartsWith("Installerar version 9.1.0", snaps[3].Text);
        Assert.True(snaps[3].Indeterminate);
        Assert.Equal("", snaps[3].ProgressText);

        Assert.True(markerAtLaunch, "the marker is written before the helper starts");
        Assert.Equal(UpdateBarPhase.Restarting, vm.Phase);
        Assert.Equal("Startar om med version 9.1.0 …", vm.Text);
        Assert.True(vm.ShowProgress && vm.ProgressIndeterminate);
        Assert.False(Take(vm).AnyButton);
        Assert.False(await vm.InstallAsync()); // busy: a second click does nothing
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MainWindowUpdateFlushesPlacementBeforeStartingHelper(bool fullScreen, bool minimized)
    {
        var config = ConfigStore.PathOnDisk;
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        var file = Path.Combine(_root, "main-window.json");
        var saved = new MainWindowSize();
        saved.Save(file);
        MainWindow? window = null;
        var steps = new FakeSteps(Path.Combine(_root, UpdateMarker.FileName));
        MainWindowSize? atLaunch = null;
        steps.Launched = () => atLaunch = MainWindowSize.Read(file);
        steps.Stage = _ => Task.Delay(50); // never done at once: the rest of the install comes back through the UI thread's queue (#540)
        try
        {
            Assert.True(await UiSession.RunAsync(() =>
            {
                var vm = new MainViewModel(new AppConfig { CloseButton = CloseButtonPolicy.Exit }, steps);
                vm.Update.Offer(Release($"BoosterAI-9.1.0-{Rid}{(Rid.StartsWith("win-") ? ".zip" : ".tar.gz")}"), installedCopy: true);
                window = new MainWindow(vm);
                window.RememberSize(file);
                window.Show();
                // Change mode in the same dispatcher callback that launches the helper.
                // The deferred placement timer cannot write until that callback returns.
                steps.GetMarkerFile = () =>
                {
                    window.WindowState = Avalonia.Controls.WindowState.Maximized;
                    if (fullScreen) window.ToggleFullScreen();
                    if (minimized) window.WindowState = Avalonia.Controls.WindowState.Minimized;
                    return Path.Combine(_root, UpdateMarker.FileName);
                };
                return window.InstallAvailableAppUpdateAsync();
            }));
            Assert.NotNull(atLaunch);
            Assert.True(atLaunch.Maximized);
            Assert.Equal(fullScreen, atLaunch.FullScreen);
            Assert.Equal(saved.Width, atLaunch.Width);
            Assert.Equal(saved.Height, atLaunch.Height);
        }
        finally
        {
            if (window is not null) UiSession.Run(window.Close);
            ConfigStore.UseFile(config);
        }
    }

    [Fact]
    public async Task UnknownSizeShowsAnIndeterminateBarWithTheAmount()
    {
        var (vm, steps) = Offered();
        Snap? snap = null;
        steps.Stage = p =>
        {
            p.Report(new UpdateProgress(UpdatePhase.Downloading, 13_002_342, null, false));
            snap = Take(vm);
            return Task.CompletedTask;
        };
        await vm.InstallAsync();
        Assert.True(snap!.Indeterminate);
        Assert.Equal("12,4 MB nedladdat", snap.ProgressText);
    }

    [Fact]
    public async Task AFailureShowsTheReasonAndTryAgainWorks()
    {
        var (vm, steps) = Offered();
        steps.Stage = p =>
        {
            p.Report(new UpdateProgress(UpdatePhase.Downloading, 10, 100, false));
            throw new UpdateException(Loc.Format("update.error.checksum", "BoosterAI-9.1.0.tar.gz"));
        };
        Assert.False(await vm.InstallAsync());
        Assert.Equal(UpdateBarPhase.Failed, vm.Phase);
        Assert.True(vm.Failed);
        Assert.Equal("Uppdateringen misslyckades: checksumman för BoosterAI-9.1.0.tar.gz stämmer inte", vm.Text);
        Assert.True(vm.ShowRetry && vm.ShowPage && vm.ShowDismiss);
        Assert.False(vm.ShowInstall || vm.ShowProgress);
        Assert.False(File.Exists(steps.MarkerFile));
        // A late report after the failure changes nothing.
        vm.Apply(new UpdateProgress(UpdatePhase.Downloading, 50, 100, false));
        Assert.Equal(UpdateBarPhase.Failed, vm.Phase);

        steps.Stage = _ => Task.CompletedTask;
        Assert.True(await vm.InstallAsync());
        Assert.Equal(2, steps.Stages);
        Assert.Equal(UpdateBarPhase.Restarting, vm.Phase);
    }

    [Fact]
    public async Task AHelperThatCannotStartFailsAndRemovesTheMarker()
    {
        var (vm, steps) = Offered();
        steps.Launched = () => throw new UpdateException(Loc.Format("update.error.helper", "powershell.exe"));
        Assert.False(await vm.InstallAsync());
        Assert.Equal("Uppdateringen misslyckades: kunde inte starta powershell.exe", vm.Text);
        Assert.True(vm.ShowRetry);
        Assert.False(File.Exists(steps.MarkerFile));
    }

    // ---- The start after the restart ----

    private UpdateViewModel Fresh(out string marker)
    {
        marker = Path.Combine(_root, UpdateMarker.FileName);
        return new UpdateViewModel(new AppConfig(), () => { }, new FakeSteps(marker));
    }

    [Fact]
    public async Task TheNewVersionConfirmsTheUpdateOnceForAFewSeconds()
    {
        var vm = Fresh(out var marker);
        vm.ConfirmationTime = TimeSpan.FromMilliseconds(150);
        new UpdateMarker("0.65.0", "9.1.0", DateTime.UtcNow).Write(marker);

        Assert.Equal(RestartOutcome.Updated, vm.ShowRestartResult(Next, DateTime.UtcNow));
        Assert.True(vm.IsVisible && vm.IsUpdated && vm.ShowClose);
        Assert.Equal("Uppdaterad till version 9.1.0.", vm.Text);
        Assert.False(vm.Failed || vm.ShowInstall || vm.ShowDismiss || vm.ShowProgress);
        Assert.False(File.Exists(marker));

        for (var i = 0; i < 100 && vm.IsVisible; i++) await Task.Delay(20);
        Assert.False(vm.IsVisible);
        // The next start (no marker) says nothing.
        Assert.Equal(RestartOutcome.None, Fresh(out _).ShowRestartResult(Next, DateTime.UtcNow));
    }

    [Fact]
    public void ANormalStartShowsNothing()
    {
        var vm = Fresh(out _);
        Assert.Equal(RestartOutcome.None, vm.ShowRestartResult(Next, DateTime.UtcNow));
        Assert.False(vm.IsVisible);
    }

    [Fact]
    public void TheOldVersionStartingAgainSaysTheUpdateDidNotGoThrough()
    {
        var vm = Fresh(out var marker);
        new UpdateMarker("0.65.0", "9.1.0", DateTime.UtcNow).Write(marker);
        var old = new AppVersion(0, 65, 0, "");

        Assert.Equal(RestartOutcome.NotApplied, vm.ShowRestartResult(old, DateTime.UtcNow));
        Assert.True(vm.IsVisible && vm.Failed);
        Assert.StartsWith("Uppdateringen till version 9.1.0 gick inte igenom – version 0.65.0 startade igen.", vm.Text);
        Assert.True(vm.ShowClose && vm.ShowPage);
        Assert.False(vm.ShowRetry);
        Assert.False(File.Exists(marker));

        // Once the check finds the release again, the notice stays and offers Try again.
        vm.Offer(Release($"BoosterAI-9.1.0-{Rid}{(Rid.StartsWith("win-") ? ".zip" : ".tar.gz")}"), installedCopy: true);
        Assert.StartsWith("Uppdateringen till version 9.1.0 gick inte igenom", vm.Text);
        Assert.True(vm.ShowRetry && vm.ShowDismiss);
        Assert.False(vm.ShowClose || vm.ShowInstall);
    }

    [Theory]
    [InlineData("9.1.0", "9.1.0", 0, RestartOutcome.Updated)]
    [InlineData("9.1.0", "9.2.0", 0, RestartOutcome.Updated)]
    [InlineData("9.1.0", "9.0.5", 0, RestartOutcome.NotApplied)]
    [InlineData("9.1.0", "9.0.5", 3, RestartOutcome.None)]   // stale: the restart never happened
    [InlineData("9.1.0", "0.0.0", 0, RestartOutcome.None)]   // a local build
    [InlineData("junk", "9.1.0", 0, RestartOutcome.None)]
    public void OutcomeDependsOnTheRunningVersionAndAge(string to, string current, int daysOld, RestartOutcome expected)
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, RestartCheck.Outcome(new UpdateMarker("9.0.5", to, now.AddDays(-daysOld)), AppVersion.Parse(current)!, now));
        Assert.Equal(RestartOutcome.None, RestartCheck.Outcome(null, AppVersion.Parse(current)!, now));
    }

    [Fact]
    public void AnUnreadableMarkerIsRemovedSilently()
    {
        var file = Path.Combine(_root, UpdateMarker.FileName);
        File.WriteAllText(file, "{ not json");
        Assert.Null(UpdateMarker.Take(file));
        Assert.False(File.Exists(file));
        var at = new DateTime(2026, 11, 29, 8, 30, 0, DateTimeKind.Utc);
        new UpdateMarker("0.65.0", "0.66.0", at).Write(file);
        Assert.Equal(new UpdateMarker("0.65.0", "0.66.0", at), UpdateMarker.Take(file));
    }
}
