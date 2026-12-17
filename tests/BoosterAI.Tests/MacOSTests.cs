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

    [Fact]
    public void OnlyMacOSDoesNotUpdateItself()
    {
        Assert.True(UpdateLogic.SelfUpdates(macOS: false));
        Assert.False(UpdateLogic.SelfUpdates(macOS: true));
    }

    private sealed class InstalledSteps : IUpdateSteps
    {
        public bool IsInstalledCopy => true;
        public string MarkerFile => Path.Combine(Path.GetTempPath(), "bs-mac-" + Guid.NewGuid().ToString("N"), UpdateMarker.FileName);
        public Task StageAsync(ReleaseInfo release, ReleaseAsset asset, IProgress<UpdateProgress> progress) =>
            throw new InvalidOperationException("macOS never stages an update");
        public void Launch(ReleaseInfo release) => throw new InvalidOperationException("macOS never launches the helper");
    }

    private static ReleaseInfo Release => new("v0.114.0", V, false, UpdateLogic.ReleasesPage, Assets);

    [Fact]
    public void TheUpdateBarOnMacOSLinksToTheMacPackageInsteadOfInstalling()
    {
        var vm = new UpdateViewModel(new AppConfig(), () => { }, new InstalledSteps()) { MacOS = true };
        vm.Offer(Release, installedCopy: true);
        Assert.True(vm.IsVisible);
        Assert.False(vm.CanInstall);
        Assert.False(vm.ShowInstall);
        Assert.True(vm.ShowPage);
        // x64 in tests (UpdateViewModel.Platform), so the Intel package is named.
        Assert.Equal(Loc.Format("update.manual.mac", V, "BoosterAI-0.114.0-osx-x64.zip"), vm.Text);
        Assert.Contains("macOS", vm.Text);
    }

    [Fact]
    public void TheUpdateBarElsewhereStillInstalls()
    {
        var vm = new UpdateViewModel(new AppConfig(), () => { }, new InstalledSteps()) { MacOS = false };
        vm.Offer(Release, installedCopy: true);
        Assert.True(vm.CanInstall);
        Assert.Equal(Loc.Format("update.available", V), vm.Text);
    }

    [Fact]
    public void VoiceIsHiddenOnMacOSOnly()
    {
        Assert.False(PlatformSupport.VoiceSupported(macOS: true));
        Assert.True(PlatformSupport.VoiceSupported(macOS: false));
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
}
