using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>Reads exact conversation identity from a track hint or that shell's descendants, never a global latest file.</summary>
internal static class MaintenanceConversation
{
    internal static string? ReadId(string output)
    {
        var match = Regex.Match(output, @"(?m)^BOOSTER_CONVERSATION=([0-9a-fA-F-]{36})$");
        return match.Success && Guid.TryParse(match.Groups[1].Value, out _) ? match.Groups[1].Value : null;
    }
    internal static string Command(MaintenanceTab tab) => "python3 - " + Arguments(tab)
        + " <<'BOOSTER_STATE'\n" + Reader + "\nBOOSTER_STATE";

    // Include the reader only once to stay within the Windows command line limit.
    internal static string Batch(IReadOnlyList<MaintenanceTab> tabs) =>
        "read_id() {\npython3 - \"$@\" <<'BOOSTER_STATE'\n" + Reader + "\nBOOSTER_STATE\n}\n"
        + string.Join("\n", tabs.Select((tab, i) => $"echo TAB={i}\nread_id " + Arguments(tab)));

    private static string Arguments(MaintenanceTab tab) => Launcher.Quote(tab.Config.Llm) + " "
        + (tab.Row.ShellPid ?? 0) + " " + Launcher.Quote(tab.Track.Dir + "/" + Handoff.TranscriptHintFile(tab.Track.Id));

    // Codex keeps its rollout open in a descendant. Reading fd links does not touch the running process or its descriptors.
    // More than one identity is a hard failure: guessing by cwd/mtime would mix simultaneous subtabs.
    internal const string Reader = """
import os, sys, json, uuid
agent, shell, hint = sys.argv[1:4]
if not shell.isdigit() or int(shell) <= 0: sys.exit(3)
proc = sys.argv[4] if len(sys.argv) > 4 else '/proc'
ids = set()
def add(value):
    try: ids.add(str(uuid.UUID(value)))
    except (ValueError, TypeError, AttributeError): pass
if agent == 'claude':
    try:
        with open(hint) as f: path = f.read().strip()
        if path.endswith('.jsonl') and os.path.isfile(path): add(os.path.basename(path)[:-6])
    except OSError: pass
else:
    parents = {}
    for pid in os.listdir(proc):
        if not pid.isdigit(): continue
        try:
            with open(proc + '/' + pid + '/stat') as f: parents[pid] = f.read().rsplit(')', 1)[1].split()[1]
        except (OSError, IndexError): pass
    mine = {shell}
    for _ in range(32):
        more = {pid for pid, parent in parents.items() if parent in mine}
        if more <= mine: break
        mine |= more
    for pid in mine:
        try:
            with open(proc + '/' + pid + '/environ', 'rb') as f:
                for field in f.read().split(b'\0'):
                    if field.startswith(b'CODEX_THREAD_ID='): add(field.split(b'=', 1)[1].decode())
            for fd in os.listdir(proc + '/' + pid + '/fd'):
                try:
                    path = os.readlink(proc + '/' + pid + '/fd/' + fd)
                    if os.path.basename(path).startswith('rollout-') and path.endswith('.jsonl'):
                        with open(path) as f: meta = json.loads(f.readline())
                        add(meta.get('payload', {}).get('id'))
                except (OSError, ValueError): pass
        except OSError: pass
if len(ids) != 1: sys.exit(3)
print('BOOSTER_CONVERSATION=' + ids.pop())
""";
}
