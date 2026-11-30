using BoosterAI;

/// <summary>
/// Keeps the test run off the user's real config folder (#282): ConfigStore and every file next to it point at a
/// per-run temporary folder, and any read or write in the real folder throws. A view-model test that reached Launch
/// without its own config once overwrote the real config.json with a fail-terminal tab and wrote limit-levels.json.
/// </summary>
internal static class TestConfig
{
    public static readonly string Root =
        Path.Combine(Path.GetTempPath(), "boosterai-test-config-" + Environment.ProcessId);

    /// <summary>The real config folder, from the app's own resolver (%APPDATA%\BoosterAI, ~/.config/BoosterAI).</summary>
    public static string RealFolder => Path.GetDirectoryName(ConfigStore.RealPath)!;

    /// <summary>
    /// Every blocked access to the real folder that was not a deliberate probe. The leak check deliberately does not
    /// compare the real folder's files or write times with a start snapshot: the user's own running BoosterAI writes
    /// there (limit-levels.json, main-window.json ...) during a test run, so such a comparison fails on any developer
    /// machine and cannot tell the two processes apart (#340). The test process can only reach the folder through
    /// <see cref="ConfigStore.Guard"/>, which blocks the access and reports it here, even when the caller swallows the
    /// exception. This only observes this process and never reads or writes the real folder (#282).
    /// </summary>
    public static readonly BlockLog Blocks = new();

    [ThreadStatic] private static bool _probing;

    /// <summary>Runs a deliberate access to the real folder, which must be blocked but is not a leak.</summary>
    public static T Probe<T>(Func<T> action)
    {
        _probing = true;
        try { return action(); }
        finally { _probing = false; }
    }

    internal sealed class BlockLog
    {
        private readonly List<string> _unexpected = [];

        public void Record(string path, bool probing)
        {
            if (probing) return;
            lock (_unexpected) _unexpected.Add(path);
        }

        public string[] Unexpected { get { lock (_unexpected) return [.. _unexpected]; } }
    }

    /// <summary>Called first by the test assembly's module initializer, before any test can touch ConfigStore.</summary>
    internal static void Install()
    {
        ConfigStore.UseFile(Path.Combine(Root, "config.json"));
        ConfigStore.ForbiddenFolder = RealFolder;
        ConfigStore.OnBlocked = path => Blocks.Record(path, _probing);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        };
    }
}
