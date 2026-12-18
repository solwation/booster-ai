using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoosterAI;

internal enum QuotaScope { Session, Week, Fable, Spend, Account }

internal sealed record QuotaEvent(int V, string Id, string Kind, string Session, string Provider,
    DateTimeOffset At, DateTimeOffset? ResetAt);

internal sealed record QuotaEvidence(DateTimeOffset At, bool Blocked, DateTimeOffset? ResetAt)
{
    internal bool IsCurrent(DateTimeOffset now) => ResetAt is not { } reset || reset > now;
}

internal sealed record QuotaJournal(string Correlation, bool Fable, QuotaEvent[] Events,
    Dictionary<QuotaScope, DateTimeOffset> Warnings, Dictionary<QuotaScope, QuotaEvidence> Evidence,
    DateTimeOffset? PausedAt, DateTimeOffset? RestoredAt);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(QuotaJournal))]
internal sealed partial class QuotaLifecycleJson : JsonSerializerContext;

/// <summary>A host-owned, atomic journal per launched agent. Internal state and events are committed together.</summary>
internal sealed class QuotaLifecycleStore(string directory)
{
    public const string DirectoryName = "quota-lifecycle";
    public const string Warning = "quota-warning", Paused = "quota-paused", Restored = "quota-restored";
    private const string KeyFile = ".identity";
    private static readonly TimeSpan SameWindow = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, QuotaJournal> _journals = [];
    private readonly HashSet<string> _unreadable = [];
    private readonly Dictionary<(string Distro, string Provider, string Account), DateTimeOffset> _availabilityReads = [];
    private byte[]? _key;

    internal bool HasPending => Open(create: false) && _journals.Values.Any(journal => journal.PausedAt is not null);
    internal bool IsPending(string distro, string provider, string account)
    {
        var correlation = Correlation(distro, provider, account);
        return _journals.Values.Any(journal => journal.PausedAt is not null && journal.Correlation == correlation);
    }

    internal bool IsPaused(string distro, string provider, string account, string launch) =>
        Open(create: false) && _journals.GetValueOrDefault(Session(Correlation(distro, provider, account), launch))?.PausedAt is not null;

