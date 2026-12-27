using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Quota.Core;

public enum CodexActivityKind { Unknown, Offline, Working, NeedsInput, Completed, Error, Paused, Idle }
public enum CodexActivityReadIssue { None, ProcessMetadataUnavailable, SessionsMissing, NoSessionEvents, SessionsInaccessible, ReadFailed }
public sealed record CodexInterruptedTask(string ThreadId, DateTimeOffset? InterruptedAt);
public sealed record CodexObservedTurn(string ThreadId, string? TurnId, DateTimeOffset StartedAt,
    DateTimeOffset LastActivityAt, CodexActivityKind Kind, bool QuotaBlocked)
{
    public bool IsDesktop { get; init; }
    public bool WaitingForInput { get; init; }
}
public sealed record CodexActivitySnapshot(CodexActivityKind Kind, int Running = 0, int Waiting = 0, int Tracked = 0, string AttentionToken = "", IReadOnlyList<CodexInterruptedTask>? InterruptedTasks = null, CodexActivityReadIssue ReadIssue = CodexActivityReadIssue.None, IReadOnlyList<CodexSessionIssue>? SessionIssues = null)
{
    public IReadOnlyDictionary<string, string> FrenzyGoals { get; init; } = new Dictionary<string, string>();
    public double? OutputTokensPerSecond { get; init; }
    public string? RestartThreadId { get; init; }
    public string? QuotaBlockedThreadId { get; init; }
    public IReadOnlyList<CodexObservedTurn> Turns { get; init; } = [];
    public IReadOnlySet<string>? PendingInputKeys { get; init; }
}

public sealed class CodexActivityCheckpoint
{
    public CodexActivityKind Kind { get; set; }
    public DateTimeOffset? InterruptedAt { get; set; }
    public string? ThreadId { get; set; }
    public string? IssueToken { get; set; }
    public DateTimeOffset? IssueAt { get; set; }
}
public sealed class CodexActivityJournal
{
    public string HomeKey { get; set; } = "";
    public DateTimeOffset? ProcessStarted { get; set; }
    public Dictionary<string, CodexActivityCheckpoint> Sessions { get; set; } = [];
}

public sealed class CodexSessionActivity(string? threadId = null)
{
    public string? ThreadId { get; private set; } = CodexThreadLink.NormalizeId(threadId);
    public DateTimeOffset? InterruptedAt { get; private set; }
    public DateTimeOffset? IssueAt { get; private set; }
    public string? IssueToken { get; private set; }
    public string? AttachedParentId { get; private set; }
    internal bool IsDesktop { get; set; }
    internal bool IsInternal { get; private set; }
    private readonly Dictionary<string, bool> inputs = [];
    private CodexActivityKind activity;
    private bool terminal;
    private string? turn;
    public DateTimeOffset LastStartedAt { get; private set; }
    private DateTimeOffset lastActivityAt;
    private DateTimeOffset? quotaBlockedAt;
    public CodexActivityKind Kind => activity == CodexActivityKind.Error ? activity : inputs.Count > 0 ? CodexActivityKind.NeedsInput : activity;
    internal CodexObservedTurn ObserveTurn() => new(ThreadId!, turn, LastStartedAt, lastActivityAt, Kind,
        Kind == CodexActivityKind.Error && quotaBlockedAt is not null) { IsDesktop = IsDesktop, WaitingForInput = inputs.Count > 0 };

