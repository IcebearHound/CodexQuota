using System.Buffers;
using System.Text.Json;

namespace Quota.Core;

/// <summary>Read-only token totals from local Codex rollouts. Only hourly counters and grouping metadata are cached.</summary>
public sealed class CodexUsageRollouts
{
    private readonly string home;
    private readonly TimeZoneInfo zone;
    private readonly CodexSessionCatalog catalog;
    private readonly AccountStore? cache;
    private DateTime? indexedFrom;
    private bool dirty;
    // Only the counters, resume position and grouping keys are needed after restart. Titles
    // are resolved from the live catalog and no raw JSONL record is ever written to the cache.
    internal sealed record Index(int Version, string Zone, DateTime Start, Dictionary<string, Checkpoint> Files);
    internal sealed record Hourly(DateTime Hour, string? Project, string? Model, bool Subscription, TokenTotals Tokens);
    internal sealed record Checkpoint(long Offset, long Length, DateTime Modified, DateTime Created, string? Id, string? Parent,
        DateTimeOffset Started, DateTimeOffset CounterAt, TokenTotals? Baseline, string? Project, string? Root, string? Cwd,
        string? Model, string? SessionModel, bool Forked, bool Incomplete, long CounterOffset, int CounterLength, Hourly[] Hours);
    private readonly SemaphoreSlim reading = new(1);
    private readonly Dictionary<string, Rollout> files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly EnumerationOptions Discovery = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

    public CodexUsageRollouts(string? home = null, TimeZoneInfo? zone = null, AccountStore? cache = null)
    {
        this.cache = cache;
        this.home = home ?? Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        this.zone = zone ?? TimeZoneInfo.Local;
        catalog = new(this.home);
    }

