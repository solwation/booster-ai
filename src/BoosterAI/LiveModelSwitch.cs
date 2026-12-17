using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>
/// Switching only the Modell or effort level of a running tab without a restart (#615): BoosterAI types the CLI's own command
/// through the tab's mirror channel, as Rensa and Sammanfatta do (<see cref="ContextCommand"/>), and reads the CLI's output for
/// its confirmation line. Only the agents whose command and confirmation were verified are listed (docs/DETAILS.md, #615); any other
/// change, agent, an unconfirmed reply or a busy tab keeps the restart question.
/// </summary>
public static partial class LiveModelSwitch
{
    /// <summary>
    /// One command and the text that confirms it. <paramref name="Confirm"/> and <paramref name="Reject"/> are compared with all
    /// whitespace removed (<see cref="Squash"/>), since a TUI may draw a line in pieces. <paramref name="Model"/> and
    /// <paramref name="Effort"/> name what the step changes when confirmed (null: unchanged).
    /// </summary>
    public sealed record Step(string Command, IReadOnlyList<string> Confirm, IReadOnlyList<string> Reject, string? Model, string? Effort);

    /// <summary>How long a step waits for its confirmation; claude checks a full model ID with its API first.</summary>
    public static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ConfirmPoll = TimeSpan.FromMilliseconds(200);

    /// <summary>Agents with a verified live switch (claude 2.1.351, codex 0.178.0). agy could not be run without signing in.</summary>
    public static bool Supports(string? llm) => llm is "claude" or "codex";

    /// <summary>
    /// The commands that take the running CLI (<paramref name="launched"/>) to <paramref name="next"/>; null when the change needs a
    /// restart: another Agent or account, a run-once tab, an unsupported agent, or a launch setting that follows the model
    /// (auto-compact window, claude's advisor). <paramref name="next"/> must carry the launch values for the new model.
    /// </summary>
    public static IReadOnlyList<Step>? Plan(TabConfig? launched, TabConfig next)
    {
        if (launched is null || !Supports(launched.Llm) || launched.Llm != next.Llm || StartCommands.RunsOnce(launched)) return null;
        if ((launched.AccountDirectory ?? "") != (next.AccountDirectory ?? "") || launched.CompactTokens != next.CompactTokens) return null;
        var fromModel = ModelOf(launched.Model);
        var toModel = ModelOf(next.Model);
        if (!Catalog.IsSafeModel(toModel) || next.Effort is { } e && !Catalog.IsSafeEffort(e)) return null;
        var fromEffort = Catalog.DisplayEffort(launched.Llm, launched.Effort);
        var toEffort = Catalog.DisplayEffort(next.Llm, next.Effort);
        var modelChanged = fromModel != toModel;
        var effortChanged = fromEffort != toEffort;
        if (!modelChanged && !effortChanged) return null;
        var level = toEffort.Length == 0 ? Catalog.StandardEffort : toEffort;
        switch (launched.Llm)
        {
            case "claude":
            {
                if (launched.Advisor?.Trim().Equals(Catalog.StandardModel, StringComparison.OrdinalIgnoreCase) == true
                    || AdvisorPolicy.Effective("claude", fromModel, launched.Advisor) != AdvisorPolicy.Effective("claude", toModel, next.Advisor))
                    return null;
                // A Standard-effort tab runs with CLAUDE_CODE_EFFORT_LEVEL=auto (Launcher.ClaudeStandardEffort), which /effort cannot
                // change, and /effort auto would leave the session open to the per-model effort another tab saved: both restart.
                if (effortChanged && (fromEffort.Length == 0 || toEffort.Length == 0)) return null;
                var steps = new List<Step>();
                // "default" is claude's own default model, as a Standard tab launches with --model default (Launcher.ClaudeDefaultModel).
                if (modelChanged)
                    steps.Add(new("/model " + (toModel == Catalog.StandardModel ? "default" : toModel), ["Setmodelto"],
                        ["Authenticationfailed", "Modelswitchblocked", "wasblockedbyaPreModelSwitchhook"], toModel, null));
                if (effortChanged)
                    steps.Add(new("/effort " + toEffort, ["Seteffortlevelto" + toEffort, "Effortlevelsetto" + toEffort],
                        ["Couldn'tseteffort", "Notapplied", "Unknownoption", "Effortisn'tused", "overridesthissession"], null, level));
                return steps;
            }
            case "codex":
                // codex has no name for "the configured default", so Standard needs a restart; the effort rides on /model.
                if (toModel == Catalog.StandardModel) return null;
                var command = "/model " + toModel + (toEffort.Length > 0 ? " --reasoning=" + toEffort : "");
                return [new(command, ["Modelchangedto" + toModel + toEffort], ["isunavailable", "Unexpectedargument", "Unrecognizedcommand"], toModel, level)];
        }
        return null;
    }

    private static string ModelOf(string? model) => string.IsNullOrWhiteSpace(model) ? Catalog.StandardModel : model.Trim();

    public enum Outcome { Pending, Confirmed, Rejected }

    /// <summary>What the output read since the command says: its confirmation, a known refusal, or nothing yet.</summary>
    public static Outcome Check(Step step, string output)
    {
        var text = Squash(output);
        if (step.Confirm.Any(c => text.Contains(c, StringComparison.Ordinal))) return Outcome.Confirmed;
        return step.Reject.Any(r => text.Contains(r, StringComparison.Ordinal)) ? Outcome.Rejected : Outcome.Pending;
    }

    /// <summary>Terminal output as plain text without any whitespace: escape sequences and control characters removed.</summary>
    public static string Squash(string output)
    {
        var text = Escapes().Replace(output, "");
        var sb = new StringBuilder(text.Length);
        foreach (var c in text) if (!char.IsWhiteSpace(c) && !char.IsControl(c)) sb.Append(c);
        return sb.ToString();
    }

    [GeneratedRegex(@"\x1b(\[[0-9;?<>=!]*[ -/]*[@-~]|\][^\x07\x1b]*(\x07|\x1b\\)|[PX^_][^\x1b]*\x1b\\|[()][0-9A-Za-z]|.)")]
    private static partial Regex Escapes();

    /// <summary>A copy of a launch config with the confirmed Modell and effort, for the tab's LaunchedAs and its session file.</summary>
    public static TabConfig Switched(TabConfig launched, string? model, string? effort)
    {
        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(launched, ConfigJsonContext.Default.TabConfig), ConfigJsonContext.Default.TabConfig)!;
        if (model is not null) copy.Model = model;
        if (effort is not null) copy.Effort = effort;
        return copy;
    }

    /// <summary>
    /// Follows a tab's mirror from its current end: each call returns the output written since the previous one ("" when none or
    /// when the mirror is gone). Null when the tab has no mirror now.
    /// </summary>
    internal static Func<string>? Follow(TabSession session, string id)
    {
        MirrorPosition? position;
        using (var mirror = session.Mirror(id)) position = mirror?.End();
        if (position is null) return null;
        var decoder = Encoding.UTF8.GetDecoder();
        return () =>
        {
            var sb = new StringBuilder();
            try
            {
                using var mirror = session.Mirror(id);
                for (var i = 0; mirror is not null && i < 16; i++)
                {
                    if (mirror.Read(position) is not { } chunk || chunk.Data.Length == 0) break;
                    position = chunk.Next;
                    var chars = new char[decoder.GetCharCount(chunk.Data, 0, chunk.Data.Length)];
                    decoder.GetChars(chunk.Data, 0, chunk.Data.Length, chars, 0);
                    sb.Append(chars);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return sb.ToString();
        };
    }
}
