using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoosterAI;

/// <summary>
/// One question to the AI assistant (#665): the agent (Claude or Codex), model, account and effort (#670) chosen under Settings → AI assistance,
/// a fixed <paramref name="Instruction"/> written by BoosterAI and the <paramref name="Input"/> it applies to. The instruction may
/// reach the agent's arguments (Claude's system prompt), so it must never hold user or tab text; the input travels only on
/// standard input. Voice improvement uses it (<see cref="VoicePromptRefiner"/>) and AI monitoring (#666) can reuse it.
/// <paramref name="Effort"/> is one of the agent's <see cref="Catalog.EffortsFor"/>; standard leaves Claude's default and keeps Codex low.
/// </summary>
internal sealed record AssistantRequest(string Agent, string Model, string AccountDirectory, string WslDistro, string Instruction, string Input,
    string Effort = Catalog.StandardEffort);

/// <summary>Prompt in, text out, in a separate CLI run that never touches a tab's conversation (#665).</summary>
internal interface IAssistant
{
    /// <summary>The agent's answer, trimmed. Throws <see cref="AssistantException"/> on failure; cancellation throws <see cref="OperationCanceledException"/>.</summary>
    Task<string> AskAsync(AssistantRequest request, CancellationToken cancellation);
}

/// <summary>
/// A failed assistant run. <see cref="Code"/> is one of the fixed codes (<see cref="AssistantService.Codes"/>), never a CLI
/// diagnostic or request text, so callers can map it to their own localized message.
/// </summary>
internal sealed class AssistantException(string code) : Exception("Assistant run failed: " + code)
{
    internal string Code { get; } = code;
}

/// <summary>Composition point for the app and deterministic tests (#665).</summary>
internal static class AssistantServices
{
    internal static IAssistant Default { get; set; } = new AssistantService();
}

