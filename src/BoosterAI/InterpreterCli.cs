namespace BoosterAI;

/// <summary>Open Interpreter's current standalone CLI and safe basic starts for the older Python CLI.</summary>
internal static class InterpreterCli
{
    // Both generations use the same executable name. Probe the executable without user aliases,
    // with a deadline; never turn a failed current invocation into a second, legacy invocation.
    private const string Help = "command timeout --kill-after=1s 5s interpreter --help 2>/dev/null";
    private const string UpgradeMessage = "BoosterAI: this feature requires the current Open Interpreter CLI. Install it from https://www.openinterpreter.com/install, or start without orchestra and continuation.";

    public static string Command(TabConfig tab, string? prompt, TabTrack? track = null, bool includeOrkester = false)
    {
        var once = Launcher.IsOneShot(tab, prompt, false);
        var verb = once ? " exec" : "";
        var firstPrompt = Launcher.CombineOrkesterPrompt(tab, prompt, includeOrkester)
            ?? (StartCommands.Text(tab) is { } start ? start + (once && tab.Orkester ? " " + Launcher.ForegroundWatchNote : "") : null);
        var compact = AutoCompact.Arguments("interpreter", tab.CompactTokens);
        var command = "interpreter" + verb + (compact.Length > 0 ? " " + compact : "") + Model(tab.Model, current: true)
            + (firstPrompt is null ? "" : " " + Launcher.Quote(firstPrompt));
        // A tracked interactive tab records which generation it started. Sending the other
        // generation's context command would submit that text as a prompt.
        if (firstPrompt is null && !IsLocal(tab.Model) && compact.Length == 0 && track is null) return command;
        var fallback = firstPrompt is not null
            ? "printf '%s\\n' " + Launcher.Quote(UpgradeMessage) + " >&2 && false"
            : (compact.Length > 0 ? "printf '%s\\n' 'BoosterAI: auto-compact requires the current Open Interpreter CLI. Using legacy defaults.' >&2 && " : "")
                + "interpreter" + Model(tab.Model, current: false);
        var recordCurrent = !once && track is not null ? RecordGeneration(track, "standalone") : "";
        var recordLegacy = !once && track is not null && firstPrompt is null ? RecordGeneration(track, "python") : "";
        return "{ bs_interpreter_help=$(" + Help + ") || bs_interpreter_help=\nif [[ $bs_interpreter_help == *--oss* ]]\nthen "
            + recordCurrent + command + "\nelse\n"
            + (recordLegacy.Length > 0 ? "if [[ $bs_interpreter_help == *--local* ]]\nthen " + recordLegacy + "true\nfi\n" : "")
            + fallback + "\nfi\n}";
    }

    private static bool IsLocal(string model) => model == "local" || model.StartsWith("ollama/", StringComparison.Ordinal);

    private static string Model(string model, bool current)
    {
        if (model == Catalog.StandardModel) return "";
        if (model == "local") return current ? " --oss" : " --local";
        if (current && model.StartsWith("ollama/", StringComparison.Ordinal))
            return " --oss --local-provider ollama --model " + Launcher.Quote(model[7..]);
        return " --model " + Launcher.Quote(model);
    }

    // Inside bs_run's shell, where the parent tab-lib functions are unavailable.
    private static string RecordGeneration(TabTrack track, string generation) =>
        "(printf '%s interpreter-cli generation=" + generation + "\\n' " + TabSession.NowMs + " >> "
        + Launcher.Quote(track.Dir + "/" + track.Id + ".log") + " || true) 2>/dev/null && ";
}
