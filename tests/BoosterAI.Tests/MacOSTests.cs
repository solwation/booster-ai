using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The macOS preview (#618): release asset choice, the update bar, Terminal tabs, voice and the .app packaging inputs.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class MacOSTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public MacOSTests() => Loc.Use("en");

    public void Dispose() => Loc.Use(_language);

    private static readonly AppVersion V = new(0, 114, 0, "");

    private static readonly ReleaseAsset[] Assets =
    [
        new("BoosterAI-0.114.0-linux-x64.tar.gz", "https://x/l"),
        new("BoosterAI-0.114.0-win-x64.zip", "https://x/w"),
        new("BoosterAI-Setup-0.114.0-win-x64.exe", "https://x/setup"),
        new("BoosterAI-0.114.0-osx-arm64.zip", "https://x/ma"),
        new("BoosterAI-0.114.0-osx-x64.zip", "https://x/mx"),
        new("SHA256SUMS", "https://x/s"),
    ];

    [Theory]
    [InlineData(true, Architecture.X64, false, "win-x64")]
    [InlineData(false, Architecture.X64, false, "linux-x64")]
    [InlineData(false, Architecture.Arm64, true, "osx-arm64")]
    [InlineData(false, Architecture.X64, true, "osx-x64")]
    [InlineData(false, Architecture.Arm64, false, null)]
    [InlineData(false, Architecture.X86, true, null)]
    public void RuntimeIdNamesThePublishedBuild(bool windows, Architecture arch, bool macOS, string? rid) =>
        Assert.Equal(rid, UpdateLogic.RuntimeId(windows, arch, macOS));

    [Theory]
    [InlineData("win-x64", "BoosterAI-0.114.0-win-x64.zip")]
    [InlineData("linux-x64", "BoosterAI-0.114.0-linux-x64.tar.gz")]
    [InlineData("osx-arm64", "BoosterAI-0.114.0-osx-arm64.zip")]
    [InlineData("osx-x64", "BoosterAI-0.114.0-osx-x64.zip")]
    public void EachPlatformPicksOnlyItsOwnAsset(string rid, string expected) =>
        Assert.Equal(expected, UpdateLogic.SelectAsset(Assets, V, rid)?.Name);

    [Fact]
    public void AnIntelMacNoLongerTakesTheLinuxBuild() =>
        Assert.DoesNotContain("linux", UpdateLogic.SelectAsset(Assets, V, UpdateLogic.RuntimeId(false, Architecture.X64, macOS: true))!.Name);

    [Theory]
    [InlineData("/Applications/BoosterAI.app/Contents/MacOS/BoosterAI", "/Applications/BoosterAI.app")]
    [InlineData("/Users/me/Applications/Booster AI's.app/Contents/MacOS/BoosterAI", "/Users/me/Applications/Booster AI's.app")]
    [InlineData("/Users/me/Downloads/BoosterAI.app/Contents/MacOS/BoosterAI", "/Users/me/Downloads/BoosterAI.app")]
    [InlineData("/private/var/folders/x/T/AppTranslocation/1234/d/BoosterAI.app/Contents/MacOS/BoosterAI", null)]
    [InlineData("/Users/me/booster-ai/src/BoosterAI/bin/Release/net10.0/BoosterAI", null)]
    [InlineData("/Applications/BoosterAI/Contents/MacOS/BoosterAI", null)]
    [InlineData("/.app/Contents/MacOS/BoosterAI", null)]
    [InlineData("/Applications/../tmp/BoosterAI.app/Contents/MacOS/BoosterAI", null)]
    [InlineData("Applications/BoosterAI.app/Contents/MacOS/BoosterAI", null)]
    [InlineData("/usr/local/share/dotnet/dotnet", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void MacUpdatesTheBundleItRunsFrom(string? processPath, string? bundle) =>
        Assert.Equal(bundle, UpdateLogic.MacAppBundle(processPath));

    [Theory]
    [InlineData("/Applications/BoosterAI.app", "/Applications")]
    [InlineData("/Users/me/Applications/BoosterAI.app/", "/Users/me/Applications")]
    [InlineData("/BoosterAI.app", "/")]
    public void MacAppFolderIsWhereTheNewAppIsStaged(string bundle, string folder) =>
        Assert.Equal(folder, UpdateLogic.MacAppFolder(bundle));

    [Theory]
    [InlineData("BoosterAI-0.114.0-osx-arm64.zip", true)]
    [InlineData("BoosterAI-0.114.0-osx-x64.zip", true)]
    [InlineData("BoosterAI-0.114.0-win-x64.zip", false)]
    [InlineData("BoosterAI-0.114.0-linux-x64.tar.gz", false)]
    [InlineData("SHA256SUMS", false)]
    public void OnlyTheOsxZipUnpacksAnApp(string name, bool mac) => Assert.Equal(mac, UpdateLogic.IsMacAsset(name));

    [Fact]
    public void StagingPathsAreTheSameOnEveryPlatform()
    {
        Assert.Equal(["/Applications/BoosterAI.app.new", "/Applications/BoosterAI.app.new.part", "/Applications/BoosterAI.app.old"],
            UpdateLogic.StagingPaths("/Applications/BoosterAI.app"));
        Assert.Equal(["/home/u/.local/bin/BoosterAI.new", "/home/u/.local/bin/BoosterAI.new.part", "/home/u/.local/bin/BoosterAI.old"],
            UpdateLogic.StagingPaths("/home/u/.local/bin/BoosterAI"));
    }

    [Fact]
    public void MacHelperWaitsClearsQuarantineSwapsAndOpensTheApp()
    {
        var s = UpdateLogic.MacHelper(4242, "/Applications/Booster AI's.app", "/Applications/Booster AI's.app.new", "/c/update.log", relaunch: true);
        Assert.StartsWith("#!/bin/bash\n", s);
        Assert.Contains("kill -0 4242", s);
        Assert.Contains(@"target='/Applications/Booster AI'\''s.app'", s);
        Assert.Contains("xattr -dr com.apple.quarantine \"$staged\"", s);
        // The old bundle is moved aside, then restored when the new one cannot be moved in.
        Assert.Contains("mv -- \"$target\" \"$old\"", s);
        Assert.Contains("mv -- \"$old\" \"$target\"", s);
        Assert.Contains("open \"$target\"", s);
        Assert.DoesNotContain("date -I", s); // BSD date on macOS has no -I
        Assert.DoesNotContain("setsid", s); // macOS has no setsid
        Assert.DoesNotContain("open ", UpdateLogic.MacHelper(1, "/a.app", "/a.app.new", "/l", relaunch: false));
    }

    private sealed class InstalledSteps : IUpdateSteps
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "bs-mac-" + Guid.NewGuid().ToString("N"));
        public InstalledSteps() => Directory.CreateDirectory(_dir);
        public bool IsInstalledCopy => true;
        public string MarkerFile => Path.Combine(_dir, UpdateMarker.FileName);
        public List<string> Staged { get; } = [];
        public int Launched { get; private set; }
        public Exception? Fail { get; init; }
        public Task StageAsync(ReleaseInfo release, ReleaseAsset asset, IProgress<UpdateProgress> progress)
        {
            Staged.Add(asset.Name);
            return Fail is { } e ? Task.FromException(e) : Task.CompletedTask;
        }
        public void Launch(ReleaseInfo release) => Launched++;
        public void Delete() => TestFolder.Delete(_dir);
    }

    private static ReleaseInfo Release => new("v0.114.0", V, false, UpdateLogic.ReleasesPage, Assets);

    [Fact]
    public async Task TheUpdateBarOnMacOSInstallsTheMacPackage()
    {
        var steps = new InstalledSteps();
        try
        {
            var vm = new UpdateViewModel(new AppConfig(), () => { }, steps) { MacOS = true, Marshal = a => a() };
            vm.LatestSource = _ => Task.FromResult<ReleaseInfo?>(null);
            vm.Offer(Release, installedCopy: true);
            Assert.True(vm.CanInstall);
            Assert.True(vm.ShowInstall);
            Assert.Equal(Loc.Format("update.available", V), vm.Text);
            Assert.True(await vm.InstallAsync());
            // x64 in tests (UpdateViewModel.Platform), so the Intel package is staged.
            Assert.Equal(["BoosterAI-0.114.0-osx-x64.zip"], steps.Staged);
            Assert.Equal(1, steps.Launched);
        }
        finally { steps.Delete(); }
    }

    [Fact]
    public void AMacCopyThatCannotReplaceItselfNamesThePackage()
    {
        var steps = new InstalledSteps();
        try
        {
            var vm = new UpdateViewModel(new AppConfig(), () => { }, steps) { MacOS = true };
            vm.Offer(Release, installedCopy: false);
            Assert.False(vm.CanInstall);
            Assert.True(vm.ShowPage);
            Assert.Equal(Loc.Format("update.manual.mac", V, "BoosterAI-0.114.0-osx-x64.zip"), vm.Text);
            Assert.Contains("Applications", vm.Text);
        }
        finally { steps.Delete(); }
    }

    [Fact]
    public async Task APermissionErrorOnMacOSShowsTheManualWay()
    {
        var steps = new InstalledSteps
        {
            Fail = new UpdateException(Loc.Format("update.error.macPermission", "/Applications", "BoosterAI-0.114.0-osx-x64.zip")),
        };
        try
        {
            var vm = new UpdateViewModel(new AppConfig(), () => { }, steps) { MacOS = true, Marshal = a => a() };
            vm.LatestSource = _ => Task.FromResult<ReleaseInfo?>(null);
            vm.Offer(Release, installedCopy: true);
            Assert.False(await vm.InstallAsync());
            Assert.Equal(UpdateBarPhase.Failed, vm.Phase);
            Assert.True(vm.ShowPage);
            Assert.Contains("/Applications", vm.Text);
            Assert.Contains("BoosterAI-0.114.0-osx-x64.zip", vm.Text);
            Assert.Equal(0, steps.Launched);
        }
        finally { steps.Delete(); }
    }

    [Fact]
    public void TheSwedishPermissionMessageNamesTheManualWay()
    {
        Loc.Use("sv");
        var text = Loc.Format("update.error.macPermission", "/Applications", "BoosterAI-0.114.0-osx-arm64.zip");
        Assert.Contains("får inte skriva i /Applications", text);
        Assert.Contains("Hämta BoosterAI-0.114.0-osx-arm64.zip från releasesidan", text);
    }

    [Fact]
    public void TheUpdateBarElsewhereStillInstalls()
    {
        var steps = new InstalledSteps();
        try
        {
            var vm = new UpdateViewModel(new AppConfig(), () => { }, steps) { MacOS = false };
            vm.Offer(Release, installedCopy: true);
            Assert.True(vm.CanInstall);
            Assert.Equal(Loc.Format("update.available", V), vm.Text);
        }
        finally { steps.Delete(); }
    }

    /// <summary>A release zip laid out as tools/package.sh makes it: BoosterAI.app with Info.plist and the executable.</summary>
    internal static string MacZip(string dir, string body, params string[] extra)
    {
        var archive = Path.Combine(dir, "BoosterAI-0.114.0-osx-arm64.zip");
        using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
        void Add(string name, string text, int mode)
        {
            var e = zip.CreateEntry(name);
            e.ExternalAttributes = mode << 16;
            using var w = new StreamWriter(e.Open());
            w.Write(text);
        }
        Add("BoosterAI.app/Contents/Info.plist", "<plist/>", 0b110_100_100);
        Add("BoosterAI.app/Contents/MacOS/BoosterAI", body, 0b110_100_100); // mode lost, as after the release artifact download
        foreach (var name in extra) Add(name, "evil", 0b110_100_100);
        return archive;
    }

    [Fact]
    public void ExtractAppWritesOnlyTheBundle()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bs-mac-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var archive = MacZip(dir, "#!/bin/sh\necho new\n", "../escape.txt", "BoosterAI.app/../../escape2.txt", "Other.app/x");
            var staged = Path.Combine(dir, "BoosterAI.app.new");
            Directory.CreateDirectory(staged); // a leftover from an earlier attempt is replaced
            File.WriteAllText(Path.Combine(staged, "stale"), "");
            UpdateClient.ExtractApp(archive, staged);
            Assert.Equal("#!/bin/sh\necho new\n", File.ReadAllText(Path.Combine(staged, "Contents", "MacOS", "BoosterAI")));
            Assert.True(File.Exists(Path.Combine(staged, "Contents", "Info.plist")));
            Assert.False(File.Exists(Path.Combine(staged, "stale")));
            Assert.False(Directory.Exists(staged + ".part"));
            Assert.False(File.Exists(Path.Combine(dir, "escape.txt")));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(dir)!, "escape.txt")));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(dir)!, "escape2.txt")));
            Assert.False(Directory.Exists(Path.Combine(staged, "x")));
            if (!OperatingSystem.IsWindows())
                Assert.True(File.GetUnixFileMode(Path.Combine(staged, "Contents", "MacOS", "BoosterAI")).HasFlag(UnixFileMode.UserExecute));
        }
        finally { TestFolder.Delete(dir); }
    }

    [Fact]
    public void AZipWithoutTheAppFails()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bs-mac-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var archive = Path.Combine(dir, "BoosterAI-0.114.0-osx-arm64.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create)) zip.CreateEntry("BoosterAI.app/Contents/Info.plist");
            var staged = Path.Combine(dir, "BoosterAI.app.new");
            Assert.Throws<UpdateException>(() => UpdateClient.ExtractApp(archive, staged));
            Assert.False(Directory.Exists(staged));
            Assert.False(Directory.Exists(staged + ".part"));
        }
        finally { TestFolder.Delete(dir); }
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void AFolderWithoutWriteAccessGivesTheManualWay()
    {
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;
        var dir = Path.Combine(Path.GetTempPath(), "bs-mac-" + Guid.NewGuid().ToString("N"));
        var apps = Path.Combine(dir, "Applications");
        Directory.CreateDirectory(apps);
        try
        {
            var archive = MacZip(dir, "new");
            File.SetUnixFileMode(apps, (UnixFileMode)0b101_101_101);
            var e = Assert.Throws<UpdateException>(() => UpdateClient.ExtractApp(archive, Path.Combine(apps, "BoosterAI.app.new")));
            Assert.Equal(Loc.Format("update.error.macPermission", apps, "BoosterAI-0.114.0-osx-arm64.zip"), e.Message);
        }
        finally
        {
            File.SetUnixFileMode(apps, (UnixFileMode)0b111_101_101);
            TestFolder.Delete(dir);
        }
    }

    /// <summary>
    /// The dry update flow (#634): unzips a release-shaped zip next to a fake BoosterAI.app in a temp folder, runs the real
    /// generated macOS helper (no relaunch) against a short-lived process and checks the swap. On macOS (macos-tests.yml)
    /// the staged app also carries a quarantine flag that the helper must clear; on Linux xattr is absent and skipped.
    /// </summary>
    private static void DryUpdateFlow(bool quarantine)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bs-mac-" + Guid.NewGuid().ToString("N"));
        var apps = Path.Combine(dir, "Applications");
        var target = Path.Combine(apps, "BoosterAI.app");
        var exe = Path.Combine(target, "Contents", "MacOS", "BoosterAI");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "old");
        File.WriteAllText(Path.Combine(target, "Contents", "old-only.txt"), "");
        Process? app = null;
        try
        {
            var archive = MacZip(dir, "new");
            var staged = target + ".new";
            UpdateClient.ExtractApp(archive, staged);
            if (quarantine)
            {
                Run("xattr", "-w", "com.apple.quarantine", "0081;00000000;BoosterAI;", staged);
                Assert.Equal(0, Run("xattr", "-p", "com.apple.quarantine", staged));
            }
            var log = Path.Combine(dir, "update.log");
            app = Process.Start("sleep", "0.5")!;
            UpdateClient.LaunchHelper(windows: false, app.Id, target, staged, Path.Combine(dir, "work"), log, relaunch: false, macOS: true);
            Thread.Sleep(150);
            Assert.Equal("old", File.ReadAllText(exe)); // still running: nothing swapped yet
            for (var i = 0; i < 200 && !(File.Exists(log) && File.ReadAllText(log).Contains("no relaunch")); i++) Thread.Sleep(50);
            var text = File.ReadAllText(log);
            Assert.Contains("updated", text);
            Assert.DoesNotContain("failed", text);
            Assert.Equal("new", File.ReadAllText(exe));
            Assert.True(File.GetUnixFileMode(exe).HasFlag(UnixFileMode.UserExecute));
            Assert.False(File.Exists(Path.Combine(target, "Contents", "old-only.txt")));
            Assert.False(Directory.Exists(staged));
            Assert.False(Directory.Exists(target + ".old"));
            if (quarantine)
            {
                Assert.NotEqual(0, Run("xattr", "-p", "com.apple.quarantine", target));
                Assert.NotEqual(0, Run("xattr", "-p", "com.apple.quarantine", exe));
            }
        }
        finally
        {
            if (app is not null)
            {
                try { if (!app.HasExited) app.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                app.WaitForExit(10000);
                app.Dispose();
            }
            TestFolder.Delete(dir);
        }
    }

    private static int Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        if (!p.WaitForExit(30000)) { p.Kill(entireProcessTree: true); p.WaitForExit(); }
        return p.ExitCode;
    }

    [MacFact]
    public void DryMacUpdateFlowSwapsTheAppAndClearsQuarantine()
    {
        if (!OperatingSystem.IsMacOS()) return;
        DryUpdateFlow(quarantine: true);
    }

    [LinuxFact(LinuxOnly.Shell)]
    public void DryMacUpdateFlowRunsOnLinuxToo()
    {
        if (!OperatingSystem.IsLinux()) return;
        DryUpdateFlow(quarantine: false);
    }

    [Fact]
    public void VoiceIsHiddenOnIntelMacsOnly()
    {
        // onnxruntime-node ships no darwin-x64 binary, so the local speech model cannot run on an Intel Mac (#636).
        Assert.False(PlatformSupport.VoiceSupported(macOS: true, Architecture.X64));
        Assert.True(PlatformSupport.VoiceSupported(macOS: true, Architecture.Arm64));
        Assert.True(PlatformSupport.VoiceSupported(macOS: false, Architecture.X64));
        Assert.True(PlatformSupport.VoiceSupported(macOS: false, Architecture.Arm64));
    }

    [Fact]
    public void MacTabsOpenACommandFileInTerminal()
    {
        TabConfig[] tabs =
        [
            new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude" },
            new() { Name = "Bo'real", Directory = "/srv/boreal", Llm = "codex" },
        ];
        var track = new TabTrack("/s/session/tab-lib.sh", "/s/session", "tab1");
        var tabsOut = Launcher.MacCommands(tabs, null, [track, null], "/tmp/fallback");
        Assert.Equal(2, tabsOut.Count);
        // The tracked tab's file lives in its session directory; an untracked one in the fallback directory.
        Assert.StartsWith(Path.Combine("/s/session", "tab1-"), tabsOut[0].File); // Path.Combine: the files are written on macOS only
        Assert.StartsWith(Path.Combine("/tmp/fallback", "tab2-"), tabsOut[1].File);
        Assert.NotEqual(tabsOut[0].File, Launcher.MacCommands(tabs, null, [track, null], "/tmp/fallback")[0].File);
        foreach (var (tab, i) in tabsOut.Select((t, i) => (t, i)))
        {
            Assert.EndsWith(".command", tab.File);
            Assert.Equal("open", tab.Open.Exe);
            Assert.Equal(["-a", "Terminal", tab.File], tab.Open.Args);
            Assert.StartsWith("#!/bin/bash\n", tab.Content);
            // The file removes itself, then runs the same tab script as Linux.
            Assert.Contains("\nrm -f -- " + Launcher.Quote(tab.File) + "\n", tab.Content);
            Assert.Contains("\nexec bash -lic " + Launcher.Quote(Launcher.TabScript(tabs[i], null, i == 0 ? track : null)) + "\n", tab.Content);
        }
    }

    [Fact]
    public void MacTabNameCannotBreakTheCommandFile()
    {
        var tab = new TabConfig { Name = "evil\nrm -rf ~", Directory = "/srv/x", Llm = "claude" };
        var content = Launcher.MacCommands([tab], null, [null], "/tmp/f").Single().Content;
        Assert.DoesNotContain("\nrm -rf ~", content);
    }

    [LinuxFact(LinuxOnly.Shell)]
    public void MacCommandFileIsValidBash()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Path.Combine(Path.GetTempPath(), "bs-mac-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tab = Launcher.MacCommands([new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude" }], null, [null], dir).Single();
            File.WriteAllText(tab.File, tab.Content);
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("bash", ["-n", tab.File])
                { RedirectStandardError = true, UseShellExecute = false })!;
            var error = p.StandardError.ReadToEnd();
            try { Assert.True(p.WaitForExit(10000)); }
            finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            Assert.True(p.ExitCode == 0, error);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BoosterAI.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    [Theory]
    [InlineData("/Users/me/x", false, "BoosterAI.GUI.0123")]
    public void PipeNameStaysOutsideMacOS(string temp, bool macOS, string name) =>
        Assert.Equal(name, SingleInstance.PipeName(name, macOS, temp));

    [Fact]
    public void MacPipePathFitsTheSocketLimit()
    {
        var name = "BoosterAI.GUI." + SingleInstance.UserKey;
        // The runner's $TMPDIR: the plain name gave a 138-character socket path, over macOS' 104-byte limit.
        const string runnerTemp = "/var/folders/jn/h2s6tv791h76hrvb66f711gm0000gn/T/";
        var pipe = SingleInstance.PipeName(name, macOS: true, runnerTemp);
        Assert.False(Path.IsPathRooted(pipe));
        Assert.True((runnerTemp + "CoreFxPipe_" + pipe).Length <= SingleInstance.MacSocketPathLimit);
        Assert.Equal(pipe, SingleInstance.PipeName(name, macOS: true, runnerTemp)); // stable: a second launch finds the owner
        Assert.NotEqual(pipe, SingleInstance.PipeName("BoosterAI.GUI.other", macOS: true, runnerTemp));
        // An unusually long $TMPDIR falls back to a rooted path that is short on its own.
        var rooted = SingleInstance.PipeName(name, macOS: true, "/" + new string('t', 120) + "/");
        Assert.StartsWith("/tmp/BoosterAI.", rooted);
        Assert.True(rooted.Length <= SingleInstance.MacSocketPathLimit);
    }

    [Fact]
    public void InfoPlistNamesTheExecutableAndIcon()
    {
        var root = RepoRoot();
        var plist = XDocument.Load(Path.Combine(root, "tools", "macos", "Info.plist"), LoadOptions.None);
        var keys = plist.Root!.Element("dict")!.Elements().ToList();
        string Value(string key) => (string)keys[keys.FindIndex(e => e.Name == "key" && e.Value == key) + 1];
        Assert.Equal(UpdateLogic.ExeName(windows: false), Value("CFBundleExecutable"));
        Assert.Equal("APPL", Value("CFBundlePackageType"));
        Assert.Equal("@VERSION@", Value("CFBundleShortVersionString"));
        Assert.True(File.Exists(Path.Combine(root, "assets", Value("CFBundleIconFile"))));
        // Without it macOS terminates the app on its first microphone access (#636).
        Assert.Contains("lokalt", Value("NSMicrophoneUsageDescription"));
    }

    [Fact]
    public void IcnsHasTheRetinaSizes()
    {
        var data = File.ReadAllBytes(Path.Combine(RepoRoot(), "assets", "boosterai.icns"));
        static int BigEndian(byte[] d, int at) => d[at] << 24 | d[at + 1] << 16 | d[at + 2] << 8 | d[at + 3];
        Assert.Equal("icns"u8.ToArray(), data[..4]);
        Assert.Equal(data.Length, BigEndian(data, 4));
        var types = new List<string>();
        for (var at = 8; at < data.Length; at += BigEndian(data, at + 4))
        {
            types.Add(System.Text.Encoding.ASCII.GetString(data, at, 4));
            Assert.Equal(0x89, data[at + 8]); // PNG payload
        }
        Assert.Contains("ic10", types); // 1024 px (512@2x)
        Assert.Contains("ic07", types); // 128 px
        Assert.Contains("icp4", types); // 16 px
    }

    [Fact]
    public void ReleasePackagesAndChecksTheMacBuilds()
    {
        var root = RepoRoot();
        var package = File.ReadAllText(Path.Combine(root, "tools", "package.sh"));
        Assert.Contains("tools/publish.sh win-x64 linux-x64 osx-arm64 osx-x64", package);
        Assert.Contains("for rid in osx-arm64 osx-x64; do", package);
        Assert.Contains("\"$out/BoosterAI-$ver-$rid.zip\" BoosterAI.app", package);
        var release = File.ReadAllText(Path.Combine(root, ".github", "workflows", "release.yml"));
        Assert.Contains("tools/publish.sh win-x64 linux-x64 osx-arm64 osx-x64", release);
        Assert.Contains("dist/osx-arm64/BoosterAI", release);
        Assert.Contains("dist/osx-x64/BoosterAI", release);
        Assert.Contains("needs.macos-test.result == 'success'", release);
        Assert.Contains("uses: ./.github/workflows/macos-tests.yml", release);
    }

    [Fact]
    public void OsascriptGetsTitleAndBodyAsArgumentsNeverAsScriptText()
    {
        const string title = "Atlas \"done\"";
        const string body = "it's \\ ok\nsecond line; do shell script \"rm -rf ~\"";
        var args = Notifier.MacNotificationArgs(title, body);

        Assert.Equal(["-e", "on run argv", "-e", "display notification (item 2 of argv) with title (item 1 of argv)", "-e", "end run", "--", title, body], args);
        // Only the fixed script lines follow -e; the user's text sits after "--" and is never part of the script.
        for (var i = 0; i < args.Length; i++)
            if (args[i] == "-e") Assert.DoesNotContain("rm -rf", args[i + 1]);
    }

    [Fact]
    public void TerminalNotifierClickActivatesTheAppByItsBundleId()
    {
        var args = Notifier.MacTerminalNotifierArgs("T", "B");

        Assert.Equal(["-title", "T", "-message", "B", "-group", Notifier.MacBundleId, "-activate", Notifier.MacBundleId], args);
    }

    [Fact]
    public void TheNotificationBundleIdIsTheOneInInfoPlist()
    {
        var plist = XDocument.Load(Path.Combine(RepoRoot(), "tools", "macos", "Info.plist"), LoadOptions.None);
        var keys = plist.Root!.Element("dict")!.Elements().ToList();
        var id = (string)keys[keys.FindIndex(e => e.Name == "key" && e.Value == "CFBundleIdentifier") + 1];

        Assert.Equal(id, Notifier.MacBundleId);
    }

    [Fact]
    public void MacToolsAreAlsoLookedUpWhereAGuiAppsMinimalPathLacksThem()
    {
        Assert.Equal(["/a", "/b", "/usr/bin", "/opt/homebrew/bin", "/usr/local/bin"], Notifier.MacToolDirs("/a::/b:/usr/bin"));
        Assert.Equal(["/usr/bin", "/opt/homebrew/bin", "/usr/local/bin"], Notifier.MacToolDirs(null));
    }

    [Theory]
    [InlineData(100, "1")]
    [InlineData(50, "0.5")]
    [InlineData(35, "0.35")]
    [InlineData(1, "0.01")]
    [InlineData(250, "1")]
    [InlineData(-5, "0")]
    public void AfplayTakesTheVolumeAsAGainWithAnInvariantDecimalPoint(int volume, string gain)
    {
        var language = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("sv-SE");
        try { Assert.Equal(["-v", gain, "/tmp/x.wav"], SystemSoundPlayer.MacPlayArgs("/tmp/x.wav", volume)); }
        finally { System.Globalization.CultureInfo.CurrentCulture = language; }
    }
}

/// <summary>A test of real macOS behaviour (#634): skipped elsewhere with the reason; macos-tests.yml runs it.</summary>
public sealed class MacFactAttribute : FactAttribute
{
    public const string Reason = "macOS only: it checks real macOS behaviour (xattr, quarantine, CoreAudio, AVFoundation). macos-tests.yml runs it.";
    public MacFactAttribute() => Skip = OperatingSystem.IsMacOS() ? null : Reason;
}
