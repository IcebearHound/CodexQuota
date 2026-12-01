using System.Text.Json;

namespace Quota.Core;

public enum CodexContinuationOutcome { Completed, Interrupted, QuotaBlocked, NeedsInput, Unavailable }

/// <summary>Starts one turn in a verified local chat, using Codex's own workspace and permission settings.</summary>
public static class CodexContinuation
{
    public static async Task<CodexContinuationOutcome> RunAsync(string cli, string accountId, string threadId,
        string prompt, Func<UsageSnapshot, bool> canStart, CancellationToken token)
    {
        if (CodexThreadLink.CreateCurrent(threadId) is not { } link || link.AbsolutePath != "/" + threadId)
            return CodexContinuationOutcome.Unavailable;
        await using var client = new CodexClient(cli, null);
        return await RunAsync(client, accountId, threadId, prompt, canStart, token);
    }

    internal static async Task<CodexContinuationOutcome> RunAsync(CodexClient client, string accountId, string threadId,
        string prompt, Func<UsageSnapshot, bool> canStart, CancellationToken token)
    {
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(token);
        string? runningTurn = null;
        var finished = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRequest() { waiting.TrySetResult(); try { scope.Cancel(); } catch (ObjectDisposedException) { } }
        void OnNotification(string method, JsonElement data)
        {
            if (method == "turn/completed" && data.Str("threadId") == threadId && data.TryGetProperty("turn", out var turn))
                finished.TrySetResult(turn);
        }
        client.ServerRequest += OnRequest;
        client.Notification += OnNotification;
        try
        {
            var usage = await client.ReadUsageAsync(scope.Token);
            if (usage.AccountId != accountId || !canStart(usage)) return CodexContinuationOutcome.Unavailable;
            var resumed = await client.RequestAsync("thread/resume", new { threadId, excludeTurns = true }, scope.Token);
            if (resumed.ValueKind != JsonValueKind.Object || !resumed.TryGetProperty("thread", out var thread) || thread.Str("id") != threadId
                || thread.TryGetProperty("status", out var status) && status.Str("type") == "active"
                || thread.Str("cwd") is not { } cwd || !Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd)
                || !canStart(usage)) return CodexContinuationOutcome.Unavailable;
            var started = await client.RequestAsync("turn/start", new { threadId, cwd,
                input = new[] { new { type = "text", text = prompt, text_elements = Array.Empty<object>() } } }, scope.Token);
            if (started.ValueKind != JsonValueKind.Object || !started.TryGetProperty("turn", out var turn)
                || turn.Str("id") is not { } turnId) return CodexContinuationOutcome.Unavailable;
            runningTurn = turnId;
            var result = await Task.WhenAny(finished.Task, waiting.Task, client.Completion).WaitAsync(scope.Token);
            if (waiting.Task.IsCompleted) return CodexContinuationOutcome.NeedsInput;
            if (result != finished.Task || (await finished.Task).Str("id") != turnId) return CodexContinuationOutcome.Interrupted;
            var completed = await finished.Task;
            return completed.Str("status") switch
            {
                "completed" => CodexContinuationOutcome.Completed,
                "failed" when completed.TryGetProperty("error", out var error) && CodexSessionActivity.IsUsageLimitError(error)
                    => CodexContinuationOutcome.QuotaBlocked,
                _ => CodexContinuationOutcome.Interrupted
            };
        }
        catch (OperationCanceledException) when (waiting.Task.IsCompleted && !token.IsCancellationRequested)
        {
            // Stop our owned client without granting a request the user didn't approve.
            return CodexContinuationOutcome.NeedsInput;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && runningTurn is not null)
        {
            try
            {
                await client.RequestAsync("turn/interrupt", new { threadId, turnId = runningTurn }, CancellationToken.None, TimeSpan.FromSeconds(2));
            }
            catch (CodexException) { } // The owned client is still closed if the interrupt could not be sent.
            return CodexContinuationOutcome.Interrupted;
        }
        finally
        {
            client.ServerRequest -= OnRequest;
            client.Notification -= OnNotification;
        }
    }
}