    public void Apply(JsonElement record, long? eventPosition = null)
    {
        if (record.ValueKind != JsonValueKind.Object) return;
        if (!record.TryGetProperty("payload", out var data) || data.ValueKind != JsonValueKind.Object) return;
        var type = data.Str("type");
        if (record.Str("type") == "session_meta")
        {
            ThreadId = CodexThreadLink.NormalizeId(data.Str("id")) ?? ThreadId;
            IsDesktop |= data.Str("originator") == "Codex Desktop";
            if (data.Bool("attached_thread") == true) AttachedParentId = CodexThreadLink.NormalizeId(data.Str("forked_from_id"));
            data.TryGetProperty("source", out var source);
            IsInternal |= CodexSessionCatalog.IsInternalSource(data.Str("thread_source"), source);
            return;
        }
        var observedAt = DateTimeOffset.TryParse(record.Str("timestamp"), out var timestamp) ? timestamp : DateTimeOffset.MinValue;
        var recordType = record.Str("type");
        if (recordType is "event_msg" or "response_item" && observedAt > lastActivityAt) lastActivityAt = observedAt;
        if (recordType == "event_msg")
        {
            switch (type)
            {
                case "task_started":
                    if (terminal || turn is null || turn != data.Str("turn_id")) inputs.Clear();
                    IssueToken = null; IssueAt = null; quotaBlockedAt = null;
                    turn = data.Str("turn_id"); terminal = false; InterruptedAt = null; activity = CodexActivityKind.Working; LastStartedAt = observedAt; return;
                case "task_complete":
                    if (turn is not null && data.Str("turn_id") is { } completed && turn != completed) return;
                    terminal = true;
                    var failed = data.TryGetProperty("error", out var error) && error.ValueKind is not JsonValueKind.Null and not JsonValueKind.False;
                    // Codex can emit the quota error separately, then close the turn without repeating it.
                    if (failed) quotaBlockedAt = IsUsageLimitError(error) ? observedAt : null;
                    else if (activity != CodexActivityKind.Error || !string.IsNullOrWhiteSpace(data.Str("last_agent_message"))) quotaBlockedAt = null;
                    activity = failed || quotaBlockedAt is not null ? CodexActivityKind.Error : CodexActivityKind.Completed;
                    // An async question can outlive an empty handoff, but not a final answer.
                    // Synchronous prompts and approvals only exist while the turn is running.
                    if (activity == CodexActivityKind.Error || !string.IsNullOrWhiteSpace(data.Str("last_agent_message"))) inputs.Clear();
                    else ClearSynchronousInputs();
                    if (activity == CodexActivityKind.Error) SetIssue(record, observedAt, eventPosition);
                    return;
                case "turn_aborted":
                    if (turn is not null && data.Str("turn_id") is { } aborted && turn != aborted) return;
                    inputs.Clear(); terminal = true; quotaBlockedAt = null; InterruptedAt = observedAt == DateTimeOffset.MinValue ? null : observedAt; activity = CodexActivityKind.Paused; SetIssue(record, observedAt, eventPosition); return;
                case "error":
                case "system_error":
                    quotaBlockedAt = IsUsageLimitError(data) ? observedAt : null;
                    activity = CodexActivityKind.Error; SetIssue(record, observedAt, eventPosition); return;
                case "exec_approval_request":
                case "apply_patch_approval_request":
                case "request_user_input":
                    if (!terminal) inputs[data.Str("call_id") ?? data.Str("id") ?? type] = false;
                    return;
                case "exec_approval_response":
                case "apply_patch_approval_response":
                    if ((data.Str("call_id") ?? data.Str("id")) is { } approved) inputs.Remove(approved);
                    else ClearSynchronousInputs();
                    if (!terminal) activity = CodexActivityKind.Working;
                    return;
                case "item_completed":
                    if (!terminal && data.TryGetProperty("item", out var item) && item.Str("type") == "UserMessage") activity = CodexActivityKind.Working;
                    return;
            }
        }
        if (recordType != "response_item") return;
        switch (type)
        {
            case "function_call":
            case "custom_tool_call":
                if (terminal) break;
                activity = CodexActivityKind.Working;
                var name = data.Str("name")?.Split('.').Last();
                if (name is "request_user_input" or "request_user_input_async" or "request_permissions")
                    inputs[data.Str("call_id") ?? name] = name == "request_user_input_async";
                break;
            case "function_call_output":
            case "custom_tool_call_output":
                if (data.Str("call_id") is { } call && inputs.TryGetValue(call, out var asynchronous))
                {
                    if (!asynchronous || !Accepted(data)) inputs.Remove(call);
                }
                if (!terminal && activity != CodexActivityKind.Error) activity = CodexActivityKind.Working;
                break;
            case "message":
                if (data.Str("role") == "user") AcceptInput(data);
                else if (!terminal && data.Str("role") == "assistant")
                {
                    var final = data.Str("phase") is "final" or "final_answer";
                    if (final) inputs.Clear();
                    activity = final ? CodexActivityKind.Completed : CodexActivityKind.Working;
                }
                break;
            case "reasoning": if (!terminal) activity = CodexActivityKind.Working; break;
        }
    }

