using System.Text;
using System.Text.Json;

namespace BoosterAI;

/// <summary>
/// Finds the models the agent CLIs offer (#265): <c>agy models</c>, the Codex model cache and Claude Code's model
/// catalogs (#776), fetched in the background at most once per 24 h and cached on disk. Any failure falls back to the last cache and then to the built-in list.
/// </summary>
public static class ModelDiscovery
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(25);

    /// <summary>Lines "id&lt;TAB&gt;Display name"; the "Fetching..." line and anything with an unsafe id is skipped.</summary>
    public static string[] ParseAgy(string? output)
    {
        var ids = new List<string>();
        foreach (var line in (output ?? "").Split('\n'))
        {
            var tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            var id = line[..tab].Trim();
            if (Catalog.IsSafeModel(id) && !ids.Contains(id)) ids.Add(id);
        }
        return [.. ids];
    }

    /// <summary>The "slug" of every model in models_cache.json whose visibility is "list", in priority order.</summary>
    public static string[] ParseCodex(string? json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json ?? "");
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("models", out var models)
                || models.ValueKind != JsonValueKind.Array) return [];
            var found = new List<(int Priority, string Slug)>();
            foreach (var m in models.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                if (!m.TryGetProperty("slug", out var slug) || slug.ValueKind != JsonValueKind.String) continue;
                if (!m.TryGetProperty("visibility", out var vis) || vis.ValueKind != JsonValueKind.String || vis.GetString() != "list") continue;
                var priority = m.TryGetProperty("priority", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : int.MaxValue;
                var id = slug.GetString()!;
                if (Catalog.IsSafeModel(id)) found.Add((priority, id));
            }
            return [.. found.OrderBy(f => f.Priority).Select(f => f.Slug).Distinct()];
        }
        catch (JsonException) { return []; }
    }

    private const string ClaudeMark = "BOOSTER_CLAUDE_CATALOG";

    /// <summary>
    /// Bash that prints the newest model catalog of every Claude account (#776), each after a line with <see cref="ClaudeMark"/>.
    /// Claude Code writes <c>cache/model-catalog/&lt;id&gt;-cc.json</c> in its configuration directory; a directory that has been
    /// logged in to several accounts keeps one per login, and the latest written is the one in use.
    /// </summary>
    internal static string ClaudeScript(IEnumerable<string> accountDirectories)
    {
        var dirs = string.Join(' ', accountDirectories.Where(Accounts.IsValidDirectory).Distinct().Select(Accounts.ShellPath).Prepend("\"${CLAUDE_CONFIG_DIR:-$HOME/.claude}\""));
        return $"for d in {dirs}\ndo\nf=$(command ls -t \"$d\"/cache/model-catalog/*-cc.json 2>/dev/null | head -n 1)\n"
            + $"if [ -n \"$f\" ]\nthen printf '\\n%s\\n' {ClaudeMark}\nhead -c {MaxCatalog} \"$f\"\nfi\ndone\nprintf '\\n%s\\n' {ClaudeMark}";
    }

    private const int MaxCatalog = 2_000_000;

    /// <summary>
    /// The models in the output of <see cref="ClaudeScript"/> with their display names. The lists of several accounts are merged:
    /// first every model an account has in its main section, then those in the overflow section (older models). The catalog is
    /// Claude Code's internal cache, so anything unknown is skipped and a broken catalog does not hide another account's.
    /// </summary>
    public static (string[] Ids, Dictionary<string, string> Names) ParseClaude(string? output)
    {
        List<string> main = [], overflow = [];
        var names = new Dictionary<string, string>();
        // The first part is what the login shell printed before the first catalog, the last what it printed after them.
        var parts = ("\n" + (output ?? "").ReplaceLineEndings("\n")).Split("\n" + ClaudeMark + "\n");
        foreach (var json in parts.Skip(1).SkipLast(1))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (Child(doc.RootElement, "catalog") is not { } catalog || Child(catalog, "config") is not { } config
                    || Child(config, "models") is not { ValueKind: JsonValueKind.Array } models) continue;
                foreach (var m in models.EnumerateArray())
                {
                    if (Text(m, "id") is not { } id || !Catalog.IsSafeModel(id)) continue;
                    var section = Text(m, "section") switch { "main" => main, "overflow" => overflow, _ => null };
                    if (section is null) continue;
                    section.Add(id);
                    if (Text(m, "name")?.Trim() is { } name && IsName(name)) names.TryAdd(id, name);
                }
            }
            catch (JsonException) { }
        }
        return ([.. main.Concat(overflow).Distinct()], names);

        static JsonElement? Child(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;
        static string? Text(JsonElement e, string name) => Child(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    }

    private static bool IsName(string? s) => s is { Length: > 0 and < 100 } && !s.Any(char.IsControl);

    private static string CachePath => ConfigStore.FileNextToConfig("models-cache.json");

    /// <summary>Writes the cache; the time is passed in for tests.</summary>
    public static void SaveCache(string path, DateTime fetchedUtc, IReadOnlyDictionary<string, string[]> models,
        IReadOnlyDictionary<string, string>? names = null)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("fetched", fetchedUtc.ToString("o"));
            w.WriteStartObject("models");
            foreach (var (llm, ids) in models)
            {
                w.WriteStartArray(llm);
                foreach (var id in ids) w.WriteStringValue(id);
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.WriteStartObject("names");
            foreach (var (id, name) in names ?? new Dictionary<string, string>()) w.WriteString(id, name);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, Encoding.UTF8.GetString(ms.ToArray()));
    }

    /// <summary>Reads the cache; null when missing or broken. Unsafe ids are dropped.</summary>
    public static (DateTime Fetched, Dictionary<string, string[]> Models, Dictionary<string, string> Names)? LoadCache(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var fetched = DateTime.Parse(doc.RootElement.GetProperty("fetched").GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind);
            var result = new Dictionary<string, string[]>();
            foreach (var p in doc.RootElement.GetProperty("models").EnumerateObject())
                result[p.Name] = [.. p.Value.EnumerateArray().Select(e => e.GetString() ?? "").Where(Catalog.IsSafeModel)];
            var names = new Dictionary<string, string>();
            if (doc.RootElement.TryGetProperty("names", out var saved)) // absent before #776
                foreach (var p in saved.EnumerateObject())
                    if (p.Value.GetString() is { } name && IsName(name)) names[p.Name] = name;
            return (fetched, result, names);
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or FormatException or UnauthorizedAccessException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Loads the cache next to the config into the catalog, however old; false when there is none.</summary>
    internal static bool UseSaved()
    {
        if (LoadCache(CachePath) is not { Models.Count: > 0 } cache) return false;
        Catalog.SetDiscovered(cache.Models, cache.Names);
        return true;
    }

    /// <summary>
    /// Loads the cache into the catalog at once and, if it is missing or older than 24 h, fetches new lists on a worker thread.
    /// <paramref name="claudeDirectories"/> are the configuration directories of the extra Claude accounts.
    /// <paramref name="changed"/> runs (on that thread) when the catalog got new ids.
    /// </summary>
    public static Task RefreshAsync(string distro, IReadOnlyList<string> claudeDirectories, Action? changed = null)
    {
        // A fetch that is still running is not started twice.
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return Task.CompletedTask;
        try { return Start(distro, claudeDirectories, changed); }
        catch { Volatile.Write(ref _running, 0); throw; }
    }

    private static int _running;

    private static Task Start(string distro, IReadOnlyList<string> claudeDirectories, Action? changed)
    {
        var path = CachePath;
        var cache = LoadCache(path);
        if (UseSaved()) changed?.Invoke();
        // A cache without a claude entry is from before #776: fetch at once instead of waiting out its 24 h.
        if (cache is { } fresh && fresh.Models.ContainsKey("claude") && DateTime.UtcNow - fresh.Fetched < MaxAge && DateTime.UtcNow >= fresh.Fetched)
        {
            Volatile.Write(ref _running, 0);
            return Task.CompletedTask;
        }
        return Task.Run(() =>
        {
            try
            {
                var found = new Dictionary<string, string[]>(cache?.Models ?? []);
                var (agyOk, agyCode, agyOut) = Prerequisites.Run(Command(distro, "timeout -k 1 20 agy models </dev/null"), Limit);
                if (agyOk && agyCode == 0 && ParseAgy(agyOut) is { Length: > 0 } agy) found["agy"] = agy;
                var (cxOk, cxCode, cxOut) = Prerequisites.Run(Command(distro, "cat ~/.codex/models_cache.json </dev/null"), Limit);
                if (cxOk && cxCode == 0 && ParseCodex(cxOut) is { Length: > 0 } codex) found["codex"] = codex;
                var names = cache?.Names ?? [];
                var (clOk, clCode, clOut) = Prerequisites.Run(Command(distro, ClaudeScript(claudeDirectories)), Limit);
                if (clOk && clCode == 0)
                {
                    if (ParseClaude(clOut) is { Ids.Length: > 0 } claude) (found["claude"], names) = claude;
                    else found.TryAdd("claude", []); // read, but no catalog: the last list, else the built-in one
                }
                if (found.Values.All(ids => ids.Length == 0)) return;
                SaveCache(path, DateTime.UtcNow, found, names);
                Catalog.SetDiscovered(found, names);
                changed?.Invoke();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Silent: the last cache or the built-in list stays.
            }
            finally { Volatile.Write(ref _running, 0); }
        });
    }

    private static System.Diagnostics.ProcessStartInfo Command(string distro, string script) =>
        OperatingSystem.IsWindows()
            ? Prerequisites.Hidden("wsl.exe", ["-d", distro, "--exec", "bash", "-lic", script])
            : Prerequisites.Hidden("bash", ["-lic", script]);
}