    private bool Open(bool create)
    {
        if (_key is not null) return true;
        try
        {
            if (!Directory.Exists(directory) && !create) return false;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, KeyFile);
            if (!File.Exists(path) && create && !Directory.EnumerateFiles(directory, "*.json").Any())
                AtomicWrite(path, RandomNumberGenerator.GetBytes(32));
            var key = File.ReadAllBytes(path);
            if (key.Length != 32) return false;
            foreach (var journalPath in Directory.EnumerateFiles(directory, "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(journalPath);
                try
                {
                    if (JsonSerializer.Deserialize(File.ReadAllBytes(journalPath), QuotaLifecycleJson.Default.QuotaJournal)
                        is { Events: { Length: > 0 }, Evidence: not null, Warnings: not null } journal &&
                        journal.Events.All(e => e.V == 1 && e.Session == id))
                        _journals[id] = journal;
                    else _unreadable.Add(id);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    _unreadable.Add(id);
                }
            }
            _key = key;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private string Opaque(string input) => Convert.ToHexStringLower(HMACSHA256.HashData(_key!, Encoding.UTF8.GetBytes(input)));
    private string Correlation(string distro, string provider, string account) => Opaque($"account\0{distro}\0{provider}\0{account}");
    private string Session(string correlation, string launch) => Opaque($"session\0{correlation}\0{launch}");

    private QuotaJournal? Get(string correlation, string id, bool fable)
    {
        if (_unreadable.Contains(id)) return null;
        return _journals.GetValueOrDefault(id) ?? new QuotaJournal(correlation, fable, [], [], [], null, null);
    }

    internal QuotaEvent? Warn(string distro, string provider, string account, string launch, bool fable, QuotaScope scope,
        DateTimeOffset? resetAt, DateTimeOffset now)
    {
        if (!Open(create: true)) return null;
        var correlation = Correlation(distro, provider, account);
        var id = Session(correlation, launch);
        if (Get(correlation, id, fable) is not { PausedAt: null } journal) return null;
        if (journal.Warnings.TryGetValue(scope, out var previous) &&
            (resetAt is not { } reset || (previous - reset).Duration() < SameWindow))
            return null;
        var entry = NewEvent(Warning, id, provider, now, resetAt);
        var warnings = new Dictionary<QuotaScope, DateTimeOffset>(journal.Warnings) { [scope] = resetAt ?? now };
        return Save(id, journal with { Events = [.. journal.Events, entry], Warnings = warnings }) ? entry : null;
    }

    internal void Observe(string distro, string provider, string account, IReadOnlyList<(string Launch, bool Fable)> running,
        AccountLimits limits, DateTimeOffset now, bool? accountBlocked = null, bool creditsVerified = true)
    {
        if (limits.At is not { } at || at > now) return;
        var source = (distro, provider, account);
        if (_availabilityReads.TryGetValue(source, out var latest) && at < latest) return;
        if (accountBlocked is not null) _availabilityReads[source] = at;
        var hasUsableCredits = creditsVerified && limits.Credits?.Available == true;
        var reading = Measurements(limits, at, now, accountBlocked, hasUsableCredits);
        if (reading.Count == 0) return;
        var blocking = reading.Any(window => window.Value.Blocked);
        if (!Open(create: blocking && running.Count > 0)) return;

        var correlation = Correlation(distro, provider, account);
        var active = running.ToDictionary(tab => Session(correlation, tab.Launch), tab => tab.Fable, StringComparer.Ordinal);
        // Include previously paused launches even after the tab is closed, switched, removed or the app is restarted.
        var ids = active.Keys.Concat(_journals.Where(p => p.Value.Correlation == correlation && p.Value.PausedAt is not null)
            .Select(p => p.Key)).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in ids)
        {
            if (Get(correlation, id, active.GetValueOrDefault(id)) is not { } journal) continue;
            var applicable = reading.Where(p => p.Key != QuotaScope.Fable || journal.Fable).ToArray();
            if (journal.PausedAt is not { } pausedAt)
            {
                if (!applicable.Any(p => p.Value.Blocked) || at <= journal.RestoredAt) continue;
                var reset = EstimatedReset(applicable);
                var entry = NewEvent(Paused, id, provider, now, reset);
                var evidence = applicable.ToDictionary(p => p.Key, p => p.Value);
                Save(id, journal with { Events = [.. journal.Events, entry], PausedAt = at, Evidence = evidence });
                continue;
            }

            if (at <= pausedAt) continue;
            var updated = new Dictionary<QuotaScope, QuotaEvidence>(journal.Evidence);
            var changed = false;
            foreach (var (scope, value) in applicable)
            {
                if (updated.TryGetValue(scope, out var old) && value.At <= old.At) continue;
                updated[scope] = value;
                changed = true;
            }
            if (provider == "codex" && accountBlocked == false)
            {
                // Codex explicitly validates ordinary usage for the active account. Its display percentages can lag.
                foreach (var (scope, value) in updated.ToArray())
                    if (value.At <= at) updated[scope] = new(at, false, null);
            }
            if (!changed) continue;

            // An earlier clear cannot clear a later block, and a missing previously observed window is still unknown.
            if ((!journal.Fable || updated.ContainsKey(QuotaScope.Fable)) &&
                (provider != "codex" || updated.ContainsKey(QuotaScope.Account)) &&
                updated.Values.All(v => !v.Blocked && v.At > pausedAt && v.IsCurrent(now)))
            {
                var restored = NewEvent(Restored, id, provider, now, null);
                Save(id, journal with { Events = [.. journal.Events, restored], PausedAt = null, RestoredAt = updated.Values.Max(v => v.At),
                    Evidence = [], Warnings = [] });
            }
            else Save(id, journal with { Evidence = updated });
        }
    }

    private static Dictionary<QuotaScope, QuotaEvidence> Measurements(AccountLimits limits, DateTimeOffset at, DateTimeOffset now,
        bool? accountBlocked, bool hasUsableCredits)
    {
        var result = new Dictionary<QuotaScope, QuotaEvidence>();
        void Add(QuotaScope scope, LimitWindow? window, bool absent = false)
        {
            if (absent && window is null) result[scope] = new(at, false, null);
            if (window is null || window.ResetsAt <= now || !double.IsFinite(window.UsedPercent)) return;
            if (window.UsedPercent < 100 || hasUsableCredits || accountBlocked == false)
                result[scope] = new(at, false, window.ResetsAt);
            else if (limits.Credits?.Available != true) result[scope] = new(at, true, window.ResetsAt);
        }
        Add(QuotaScope.Session, limits.Session, limits.SessionAbsent);
        Add(QuotaScope.Week, limits.Week, limits.WeekAbsent);
        Add(QuotaScope.Fable, limits.Fable);
        if (limits.Spend is { } spend) Add(QuotaScope.Spend, new LimitWindow(spend.UsedPercent, spend.ResetsAt));
        if (hasUsableCredits) result[QuotaScope.Account] = new(at, false, null);
        else if (accountBlocked is { } blocked && (!blocked || limits.Credits?.Available != true))
            result[QuotaScope.Account] = new(at, blocked, null);
        return result;
    }

    private static DateTimeOffset? EstimatedReset(IReadOnlyList<KeyValuePair<QuotaScope, QuotaEvidence>> evidence)
    {
        var blocked = evidence.Where(pair => pair.Key != QuotaScope.Account && pair.Value.Blocked).Select(p => p.Value).ToArray();
        // An account-level denial alone has no reset time. Otherwise the latest known blocking window is an estimate,
        // provided no other observed window has an unknown reset.
        return blocked.Length > 0 && blocked.All(v => v.ResetAt is not null) ? blocked.Max(v => v.ResetAt) : null;
    }

    private static QuotaEvent NewEvent(string kind, string session, string provider, DateTimeOffset now, DateTimeOffset? resetAt) =>
        new(1, Guid.NewGuid().ToString("N"), kind, session, provider, now.ToUniversalTime(), resetAt?.ToUniversalTime());

    private bool Save(string id, QuotaJournal journal)
    {
        try
        {
            AtomicWrite(Path.Combine(directory, id + ".json"),
                JsonSerializer.SerializeToUtf8Bytes(journal, QuotaLifecycleJson.Default.QuotaJournal));
            _journals[id] = journal;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

public sealed partial class MainViewModel
{
    private QuotaLifecycleStore? _quotaLifecycle;
    private DateTimeOffset _quotaRecoveryRefreshAt = DateTimeOffset.MinValue;
    private QuotaLifecycleStore QuotaLifecycle => _quotaLifecycle ??=
        new(ConfigStore.FileNextToConfig(QuotaLifecycleStore.DirectoryName));
    internal string QuotaDistro => _cfg.WslDistro;

    internal Task RefreshPendingQuotaRecoveryAsync()
    {
        if (!AccountLimitsEnabled || !QuotaLifecycle.HasPending) return Task.CompletedTask;
        var now = LimitsClock();
        if (now - _quotaRecoveryRefreshAt < IdleLimitsInterval) return Task.CompletedTask;
        _quotaRecoveryRefreshAt = now;

        var started = new List<Task>();
        var status = Setup.Status;
        _ = BatchLimitReads(() =>
        {
            foreach (var provider in Catalog.Llms.Where(cli => AccountLimitsProbe.Supports(cli)
                && (!status.Checked || status.Cli(cli)?.Installed == true)))
            {
                if (Accounts.Supports(provider) && AccountsEditor(provider) is { } editor)
                {
                    var pending = editor.Rows.Select(row => row.Key)
                        .Where(key => QuotaLifecycle.IsPending(QuotaDistro, provider, key)).ToHashSet(StringComparer.Ordinal);
                    if (pending.Count == 0) continue;
                    started.Add(editor.RefreshLimitsAsync(onlyAccounts: pending));
                    if (provider == "claude") started.AddRange(pending.Select(ReadFableQuotaAsync));
                }
                else if (QuotaLifecycle.IsPending(QuotaDistro, provider, ""))
                    started.Add(RefreshSingleAgentLimitsAsync(provider));
            }
            return Task.CompletedTask;
        });
        return Task.WhenAll(started);
    }

    // The track belongs to the shell; the provider launch also changes on an in-place restart of that shell.
    // The input is HMACed before it goes to disk or to an adapter.
    private static (string Id, DateTimeOffset At)? QuotaLaunch(TabViewModel row)
    {
        if (row is not { IsRunning: true, Restarting: false, Track: { } track, LaunchedAs: { } launched }
            || StartCommands.RunsOnce(launched)) return null;
        var at = row.CliStartAt ?? row.Session?.ReadLog(track.Id)?.CliStartAt;
        return at is >= 0 and <= 253402300799999
            ? ($"{track.Dir}\0{track.Id}\0{at}", DateTimeOffset.FromUnixTimeMilliseconds(at.Value)) : null;
    }

    private bool MayAutomaticallySwitchQuotaLaunch(TabViewModel tab, string provider, string account) =>
        !AccountLimitsEnabled || QuotaLaunch(tab) is { } launch && QuotaLifecycle.IsPaused(QuotaDistro, provider, account, launch.Id);

    internal void ObserveQuotaLifecycle(string distro, string provider, string key, AccountLimits limits, bool? accountBlocked = null,
        bool creditsVerified = true)
    {
        if (!AccountLimitsEnabled || limits.At is not { } at) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var running = new List<(string, bool)>();
            if (distro == _cfg.WslDistro)
                foreach (var tab in Tabs)
                    if (tab.LaunchedAs is { } launched && launched.Llm == provider && (launched.AccountDirectory ?? "") == key &&
                        QuotaLaunch(tab) is { } launch && launch.At.ToUnixTimeSeconds() <= at.ToUnixTimeSeconds())
                        running.Add((launch.Id, ClaudeFableUsage.IsFableModel(launched.Model)));
            QuotaLifecycle.Observe(distro, provider, key, running, limits, LimitsClock(), accountBlocked, creditsVerified);
        });
    }

    private QuotaEvent? RecordQuotaWarning(TabViewModel tab, string provider, string key, QuotaScope scope,
        double used, DateTimeOffset? resetAt, DateTimeOffset now, DateTimeOffset? observedAt) =>
        AccountLimitsEnabled && used < 100 && observedAt is { } observed && observed <= now &&
            QuotaLaunch(tab) is { } launch && launch.At.ToUnixTimeSeconds() <= observed.ToUnixTimeSeconds()
            ? QuotaLifecycle.Warn(_cfg.WslDistro, provider, key, launch.Id, ClaudeFableUsage.IsFableModel(tab.LaunchedAs!.Model),
                scope, resetAt, now)
            : null;
}