    internal static bool IsUsageLimitError(JsonElement error)
        => (error.Str("codex_error_info") ?? error.Str("codexErrorInfo")) is "usageLimitExceeded" or "usage_limit_exceeded";

    private void SetIssue(JsonElement record, DateTimeOffset observedAt, long? eventPosition)
    {
        IssueAt = observedAt == DateTimeOffset.MinValue ? null : observedAt;
        var identity = $"{activity}/{eventPosition}/{record.GetRawText()}";
        IssueToken = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }
    public void MarkInterrupted(DateTimeOffset? interruptedAt = null, string? occurrence = null)
    {
        activity = CodexActivityKind.Paused; InterruptedAt = interruptedAt; terminal = true; quotaBlockedAt = null; inputs.Clear();
        IssueAt = interruptedAt; IssueToken = occurrence ?? $"interrupted/{interruptedAt?.UtcTicks}";
    }

    private void ClearSynchronousInputs()
    {
        if (inputs.Count == 0) return;
        foreach (var input in inputs.Where(input => !input.Value).ToArray()) inputs.Remove(input.Key);
    }

    private void AcceptInput(JsonElement message)
    {
        var text = message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? string.Join("\n", content.EnumerateArray().Select(item => item.Str("text"))) : "";
        if (text.Contains("<send_user_message_question_reply>", StringComparison.Ordinal))
        {
            foreach (var answered in inputs.Keys.Where(id => text.Contains(id, StringComparison.Ordinal)).ToArray()) inputs.Remove(answered);
        }
        else { inputs.Clear(); quotaBlockedAt = null; }
        terminal = false; activity = CodexActivityKind.Working;
    }
    private static bool Accepted(JsonElement data)
    {
        if (data.Str("output") is not { } output) return false;
        try { using var result = JsonDocument.Parse(output); return result.RootElement.Bool("accepted") == true; }
        catch (JsonException) { return false; }
    }

    public static CodexActivitySnapshot Aggregate(IEnumerable<CodexSessionActivity> sessions) => Aggregate(sessions, null, null);

    internal static CodexActivitySnapshot Aggregate(IEnumerable<CodexSessionActivity> sessions, DateTimeOffset? restartSince, DateTimeOffset? quotaErrorSince)
    {
        var observations = sessions.ToArray();
        var states = observations.Select(session => session.Kind).Where(kind => kind != CodexActivityKind.Unknown).ToArray();
        var running = states.Count(kind => kind == CodexActivityKind.Working);
        var waiting = observations.Count(session => session.inputs.Count > 0);
        var kind = states.Contains(CodexActivityKind.Error) ? CodexActivityKind.Error
            : states.Contains(CodexActivityKind.Paused) ? CodexActivityKind.Paused
            : waiting > 0 ? CodexActivityKind.NeedsInput
            : running > 0 ? CodexActivityKind.Working
            : states.Length > 0 ? CodexActivityKind.Completed : CodexActivityKind.Unknown;
        // Only a new request needs an alert. Answering part of a batch also changes the aggregate token.
        var pending = waiting == 0 ? null : observations.SelectMany(session =>
            session.inputs.Keys.Select(id => $"{session.ThreadId}/{id}")).ToHashSet(StringComparer.Ordinal);
        var attention = pending is null ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", pending.Order(StringComparer.Ordinal)))));
        var interrupted = observations.Where(session => session.Kind == CodexActivityKind.Paused && session.ThreadId is not null)
            .Select(session => new CodexInterruptedTask(session.ThreadId!, session.InterruptedAt))
            .OrderByDescending(task => task.InterruptedAt).DistinctBy(task => task.ThreadId).ToArray();
        var snapshot = new CodexActivitySnapshot(kind, running, waiting, states.Length, attention, interrupted.Length > 0 ? interrupted : null)
        { PendingInputKeys = pending };
        if (restartSince is null) return snapshot;
        var visible = observations.Where(session => session.ThreadId is not null && !session.IsInternal && session.AttachedParentId is null);
        return snapshot with
        {
            Turns = visible.Select(session => session.ObserveTurn()).ToArray(),
            RestartThreadId = visible.Where(session => session.Kind == CodexActivityKind.Working && session.lastActivityAt >= restartSince)
                .MaxBy(session => session.lastActivityAt)?.ThreadId,
            QuotaBlockedThreadId = visible.Where(session => session.quotaBlockedAt >= restartSince && session.quotaBlockedAt >= quotaErrorSince)
                .MaxBy(session => session.quotaBlockedAt)?.ThreadId
        };
    }
}