    public async Task<LocalTokenHistory> ReadAsync(DateTimeOffset now, CancellationToken token, IProgress<int>? progress = null)
    {
        await reading.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => Read(now, token, progress), token).ConfigureAwait(false); }
        finally { reading.Release(); }
    }

    private LocalTokenHistory Read(DateTimeOffset now, CancellationToken token, IProgress<int>? progress)
    {
        var start = TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(1 - UsageStatistics.RetentionDays);
        var cutoff = new DateTimeOffset(start, zone.GetUtcOffset(start)).UtcDateTime;
        var partial = false;
        var found = new List<FileInfo>();
        foreach (var folder in new[] { "sessions", "archived_sessions" })
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(Path.Combine(home, folder), "*.jsonl", Discovery))
                {
                    token.ThrowIfCancellationRequested();
                    // On Windows enumeration can report the old size until the writer closes.
                    var file = new FileInfo(path);
                    if (file.LastWriteTimeUtc >= cutoff) found.Add(file);
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { partial = true; }
        }
        try { if (OperatingSystem.IsWindows()) catalog.ReadDatabase(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Titles are optional.

        var selected = found.GroupBy(file => FilenameId(file.Name) ?? file.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(group => Canonical(group, group.Key)).ToArray();
        if (indexedFrom is null && cache?.LoadRolloutIndex() is { Version: 1, Files: not null } saved &&
            saved.Zone == zone.ToSerializedString() && saved.Start <= start)
        {
            indexedFrom = saved.Start;
            foreach (var (path, entry) in saved.Files)
                if (Rollout.Restore(entry) is { } restored) files[path] = restored;
        }
        if (indexedFrom > start) files.Clear(); // Clock rollback: re-read hours pruned on a later day.
        dirty |= indexedFrom != start;
        indexedFrom = start;
        var paths = selected.Select(f => f.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in files.Keys.Where(path => !paths.Contains(path)).ToArray()) { files.Remove(path); dirty = true; }

        var pending = new List<FileInfo>();
        foreach (var file in selected)
        {
            if (!files.TryGetValue(file.FullName, out var rollout)) files[file.FullName] = rollout = new();
            if (!rollout.Current(file, start)) pending.Add(file);
        }
        dirty |= pending.Count != 0;
        // Each worker owns one file; its cumulative counters must stay in log order.
        var failed = 0;
        var bytes = pending.Sum(f => files[f.FullName].BytesToRead(f));
        long processed = 0;
        void Advance(int count)
        {
            if (progress is null || bytes < 16 * 1024 * 1024) return;
            var after = Interlocked.Add(ref processed, count);
            var percent = after * 100 / bytes;
            if (percent > (after - count) * 100 / bytes && percent < 100) progress.Report((int)percent);
        }
        Parallel.ForEach(pending.OrderByDescending(f => f.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token }, file =>
        {
            try { files[file.FullName].Read(file, zone, start, token, Advance); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Interlocked.Exchange(ref failed, 1); }
        });
        partial |= failed != 0 || files.Values.Any(r => r.Incomplete);
        token.ThrowIfCancellationRequested();
        if (dirty && cache is not null && failed == 0)
        {
            try
            {
                cache.SaveRolloutIndex(new(1, zone.ToSerializedString(), start, files.ToDictionary(pair => pair.Key, pair => pair.Value.Save())));
                dirty = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Indexing is optional.
        }

        // Archived copies or replacement snapshots can coexist. Count one rollout per thread.
        var threads = selected.Where(file => files[file.FullName].Id is not null)
            .GroupBy(file => files[file.FullName].Id!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => files[Canonical(group, group.Key).FullName], StringComparer.OrdinalIgnoreCase);
        string TaskId(Rollout rollout)
        {
            var id = rollout.Id!;
            var parent = rollout.Parent;
            // Corrupt parent cycles must not hang the report or assign cost to a random task.
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
            while (parent is not null)
            {
                if (!visited.Add(parent)) return rollout.Id!;
                id = parent;
                parent = threads.GetValueOrDefault(id)?.Parent;
            }
            return id;
        }
        var slices = new List<TokenUsageSlice>();
        foreach (var rollout in threads.Values)
        {
            var task = TaskId(rollout);
            foreach (var (key, totals) in rollout.Hours)
                slices.Add(new(key.Hour, task, key.Project, key.Model, key.Subscription, totals));
        }
        var index = ReadTitleIndex(token);
        var titles = slices.Select(slice => slice.Task).Distinct().ToDictionary(id => id,
            id => catalog.Title(id) is { Length: > 0 } title ? title : index.GetValueOrDefault(id) ?? "");
        return new(slices.ToArray(), titles, partial);
    }

    private FileInfo Canonical(IEnumerable<FileInfo> files, string id)
    {
        var current = catalog.CurrentRollout(id);
        return files.OrderByDescending(f => current is not null && string.Equals(current, CodexSessionCatalog.NormalizeRolloutPath(f.FullName), StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Length).ThenBy(f => f.FullName, StringComparer.Ordinal).First();
    }

    private static string? FilenameId(string name) => name.Length < 42 ? null : CodexThreadLink.NormalizeId(name[^42..^6]);

    private Dictionary<string, string> ReadTitleIndex(CancellationToken token)
    {
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = File.Open(Path.Combine(home, "session_index.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var entry = JsonDocument.Parse(line);
                    if (CodexThreadLink.NormalizeId(entry.RootElement.Str("id")) is { } id && entry.RootElement.Str("thread_name") is { Length: > 0 } title)
                        titles[id] = title.Replace('\r', ' ').Replace('\n', ' ');
                }
                catch (JsonException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return titles;
    }

    private sealed class Rollout
    {
        private const int RecordLimit = 4 * 1024 * 1024;
        private long offset, length = -1, counterOffset;
        private int counterLength;
        private DateTime modified, created;
        private DateTimeOffset sessionStarted, counterAt;
        private TokenTotals? baseline;
        private string? project, root, cwd, model, sessionModel;
        private bool forked;
        public string? Id { get; private set; }
        public string? Parent { get; private set; }
        public bool Incomplete { get; private set; }
        public Dictionary<(DateTime Hour, string? Project, string? Model, bool Subscription), TokenTotals> Hours { get; } = [];

        public Checkpoint Save() => new(offset, length, modified, created, Id, Parent, sessionStarted, counterAt,
            baseline, project, root, cwd, model, sessionModel, forked, Incomplete, counterOffset, counterLength,
            Hours.Select(h => new Hourly(h.Key.Hour, h.Key.Project, h.Key.Model, h.Key.Subscription, h.Value)).ToArray());

        public static Rollout? Restore(Checkpoint entry)
        {
            if (entry is not { Hours: not null, Offset: >= 0 } || entry.Offset > entry.Length ||
                entry.CounterOffset < 0 || entry.CounterLength is < 0 or > RecordLimit || entry.CounterOffset > entry.Offset - entry.CounterLength ||
                entry.Created == default || entry.Modified == default || entry.Id != CodexThreadLink.NormalizeId(entry.Id)) return null;
            var result = new Rollout
            {
                offset = entry.Offset, length = entry.Length, modified = entry.Modified, created = entry.Created,
                counterOffset = entry.CounterOffset, counterLength = entry.CounterLength,
                Id = entry.Id, Parent = entry.Parent, sessionStarted = entry.Started, counterAt = entry.CounterAt,
                baseline = entry.Baseline, project = entry.Project, root = entry.Root, cwd = entry.Cwd,
                model = entry.Model, sessionModel = entry.SessionModel, forked = entry.Forked, Incomplete = entry.Incomplete
            };
            foreach (var h in entry.Hours)
            {
                if (h is null || h.Tokens.Total <= 0 || !result.Hours.TryAdd((h.Hour, h.Project, h.Model, h.Subscription), h.Tokens)) return null;
            }
            return result;
        }

        public bool Current(FileInfo file, DateTime start)
        {
            foreach (var old in Hours.Keys.Where(key => key.Hour < start).ToArray()) Hours.Remove(old);
            return file.Length == length && file.LastWriteTimeUtc == modified && file.CreationTimeUtc == created;
        }

        public long BytesToRead(FileInfo file) =>
            file.CreationTimeUtc == created && file.Length > length ? file.Length - offset : file.Length;

        // A rewritten file may be larger but have the same creation time. Recheck the last
        // cumulative event at its saved byte position before trusting an apparent append.
        private bool CanResume(FileStream stream)
        {
            if (offset == 0) return true;
            if (counterLength == 0) return false;
            stream.Position = counterOffset;
            var record = new byte[counterLength];
            stream.ReadExactly(record);
            try
            {
                using var json = JsonDocument.Parse(record);
                var item = json.RootElement;
                return item.ValueKind == JsonValueKind.Object && item.Str("type") == "event_msg" &&
                    DateTimeOffset.TryParse(item.Str("timestamp"), out var at) && at == counterAt &&
                    item.TryGetProperty("payload", out var data) && data.ValueKind == JsonValueKind.Object &&
                    data.Str("type") == "token_count" && data.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object &&
                    info.TryGetProperty("total_token_usage", out var total) && Counts(total) == baseline;
            }
            catch (JsonException) { return false; }
        }

        public void Read(FileInfo file, TimeZoneInfo zone, DateTime start, CancellationToken token, Action<int> advance)
        {
            var changed = file.LastWriteTimeUtc;
            var creation = file.CreationTimeUtc;
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.SequentialScan);
            var end = stream.Length;
            if (creation != created || end <= length || offset > end || !CanResume(stream))
            {
                counterOffset = offset = 0; counterLength = 0; length = -1; created = creation; Id = Parent = project = root = cwd = model = sessionModel = null;
                baseline = null; sessionStarted = counterAt = default; forked = Incomplete = false; Hours.Clear();
            }
            stream.Position = offset;
            var buffer = ArrayPool<byte>.Shared.Rent(end - offset > 128 * 1024 ? 512 * 1024 : 128 * 1024);
            var pending = new ArrayBufferWriter<byte>();
            var skip = false;
            try
            {
                while (stream.Position < end)
                {
                    token.ThrowIfCancellationRequested();
                    var position = stream.Position;
                    var count = stream.Read(buffer, 0, (int)Math.Min(end - position, buffer.Length));
                    if (count == 0) throw new EndOfStreamException();
                    advance(count);
                    var remaining = buffer.AsMemory(0, count);
                    while (!remaining.IsEmpty)
                    {
                        var newline = remaining.Span.IndexOf((byte)'\n');
                        var segment = newline < 0 ? remaining : remaining[..newline];
                        if (!skip && pending.WrittenCount == 0) skip = IgnorePayload(segment.Span);
                        if (!skip)
                        {
                            if (pending.WrittenCount == 0 && newline >= 0) Apply(segment, zone, start);
                            else if (pending.WrittenCount + segment.Length <= RecordLimit)
                            {
                                pending.Write(segment.Span);
                                if (newline >= 0) Apply(pending.WrittenMemory, zone, start);
                            }
                            else
                            {
                                if (Relevant(pending.WrittenSpan)) Incomplete = true;
                                skip = true;
                            }
                        }
                        if (newline < 0) break;
                        offset = position + count - remaining.Length + newline + 1;
                        pending.ResetWrittenCount(); skip = false;
                        remaining = remaining[(newline + 1)..];
                    }
                }
                if (stream.Position == end) { length = end; modified = changed; }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        // Most bytes are chat text, images and tool output. For Codex's standard envelope we
        // can discard those lines before buffering a multi-megabyte record across reads.
        // Other key orders, whitespace and split headers fall back to the regular parser.
        private static bool IgnorePayload(ReadOnlySpan<byte> line)
        {
            if (!line.StartsWith("{\"timestamp\":\""u8)) return false;
            var rest = line["{\"timestamp\":\""u8.Length..];
            var end = rest.IndexOf((byte)'"');
            if (end < 0) return false;
            rest = rest[(end + 1)..];
            if (rest.StartsWith(",\"type\":\"response_item\","u8)) return true;
            ReadOnlySpan<byte> prefix = ",\"type\":\"event_msg\",\"payload\":{\"type\":\""u8;
            if (!rest.StartsWith(prefix)) return false;
            var type = rest[prefix.Length..];
            var close = type.IndexOf((byte)'"');
            return close > 0 && !type[..close].Contains((byte)'\\') &&
                !type[..close].SequenceEqual("token_count"u8) && !type[..close].SequenceEqual("task_started"u8);
        }

        private static bool Relevant(ReadOnlySpan<byte> line) => line.IndexOf("\"session_meta\""u8) >= 0 ||
            line.IndexOf("\"turn_context\""u8) >= 0 || line.IndexOf("\"token_count\""u8) >= 0 || line.IndexOf("\"task_started\""u8) >= 0;

        private void Apply(ReadOnlyMemory<byte> line, TimeZoneInfo zone, DateTime start)
        {
            if (!Relevant(line.Span)) return;
            if (line.Span.StartsWith("\uFEFF"u8)) line = line[3..];
            try
            {
                using var json = JsonDocument.Parse(line);
                var record = json.RootElement;
                if (record.ValueKind != JsonValueKind.Object || !record.TryGetProperty("payload", out var data) || data.ValueKind != JsonValueKind.Object)
                    return;
                var type = record.Str("type");
                if (type == "session_meta")
                {
                    if (Id is not null) return;
                    Id = CodexThreadLink.NormalizeId(data.Str("id"));
                    var fork = CodexThreadLink.NormalizeId(data.Str("forked_from_id"));
                    var parent = CodexThreadLink.NormalizeId(data.Str("parent_thread_id"));
                    data.TryGetProperty("source", out var source);
                    if (data.Bool("attached_thread") == true) Parent = parent ?? fork;
                    else if (CodexSessionCatalog.IsInternalSource(data.Str("thread_source"), source))
                        Parent = parent ?? SpawnParent(source) ?? fork;
                    // Isolated workers can inherit context without inheriting the parent's usage counters.
                    forked = data.Bool("attached_thread") == true || fork is not null && data.Long("subagent_history_start_ordinal") is null;
                    if (DateTimeOffset.TryParse(record.Str("timestamp") ?? data.Str("timestamp"), out var session)) sessionStarted = session;
                    cwd = Folder(data.Str("cwd"));
                    if (data.TryGetProperty("runtime_workspace_roots", out var roots) && roots.ValueKind == JsonValueKind.Array && roots.GetArrayLength() == 1
                        && roots[0].ValueKind == JsonValueKind.String) root = Folder(roots[0].GetString());
                    project = Project(cwd);
                    model = sessionModel = Nonempty(data.Str("model"));
                    return;
                }
                if (Id is null || !DateTimeOffset.TryParse(record.Str("timestamp"), out var time)) return;
                if (type == "turn_context" && time >= sessionStarted)
                {
                    model = Nonempty(data.Str("model")) ?? sessionModel;
                    project = Project(Folder(data.Str("cwd")) ?? cwd);
                }
                if (type != "event_msg") return;
                if (data.Str("type") == "task_started" && time >= sessionStarted) { model = sessionModel; project = Project(cwd); }
                if (time < counterAt || data.Str("type") != "token_count" || !data.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object
                    || !info.TryGetProperty("total_token_usage", out var total) || Counts(total) is not { } counts) return;
                var previous = baseline;
                counterOffset = offset; counterLength = line.Length;
                baseline = counts; counterAt = time; // Repeated quota-only events report the same counters.
                if (time < sessionStarted) return; // Copied history supplies a baseline, never new usage.
                if (previous is null || counts.Total < previous.Value.Total)
                {
                    // A fresh counter can start at zero only when the log proves this is the first increment.
                    if ((forked && previous is null) || !info.TryGetProperty("last_token_usage", out var last) || Counts(last) != counts) return;
                    previous = default(TokenTotals);
                }
                var delta = counts - previous.Value;
                if (delta.Total <= 0) return;
                if (delta.Input < 0 || delta.CachedInput < 0 || delta.Output < 0)
                {
                    // Some older counters omit a component. Retain the reported total, not a negative component.
                    delta = delta with { Input = Math.Max(0, delta.Input), CachedInput = Math.Max(0, delta.CachedInput), Output = Math.Max(0, delta.Output) };
                }
                var local = TimeZoneInfo.ConvertTime(time, zone).DateTime;
                if (local.Date < start) return;
                var key = (local.Date.AddHours(local.Hour), project, model, Subscription(data));
                Hours[key] = Hours.GetValueOrDefault(key) + delta;
            }
            catch (JsonException) { Incomplete = true; }
        }

        private string? Project(string? directory)
        {
            if (root is null || directory is null) return root ?? directory;
            var relative = Path.GetRelativePath(root, directory);
            return Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                ? directory : root;
        }

        private static string? Folder(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
            try { return Path.TrimEndingDirectorySeparator(CodexSessionCatalog.NormalizeRolloutPath(path)); }
            catch (ArgumentException) { return null; }
        }

        private static string? Nonempty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        private static string? SpawnParent(JsonElement source) => source.ValueKind == JsonValueKind.Object
            && source.TryGetProperty("subagent", out var agent) && agent.ValueKind == JsonValueKind.Object
            && agent.TryGetProperty("thread_spawn", out var spawn) ? CodexThreadLink.NormalizeId(spawn.Str("parent_thread_id")) : null;

        private static TokenTotals? Counts(JsonElement usage)
        {
            var input = usage.Long("input_tokens") ?? 0;
            var output = usage.Long("output_tokens") ?? 0;
            var cached = usage.Long("cached_input_tokens") ?? 0;
            var total = usage.Long("total_tokens");
            if (total is null && (usage.Long("input_tokens") is not null || usage.Long("output_tokens") is not null) &&
                input >= 0 && output >= 0 && input <= long.MaxValue - output) total = input + output;
            return total is >= 0 && input >= 0 && cached >= 0 && output >= 0 ? new(total.Value, input, cached, output) : null;
        }

        private static bool Subscription(JsonElement data)
        {
            if (!data.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object ||
                !string.Equals(limits.Str("limit_id") ?? "codex", "codex", StringComparison.OrdinalIgnoreCase)) return false;
            static bool Window(JsonElement rates, string key) => rates.TryGetProperty(key, out var window)
                && window.Long("window_minutes") is 300 or 10080 && window.TryGetProperty("used_percent", out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var percent) && percent >= 0 && double.IsFinite(percent);
            return Window(limits, "primary") || Window(limits, "secondary");
        }
    }
}
