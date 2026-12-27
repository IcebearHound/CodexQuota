using System.Text.Json;

namespace Quota.Core;

public sealed record FrenzyDelivery(IReadOnlyList<string> Wake, IReadOnlyList<string> Failed)
{
    public IReadOnlyList<string> Deferred { get; init; } = [];
}

/// <summary>Queues work for the desktop. This client must never load or own the thread.</summary>
public static class CodexContinuation
{
    public static async Task<FrenzyDelivery> QueueAsync(string cli, string accountId, IReadOnlyList<FrenzyChat> chats,
        DateTimeOffset closedAt, Func<UsageSnapshot, bool> canStart, CancellationToken token)
        => await QueueAsync(cli, accountId, chats, closedAt, canStart, token, null);

    public static async Task<FrenzyDelivery> QueueAsync(string cli, string accountId, IReadOnlyList<FrenzyChat> chats,
        DateTimeOffset closedAt, Func<UsageSnapshot, bool> canStart, CancellationToken token, CodexProxy? proxy)
    {
        var home = AccountSwitcher.CurrentHome;
        var catalog = new CodexSessionCatalog(home);
        catalog.Refresh();
        await using var client = new CodexClient(cli, null, chatGptOnly: true, proxy: proxy);
        return await QueueAsync(client, accountId, chats, closedAt, canStart, catalog.ResolveThreadId,
            chat => FrenzyHandoff.GoalStatus(home, chat, chat.InterruptedAt ?? closedAt), token);
    }

    internal static async Task<FrenzyDelivery> QueueAsync(CodexClient client, string accountId, IReadOnlyList<FrenzyChat> chats,
        DateTimeOffset closedAt, Func<UsageSnapshot, bool> canStart, Func<string, string?> resolve, Func<FrenzyChat, string?> goalStatus, CancellationToken token)
    {
        var wake = new List<string>();
        var failed = new List<string>();
        var deferred = new List<string>();
        var usage = await client.ReadUsageAsync(token, experimentalApi: true);
        foreach (var chat in chats.DistinctBy(chat => chat.ThreadId))
        {
            token.ThrowIfCancellationRequested();
            var id = chat.ThreadId;
            if (usage.AccountId != accountId) { failed.Add(id); continue; }
            if (!canStart(usage)) { deferred.Add(id); continue; }
            if (CodexThreadLink.NormalizeId(id) != id || resolve(id) != id) continue;
            try
            {
                var turns = (await client.RequestAsync("thread/turns/list", new { threadId = id, limit = 1 }, token)).GetProperty("data");
                if (turns.GetArrayLength() > 0)
                {
                    var last = turns[0];
                    if ((chat.TurnId is not null && last.Str("id") != chat.TurnId)
                        || last.Long("startedAt") > (chat.InterruptedAt ?? closedAt).ToUnixTimeSeconds()) continue;
                    if (chat.GoalId is null && (last.Str("status") == "completed" && !chat.QuotaBlocked
                        || last.Str("status") == "failed" && !chat.QuotaBlocked && !(last.TryGetProperty("error", out var e) && CodexSessionActivity.IsUsageLimitError(e)))) continue;
                }
                // The desktop resumes active goals itself. Check for an uncaptured
                // goal before adding a prompt to an otherwise empty ordinary chat.
                var needsPrompt = false;
                if (chat.GoalId is null)
                {
                    var queue = await client.RequestAsync("thread/queue/list", new { threadId = id, limit = 1 }, token);
                    needsPrompt = queue.GetProperty("data").GetArrayLength() == 0;
                    if (needsPrompt)
                    {
                        var current = await client.RequestAsync("thread/goal/get", new { threadId = id }, token);
                        if (current.GetProperty("goal").ValueKind != JsonValueKind.Null) continue;
                    }
                }
                if (!canStart(usage)) { deferred.Add(id); continue; }
                if (chat.GoalId is not null)
                {
                    var status = goalStatus(chat);
                    if (status is null) continue;
                    if (status is "paused" or "usage_limited")
                    {
                        var restored = await client.RequestAsync("thread/goal/set", new { threadId = id, status = "active", origin = "automatic" }, token);
                        if (restored.GetProperty("goal").Str("status") != "active") { failed.Add(id); continue; }
                    }
                }
                else if (needsPrompt)
                {
                    var messageId = Guid.NewGuid().ToString();
                    var queued = await client.RequestAsync("thread/queue/add", new { threadId = id, clientUserMessageId = messageId,
                        input = new[] { new { type = "text", text = "继续", text_elements = Array.Empty<object>() } } }, token);
                    if (queued.GetProperty("queuedSubmission").Str("clientUserMessageId") != messageId) { failed.Add(id); continue; }
                }
                wake.Add(id);
            }
            catch (Exception error) when (error is CodexException or IOException or JsonException or InvalidOperationException or KeyNotFoundException)
            { failed.Add(id); }
        }
        return new(wake, failed) { Deferred = deferred };
    }
}