public sealed class CodexActivityMonitor
{
    private readonly string sessionsRoot;
    private readonly CodexSessionCatalog catalog;
    private readonly Dictionary<string, SessionTail> files = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? processStart;
    private long lastDiscovery;
    private readonly AccountStore? persistence;
    private readonly CodexActivityJournal journal;
    private readonly TimeProvider clock;
    private readonly Func<(bool Found, DateTimeOffset? Started)> readProcess;
    private string? savedJournal;
    public CodexActivityMonitor(string? codexHome = null, AccountStore? persistence = null) : this(codexHome, persistence, TimeProvider.System) { }
    public CodexActivityMonitor(string? codexHome, AccountStore? persistence, TimeProvider clock)
        : this(codexHome, persistence, clock, CodexProcessMonitor.Read) { }
    internal CodexActivityMonitor(string? codexHome, AccountStore? persistence, TimeProvider clock,
        Func<(bool Found, DateTimeOffset? Started)> readProcess)
    {
        sessionsRoot = Path.Combine(codexHome ?? Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"), "sessions");
        catalog = new(Path.GetDirectoryName(sessionsRoot)!);
        this.persistence = persistence;
        this.clock = clock;
        this.readProcess = readProcess;
        var homeKey = SessionKey(sessionsRoot);
        journal = persistence?.LoadActivityJournal() is { } saved && saved.HomeKey == homeKey ? saved : new() { HomeKey = homeKey };
        journal.Sessions ??= [];
        journal.Sessions = journal.Sessions.Where(entry => entry.Value is not null).ToDictionary(entry => entry.Key, entry => entry.Value);
    }

    private static string SessionKey(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CodexSessionCatalog.NormalizeRolloutPath(path).ToUpperInvariant())));
    public bool PersistenceHealthy { get; private set; } = true;
    private void InterruptUnfinished(DateTimeOffset? interruptedAt = null)
    {
        foreach (var checkpoint in journal.Sessions.Values.Where(value => value.Kind is CodexActivityKind.Working or CodexActivityKind.NeedsInput))
        {
            checkpoint.Kind = CodexActivityKind.Paused;
            checkpoint.InterruptedAt ??= interruptedAt ?? DateTimeOffset.UtcNow;
            checkpoint.IssueAt = checkpoint.InterruptedAt;
            checkpoint.IssueToken = $"interrupted/{checkpoint.InterruptedAt?.UtcTicks}";
        }
    }
    private void SaveJournal()
    {
        if (persistence is null) return;
        var serialized = JsonSerializer.Serialize(journal);
        if (serialized == savedJournal) return;
        try { persistence.SaveActivityJournal(journal); savedJournal = serialized; PersistenceHealthy = true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { PersistenceHealthy = false; }
    }

    public CodexActivitySnapshot Read(CancellationToken cancellationToken = default) => Read(cancellationToken, includeTokenRate: false);
    public CodexActivitySnapshot Read(CancellationToken cancellationToken, bool includeTokenRate)
    {
        (bool Found, DateTimeOffset? Started) process;
        try { process = readProcess(); }
        catch (OutOfMemoryException)
        {
            // A failed process snapshot is not evidence that Codex exited.
            return new(CodexActivityKind.Unknown, ReadIssue: CodexActivityReadIssue.ProcessMetadataUnavailable);
        }
        if (process.Found && process.Started is null)
            return new(CodexActivityKind.Unknown, ReadIssue: CodexActivityReadIssue.ProcessMetadataUnavailable);
        try { return ReadSince(process.Started, cancellationToken, includeTokenRate); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(CodexActivityKind.Unknown, ReadIssue: CodexActivityReadIssue.SessionsInaccessible);
        }
    }

    public CodexActivitySnapshot ReadSince(DateTimeOffset? started, CancellationToken cancellationToken = default)
        => ReadSince(started, cancellationToken, includeTokenRate: false);
    public CodexActivitySnapshot ReadSince(DateTimeOffset? started, CancellationToken cancellationToken, bool includeTokenRate)
    {
        catalog.Refresh();
        foreach (var entry in journal.Sessions.Where(entry => catalog.IsInternal(entry.Value.ThreadId) || catalog.IsAttached(entry.Value.ThreadId)
            || catalog.CurrentRollout(entry.Value.ThreadId) is { } current && SessionKey(current) != entry.Key).ToArray())
            journal.Sessions.Remove(entry.Key);
        if (started is null)
        {
            InterruptUnfinished(); SaveJournal(); files.Clear(); processStart = null; lastDiscovery = 0;
            var interrupted = journal.Sessions.Values.Where(checkpoint => checkpoint.Kind == CodexActivityKind.Paused && !catalog.IsArchived(checkpoint.ThreadId) && CodexThreadLink.NormalizeId(checkpoint.ThreadId) is not null)
                .Select(checkpoint => new CodexInterruptedTask(CodexThreadLink.NormalizeId(checkpoint.ThreadId)!, checkpoint.InterruptedAt))
                .OrderByDescending(task => task.InterruptedAt).DistinctBy(task => task.ThreadId).ToArray();
            return new(CodexActivityKind.Offline, InterruptedTasks: interrupted.Length > 0 ? interrupted : null, SessionIssues: JournalIssues())
            {
                OutputTokensPerSecond = includeTokenRate ? 0 : null,
                Turns = interrupted.Select(task => new CodexObservedTurn(task.ThreadId, null, default, task.InterruptedAt ?? default, CodexActivityKind.Paused, false)).ToArray()
            };
        }
        if (journal.ProcessStarted is { } previousStart && previousStart != started) InterruptUnfinished(started);
        journal.ProcessStarted = started;
        if (processStart != started) { files.Clear(); processStart = started; lastDiscovery = 0; }
        if (!Directory.Exists(sessionsRoot))
        {
            InterruptUnfinished(); SaveJournal();
            return new(journal.Sessions.Values.Any(value => value.Kind == CodexActivityKind.Error) ? CodexActivityKind.Error : journal.Sessions.Values.Any(value => value.Kind == CodexActivityKind.Paused) ? CodexActivityKind.Paused : CodexActivityKind.Unknown, ReadIssue: CodexActivityReadIssue.SessionsMissing, SessionIssues: JournalIssues());
        }
        if (lastDiscovery == 0 || Stopwatch.GetElapsedTime(lastDiscovery) >= TimeSpan.FromSeconds(2))
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(sessionsRoot, "*.jsonl", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                cancellationToken.ThrowIfCancellationRequested();
                files.TryGetValue(path, out var tail);
                var key = tail?.Key ?? SessionKey(path);
                if (File.GetLastWriteTimeUtc(path) < started.Value.UtcDateTime && !journal.Sessions.ContainsKey(key)) continue;
                found.Add(path);
                if (tail is null)
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    files[path] = new(key, name.Length >= 36 ? CodexThreadLink.NormalizeId(name[^36..]) : null);
                }
            }
            foreach (var old in files.Keys.Where(path => !found.Contains(path)).ToArray())
            {
                if (journal.Sessions.TryGetValue(files[old].Key, out var missing) && !catalog.IsArchived(missing.ThreadId) && missing.Kind is CodexActivityKind.Working or CodexActivityKind.NeedsInput)
                {
                    missing.Kind = CodexActivityKind.Paused; missing.InterruptedAt ??= DateTimeOffset.UtcNow;
                    missing.IssueAt = missing.InterruptedAt; missing.IssueToken = $"interrupted/{missing.InterruptedAt?.UtcTicks}";
                }
                files.Remove(old);
            }
            lastDiscovery = Stopwatch.GetTimestamp();
        }
        var readable = new List<CodexSessionActivity>();
        var observedKeys = new HashSet<string>(StringComparer.Ordinal);
        var unavailable = false;
        double? tokensPerSecond = null;
        foreach (var entry in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var key = entry.Value.Key;
                journal.Sessions.TryGetValue(key, out var checkpoint);
                entry.Value.Read(entry.Key, checkpoint is null ? started.Value : DateTimeOffset.MinValue, includeTokenRate ? started : null, clock, cancellationToken);
                var observed = entry.Value.Activity;
                var threadId = observed.ThreadId ?? checkpoint?.ThreadId;
                catalog.RegisterAttachment(observed.ThreadId, observed.AttachedParentId);
                if (!catalog.IsCurrentRollout(threadId, entry.Key))
                {
                    journal.Sessions.Remove(key);
                    continue;
                }
                if (catalog.IsArchived(threadId)) continue;
                if (entry.Value.TokenRate?.At(clock.GetUtcNow()) is { } rate)
                    tokensPerSecond = (tokensPerSecond ?? 0) + rate;
                // Internal work still contributes to local TPS, but is not an independently actionable chat.
                if (observed.IsInternal || catalog.IsInternal(threadId))
                {
                    journal.Sessions.Remove(key);
                    continue;
                }
                if (checkpoint?.InterruptedAt is { } interruption && observed.Kind is not CodexActivityKind.Completed and not CodexActivityKind.Error)
                {
                    if (observed.LastStartedAt > interruption || observed.InterruptedAt > interruption
                        || observed.Kind == CodexActivityKind.Paused && observed.InterruptedAt is null && checkpoint.IssueToken is not null && observed.IssueToken is not null && observed.IssueToken != checkpoint.IssueToken) checkpoint.InterruptedAt = null;
                    else observed.MarkInterrupted(interruption, checkpoint.IssueToken);
                }
                if (threadId is not null) observed.IsDesktop |= catalog.IsDesktop(threadId);
                readable.Add(observed);
                observedKeys.Add(key);
                if (observed.Kind is CodexActivityKind.Completed or CodexActivityKind.Unknown) journal.Sessions.Remove(key);
                else
                {
                    checkpoint ??= new();
                    checkpoint.Kind = observed.Kind;
                    checkpoint.ThreadId = observed.ThreadId;
                    checkpoint.IssueToken = observed.IssueToken; checkpoint.IssueAt = observed.IssueAt;
                    checkpoint.InterruptedAt = observed.Kind == CodexActivityKind.Paused ? observed.InterruptedAt ?? checkpoint.InterruptedAt ?? DateTimeOffset.UtcNow : null;
                    journal.Sessions[key] = checkpoint;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { unavailable = true; }
        }
        foreach (var entry in journal.Sessions.Where(entry => entry.Value.Kind == CodexActivityKind.Paused && !catalog.IsArchived(entry.Value.ThreadId) && !catalog.IsAttached(entry.Value.ThreadId) && !observedKeys.Contains(entry.Key)))
        {
            var interrupted = new CodexSessionActivity(entry.Value.ThreadId); interrupted.MarkInterrupted(entry.Value.InterruptedAt, entry.Value.IssueToken); readable.Add(interrupted);
        }
        SaveJournal();
        // A failed turn may already be finished when the next quota poll detects exhaustion (up to 30 minutes).
        var result = CodexSessionActivity.Aggregate(readable, started, clock.GetUtcNow().AddMinutes(-35)) with
        { SessionIssues = JournalIssues(), OutputTokensPerSecond = unavailable ? null : tokensPerSecond };
        if (unavailable && result.Kind is CodexActivityKind.Completed or CodexActivityKind.Unknown)
            return result with { Kind = CodexActivityKind.Unknown, ReadIssue = CodexActivityReadIssue.SessionsInaccessible };
        return result.Kind == CodexActivityKind.Unknown ? result with { ReadIssue = CodexActivityReadIssue.NoSessionEvents } : result;
    }

    private CodexSessionIssue[] JournalIssues() => journal.Sessions
        .Where(entry => !catalog.IsArchived(entry.Value.ThreadId) && !catalog.IsAttached(entry.Value.ThreadId) && entry.Value.Kind is CodexActivityKind.Paused or CodexActivityKind.Error)
        .Select(entry => new CodexSessionIssue(entry.Key, entry.Value.ThreadId, entry.Value.Kind,
            entry.Value.IssueAt ?? entry.Value.InterruptedAt,
            entry.Value.IssueToken ?? $"interrupted/{entry.Value.InterruptedAt?.UtcTicks}", Title: catalog.Title(entry.Value.ThreadId)))
        .OrderByDescending(issue => issue.OccurredAt).ToArray();

    private sealed class SessionTail(string key, string? threadId)
    {
        private const int MaximumRecord = 4 * 1024 * 1024;
        private const int MaximumRetainedBuffer = 64 * 1024;
        public string Key { get; } = key;
        private long offset;
        private bool initialized;
        private bool skipLine;
        private DateTime lastWrite;
        private ArrayBufferWriter<byte> pending = new(8192);
        public CodexSessionActivity Activity { get; private set; } = new(threadId);
        public CodexOutputRate? TokenRate { get; private set; }
        public void Read(string path, DateTimeOffset started, DateTimeOffset? tokenSince, TimeProvider clock, CancellationToken cancellationToken)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var modified = File.GetLastWriteTimeUtc(path);
            if (tokenSince is null) TokenRate = null;
            if (initialized && length == offset && modified == lastWrite) return;
            if (!initialized || length < offset || length == offset && modified != lastWrite)
            {
                Activity = new(threadId);
                TokenRate = null;
                var newSession = ReadMetadata(stream, Activity); pending = new(8192);
                offset = Math.Max(0, length - MaximumRecord); skipLine = offset > 0; initialized = true;
                if (tokenSince is not null && offset == 0 && newSession) TokenRate = new(true);
                if (skipLine) { stream.Position = offset - 1; skipLine = stream.ReadByte() != '\n'; }
            }
            stream.Position = offset;
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            var end = Math.Min(length, offset + MaximumRecord * 2L);
            var now = clock.GetUtcNow();
            try
            {
                while (stream.Position < end)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, end - stream.Position));
                    if (read == 0) break;
                    var remaining = buffer.AsSpan(0, read);
                    while (!remaining.IsEmpty)
                    {
                        var newline = remaining.IndexOf((byte)'\n');
                        var chunk = newline >= 0 ? remaining[..newline] : remaining;
                        if (!skipLine && pending.WrittenCount + chunk.Length <= MaximumRecord) pending.Write(chunk);
                        else { skipLine = true; ClearPending(); }
                        if (newline < 0) break;
                        if (!skipLine && pending.WrittenCount > 0)
                        {
                            try
                            {
                                using var json = JsonDocument.Parse(pending.WrittenMemory);
                                if (DateTimeOffset.TryParse(json.RootElement.Str("timestamp"), out var time))
                                {
                                    if (time >= started) Activity.Apply(json.RootElement, stream.Position - remaining.Length + newline);
                                    if (tokenSince is { } processStarted)
                                        (TokenRate ??= new(false)).Observe(json.RootElement, time, now, processStarted);
                                }
                            }
                            catch (JsonException) { }
                        }
                        skipLine = false; ClearPending();
                        remaining = remaining[(newline + 1)..];
                    }
                    offset = stream.Position;
                }
                lastWrite = modified;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        private void ClearPending()
        {
            if (pending.Capacity > MaximumRetainedBuffer) pending = new(8192);
            else pending.Clear();
        }
        private static bool ReadMetadata(Stream stream, CodexSessionActivity activity)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                stream.Position = 0;
                using var metadata = new MemoryStream();
                while (metadata.Length < MaximumRecord)
                {
                    var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, MaximumRecord - metadata.Length));
                    if (read == 0) break;
                    var newline = buffer.AsSpan(0, read).IndexOf((byte)'\n');
                    metadata.Write(buffer, 0, newline >= 0 ? newline : read);
                    if (newline >= 0) break;
                }
                using var document = JsonDocument.Parse(metadata.GetBuffer().AsMemory(0, (int)metadata.Length));
                var record = document.RootElement;
                if (record.Str("type") != "session_meta") return false;
                activity.Apply(record);
                return record.TryGetProperty("payload", out var data) && data.ValueKind == JsonValueKind.Object
                    && data.Str("forked_from_id") is null && data.Bool("attached_thread") != true;
            }
            catch (JsonException) { return false; }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
    }
}