/// <summary>
/// Runs the chosen agent once in an isolated CLI invocation (#665, extracted from the voice rewrite of #557): no tools, no
/// session, no project instructions, an empty temporary working directory and the selected account's configuration. On Windows
/// it runs in the selected WSL distribution. The whole run is bounded by <see cref="Timeout"/> and the agent's own call by a
/// shorter limit in the supervisor; cancelling or closing stops the agent's whole process group.
/// </summary>
internal sealed class AssistantService : IAssistant
{
    /// <summary>The fixed error codes a run can end with.</summary>
    internal static readonly IReadOnlySet<string> Codes = new HashSet<string>
        { "unsupported", "invalid", "account", "missing", "authentication", "quota", "cli", "model", "timeout", "failed" };
    internal const int InstructionLimit = 16000, InputLimit = 64000, OutputLimit = 24000;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);
    /// <summary>How much earlier than the whole run the agent's own call times out, so the supervisor can report "timeout" itself.</summary>
    private static readonly TimeSpan SupervisorMargin = TimeSpan.FromSeconds(30);

    private readonly Func<AssistantRequest, ProcessStartInfo> _start;
    private readonly TimeProvider _time;
    internal TimeSpan Timeout { get; }

    /// <param name="time">Drives the whole run's deadline, so tests can expire it once the agent runs instead of racing its start (#681).</param>
    internal AssistantService(Func<AssistantRequest, ProcessStartInfo>? start = null, TimeSpan? timeout = null, TimeProvider? time = null)
    {
        _start = start ?? StartInfo;
        Timeout = timeout ?? DefaultTimeout;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The supervisor's limit for the agent's call in whole seconds: 150 s for the default three minutes.</summary>
    internal int AgentSeconds => (int)Math.Max(1, (Timeout - SupervisorMargin).TotalSeconds);

    public async Task<string> AskAsync(AssistantRequest request, CancellationToken cancellation)
    {
        if (request.Agent is not ("claude" or "codex")) throw new AssistantException("unsupported");
        if (string.IsNullOrWhiteSpace(request.Instruction) || request.Instruction.Length > InstructionLimit
            || string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > InputLimit
            || !Catalog.EffortsFor(request.Agent).Contains(request.Effort))
            throw new AssistantException("invalid");
        if (request.AccountDirectory.Length > 0 && !Accounts.IsValidDirectory(request.AccountDirectory))
            throw new AssistantException("account");
        using var limit = new CancellationTokenSource(Timeout, _time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation, limit.Token);
        var startInfo = _start(request);
        if (startInfo.RedirectStandardInput) startInfo.StandardInputEncoding ??= LocalVoiceRuntime.Utf8NoBom;
        if (startInfo.RedirectStandardOutput) startInfo.StandardOutputEncoding ??= Encoding.UTF8;
        if (startInfo.RedirectStandardError) startInfo.StandardErrorEncoding ??= Encoding.UTF8;
        using var process = new Process { StartInfo = startInfo };
        var started = false;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) throw new AssistantException("failed");
            var output = ReadBoundedAsync(process.StandardOutput, 100000, deadline.Token);
            var error = ReadBoundedAsync(process.StandardError, 100000, deadline.Token);
            var payload = new AssistantPayload(request.Agent, request.Model, request.AccountDirectory, request.Instruction, request.Input, AgentSeconds, request.Effort);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(payload, AssistantJsonContext.Default.AssistantPayload).AsMemory(), deadline.Token);
            await process.StandardInput.FlushAsync(deadline.Token);
            // Keep stdin open: EOF tells the supervisor to stop the whole Linux process group, including through WSL.
            await Task.WhenAll(output, error, process.WaitForExitAsync(deadline.Token));
            using var json = JsonDocument.Parse(await output);
            if (json.RootElement.TryGetProperty("error", out var failure))
                throw new AssistantException(ErrorCode(failure.GetString()));
            if (process.ExitCode != 0) throw new AssistantException("failed");
            var text = json.RootElement.GetProperty("text").GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(text) || text.Length > OutputLimit) throw new AssistantException("failed");
            return text;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new AssistantException("timeout");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new AssistantException("failed");
        }
        finally
        {
            if (started)
            {
                try { process.StandardInput.Close(); } catch (IOException) { }
                try
                {
                    if (!process.HasExited)
                    {
                        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        try { await process.WaitForExitAsync(grace.Token); } catch (OperationCanceledException) { }
                    }
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
                catch (InvalidOperationException) { }
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken cancellation)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation)) > 0)
        {
            if (text.Length + count > limit) throw new IOException("Assistant output exceeded its limit.");
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    /// <summary>The supervisor's error code, or "failed" for anything it should not have said.</summary>
    internal static string ErrorCode(string? code) => code is "missing" or "authentication" or "quota" or "cli" or "model" or "timeout" ? code : "failed";

    internal static ProcessStartInfo StartInfo(AssistantRequest request) => BuildStartInfo(request, OperatingSystem.IsWindows());

    internal static ProcessStartInfo BuildStartInfo(AssistantRequest request, bool windows)
    {
        var start = new ProcessStartInfo(windows ? "wsl.exe" : "/bin/bash")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = LocalVoiceRuntime.Utf8NoBom, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (windows)
        {
            start.ArgumentList.Add("--distribution"); start.ArgumentList.Add(request.WslDistro);
            start.ArgumentList.Add("--exec"); start.ArgumentList.Add("bash");
        }
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(Bootstrap);
        start.ArgumentList.Add("booster-assistant");
        start.ArgumentList.Add(request.Agent);
        start.ArgumentList.Add(Supervisor);
        return start;
    }

    // A noninteractive login shell skips NVM in the usual .bashrc. Resolve installed executables explicitly,
    // without interactive aliases, profile output, or a terminal. Arguments stay separate from shell code.
    internal const string Bootstrap = """
export PATH="$HOME/.local/bin:$HOME/bin:$PATH"
if ! type -P "$1" >/dev/null 2>&1 || { [ "$1" = codex ] && ! type -P node >/dev/null 2>&1; }; then
    if [ -s "${NVM_DIR:-$HOME/.nvm}/nvm.sh" ]; then
        . "${NVM_DIR:-$HOME/.nvm}/nvm.sh" >/dev/null 2>&1
    fi
fi
if ! type -P "$1" >/dev/null 2>&1 || ! type -P python3 >/dev/null 2>&1; then
    IFS= read -r booster_assistant_request || true
    printf '%s\n' '{"error":"missing"}'
    exit 2
fi
exec python3 -c "$2"
""";

    // Input stays on stdin, not in arguments, environment variables, files or diagnostics. The temporary working
    // directory has no project instructions. The selected account supplies authentication, not an existing session.
    // The instruction is BoosterAI's own fixed text: Claude gets it as its system prompt, Codex before the input.
    internal const string Supervisor = """
import json, os, re, signal, subprocess, sys, tempfile, threading

def fail(code):
    print(json.dumps({'error': code}), flush=True)
    raise SystemExit(2)

def classify(diagnostic):
    diagnostic = diagnostic.lower()
    if any(value in diagnostic for value in ('unexpected argument', 'unknown option', 'unknown feature')):
        return 'cli'
    if any(value in diagnostic for value in ('not logged in', 'authentication failed', 'authentication required', 'unauthorized', 'invalid api key', 'please log in', 'please login', 'please run /login')):
        return 'authentication'
    if (('hit your' in diagnostic and 'limit' in diagnostic)
            or any(value in diagnostic for value in ('usage limit', 'usage_limit', 'rate limit', 'rate_limit', 'quota exceeded', 'exceeded your current quota', 'insufficient_quota', 'too many requests', 'out of extra usage'))
            or re.search(r'\b429\b', diagnostic)):
        return 'quota'
    if 'model' in diagnostic and any(value in diagnostic for value in ('does not exist', 'not found', 'not supported', 'not available', 'do not have access')):
        return 'model'
    return 'failed'

request = json.loads(sys.stdin.buffer.readline(1000000))
agent = request['Agent']
if agent not in ('claude', 'codex'):
    raise SystemExit(2)
instruction = request['Instruction']
if not isinstance(instruction, str) or not instruction.strip() or len(instruction) > 16000:
    raise SystemExit(2)
text = request['Input']
if not isinstance(text, str) or not text.strip() or len(text) > 64000:
    raise SystemExit(2)
effort = request.get('Effort', 'standard')
if effort not in ('standard', 'low', 'medium', 'high', 'xhigh', 'max'):
    raise SystemExit(2)
seconds = request.get('Timeout', 150)
if not isinstance(seconds, int) or isinstance(seconds, bool) or not 1 <= seconds <= 3600:
    raise SystemExit(2)
env = os.environ.copy()
if not env.get('LC_ALL') and env.get('LANG', '') in ('', 'C', 'POSIX'):
    env['LANG'] = 'C.UTF-8'
directory = request.get('AccountDirectory', '')
account_variable = 'CLAUDE_CONFIG_DIR' if agent == 'claude' else 'CODEX_HOME'
if directory:
    env[account_variable] = os.path.expanduser(directory)
else:
    env.pop(account_variable, None)
env.pop('CLAUDECODE', None)
with tempfile.TemporaryDirectory(prefix='booster-assistant-') as folder:
    if agent == 'claude':
        args = ['claude', '--print', '--output-format', 'text', '--tools', '', '--strict-mcp-config',
            '--mcp-config', '{"mcpServers":{}}', '--disable-slash-commands', '--setting-sources', '',
            '--settings', '{"disableAllHooks":true}', '--no-session-persistence', '--max-turns', '1',
            '--system-prompt', instruction]
        if effort != 'standard':
            args += ['--effort', effort]
        prompt = text
    else:
        args = ['codex', 'exec', '--ignore-user-config', '--ignore-rules', '--ephemeral', '--skip-git-repo-check',
            '--sandbox', 'read-only', '--color', 'never', '--disable', 'apps', '--disable', 'shell_tool',
            '--disable', 'unified_exec', '--disable', 'multi_agent', '--disable', 'hooks', '--disable', 'memories',
            '-c', 'web_search="disabled"', '-c', 'model_reasoning_effort="%s"' % ('low' if effort == 'standard' else effort),
            '--output-last-message', os.path.join(folder, 'answer.txt')]
        prompt = instruction + '\n\n' + text
    model = request.get('Model', '')
    if model and model not in ('Standard', 'standard'):
        args += ['--model', model]
    if agent == 'codex':
        args += ['-']
    try:
        child = subprocess.Popen(args, cwd=folder, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.PIPE, start_new_session=True)
    except (FileNotFoundError, PermissionError):
        fail('missing')
    def kill_group():
        try: os.killpg(child.pid, signal.SIGKILL)
        except ProcessLookupError: pass
    def parent_closed():
        try:
            while os.read(0, 4096): pass
        finally: kill_group()
    threading.Thread(target=parent_closed, daemon=True).start()
    try:
        output, error = child.communicate(prompt.encode('utf-8'), timeout=seconds)
        if child.returncode != 0:
            fail(classify((error + b'\n' + output).decode('utf-8', errors='replace')))
        if agent == 'codex':
            with open(os.path.join(folder, 'answer.txt'), 'rb') as answer:
                output = answer.read(100000)
        result = output.decode('utf-8').strip()
        if not result or len(result) > 24000:
            raise SystemExit(4)
        print(json.dumps({'text': result}), flush=True)
    except subprocess.TimeoutExpired:
        fail('timeout')
    finally:
        kill_group()
        child.wait()
""";
}

/// <summary>What the supervisor reads from its standard input, one JSON line.</summary>
internal sealed record AssistantPayload(string Agent, string Model, string AccountDirectory, string Instruction, string Input, int Timeout,
    string Effort = Catalog.StandardEffort);

[JsonSerializable(typeof(AssistantPayload))]
internal partial class AssistantJsonContext : JsonSerializerContext;
