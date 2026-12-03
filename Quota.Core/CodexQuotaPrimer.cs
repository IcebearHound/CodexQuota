using System.Text.Json;

namespace Quota.Core;

public enum QuotaPrimerOutcome { Skipped, Completed, Failed }

/// <summary>Starts one tiny turn in an owned, temporary Codex chat, never in a user's chat.</summary>
internal static class CodexQuotaPrimer
{
    internal const string Prompt = "回复“你好”";

    internal static Task<QuotaPrimerOutcome> RunAsync(CodexClient client, WeeklyQuotaRecovery.Recovery recovery,
        string directory, Func<bool> canStart, CancellationToken token)
        => RunAsync(client, usage => WeeklyQuotaRecovery.StillUnused(recovery, usage), directory, canStart, token);

    internal static async Task<QuotaPrimerOutcome> RunAsync(CodexClient client, Func<UsageSnapshot, bool> canSend,
        string directory, Func<bool> canStart, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        string? threadId = null;
        var completed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Stop() { try { deadline.Cancel(); } catch (ObjectDisposedException) { } }
        void OnNotification(string method, JsonElement data)
        {
            if (method == "account/updated") Stop();
            if (method == "turn/completed" && threadId is not null && data.Str("threadId") == threadId
                && data.TryGetProperty("turn", out var turn)) completed.TrySetResult(turn);
        }
        client.ServerRequest += Stop;
        client.Notification += OnNotification;
        try
        {
            if (!canStart()) return QuotaPrimerOutcome.Skipped;
            var usage = await client.ReadUsageAsync(deadline.Token);
            if (!canSend(usage) || !canStart()) return QuotaPrimerOutcome.Skipped;
            // App-server merges config tables, so an empty override does not remove configured servers.
            // Read only the server names for this directory and disable them in this chat's config.
            var settings = await client.RequestAsync("config/read", new { cwd = directory, includeLayers = false }, deadline.Token);
            if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty("config", out var config)
                || config.ValueKind != JsonValueKind.Object) return QuotaPrimerOutcome.Failed;
            var disabledServers = new Dictionary<string, object>();
            if (config.TryGetProperty("mcp_servers", out var servers) && servers.ValueKind != JsonValueKind.Null)
            {
                if (servers.ValueKind != JsonValueKind.Object) return QuotaPrimerOutcome.Failed;
                foreach (var server in servers.EnumerateObject()) disabledServers[server.Name] = new { enabled = false };
            }
            if (!canStart() || !canSend(usage)) return QuotaPrimerOutcome.Skipped;
            var chat = await client.RequestAsync("thread/start", new
            {
                cwd = directory, ephemeral = true, sandbox = "read-only", approvalPolicy = "never", modelProvider = "openai",
                config = new { mcp_servers = disabledServers },
                developerInstructions = "Answer the user's greeting prompt with just the requested text. Do not use tools."
            }, deadline.Token);
            if (chat.ValueKind != JsonValueKind.Object || !chat.TryGetProperty("thread", out var thread)
                || thread.Str("id") is not { Length: > 0 } id)
                return QuotaPrimerOutcome.Failed;
            threadId = id;
            if (!canStart() || !canSend(usage)) return QuotaPrimerOutcome.Skipped;
            var started = await client.RequestAsync("turn/start", new
            {
                threadId,
                input = new[] { new { type = "text", text = Prompt, text_elements = Array.Empty<object>() } }
            }, deadline.Token);
            if (started.ValueKind != JsonValueKind.Object || !started.TryGetProperty("turn", out var running)
                || running.Str("id") is not { Length: > 0 } turnId)
                return QuotaPrimerOutcome.Failed;
            var first = await Task.WhenAny(completed.Task, client.Completion).WaitAsync(deadline.Token);
            if (first != completed.Task && !completed.Task.IsCompletedSuccessfully) return QuotaPrimerOutcome.Failed;
            var result = await completed.Task;
            return result.Str("id") == turnId && result.Str("status") == "completed"
                ? QuotaPrimerOutcome.Completed : QuotaPrimerOutcome.Failed;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return QuotaPrimerOutcome.Failed; }
        finally
        {
            client.ServerRequest -= Stop;
            client.Notification -= OnNotification;
        }
    }
}
