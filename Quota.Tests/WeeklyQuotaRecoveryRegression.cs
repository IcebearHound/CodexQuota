using System.Text.Json;
using Quota.Core;

internal static class WeeklyQuotaRecoveryRegression
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 3, 46, 0, TimeSpan.Zero);
    private const string Account = "weekly-account";
    private const string Email = "weekly@example.com";

    public static Task DetectsRecovery()
    {
        var tracker = new WeeklyQuotaRecovery();
        var exhausted = Usage(Now.AddMinutes(-3), Now.AddMinutes(-1), 100);
        var full = Usage(Now, Now.AddDays(7), 0);
        Check(tracker.Observe(exhausted, true) is null, "A first live observation only establishes a baseline");
        Check(tracker.Observe(full, true) is { PreviousEnd: var end } && end == Now.AddMinutes(-1).ToUnixTimeSeconds(),
            "A natural reset at the end of the week dispatches once");
        Check(tracker.Observe(Usage(Now.AddSeconds(15), Now.AddDays(7).AddSeconds(15), 0), true) is null,
            "The moving estimate and a duplicate zero reading do not dispatch");
        Check(tracker.Observe(Usage(Now.AddSeconds(30), Now.AddDays(3), 100), true) is null
            && tracker.Observe(Usage(Now.AddSeconds(35), Now.AddDays(7).AddSeconds(35), 0), true) is null,
            "A lagging mirror cannot replay an older period");

        tracker = new();
        tracker.Observe(Usage(Now.AddMinutes(-5), Now.AddDays(2), 35), true);
        Check(tracker.Observe(Usage(Now, Now.AddDays(7), 0, email: "different@example.com"), true) is null,
            "Another seat in the same workspace is not a recovery");
        Check(tracker.Observe(full, true) is not null, "An early reset can restart the week before it is exhausted");

        tracker = new();
        tracker.Observe(Usage(Now.AddMinutes(-2), Now.AddDays(2), 30), true);
        Check(tracker.Observe(Usage(Now, Now.AddDays(2).AddSeconds(20), 0), true) is null, "A balance correction does not advance the weekly window");
        tracker = new();
        tracker.Observe(exhausted, true);
        Check(tracker.Observe(Usage(Now, Now.AddDays(7), 0, duration: 300), true) is null, "A five-hour recovery does not start the next week");
        Check(tracker.Observe(Usage(Now, Now.AddDays(7), 0, plan: "plus"), true) is null, "A changed allowance is not the same week's recovery");

        tracker = new();
        tracker.Observe(exhausted, true);
        Check(tracker.Observe(Usage(Now, Now.AddDays(7), 0, allowed: false), true) is null, "Wait while another limit blocks normal requests");
        Check(tracker.Observe(Usage(Now.AddMinutes(5), Now.AddDays(7).AddMinutes(5), 0), true, canDispatch: false) is null,
            "Wait while another operation owns the local session");
        Check(tracker.Observe(Usage(Now.AddMinutes(6), Now.AddDays(7).AddMinutes(6), 0), true) is not null,
            "The first usable fresh read dispatches the waiting recovery");

        tracker = new();
        tracker.Observe(exhausted, false);
        tracker.Observe(full, false);
        Check(tracker.Observe(Usage(Now.AddSeconds(5), Now.AddDays(7).AddSeconds(5), 0), true) is null,
            "Enabling does not send for a reset previously observed with the switch off");
        tracker = new();
        tracker.Observe(exhausted, true);
        tracker.Observe(full, true, canDispatch: false);
        tracker.DiscardPending();
        Check(tracker.Observe(Usage(Now.AddSeconds(5), Now.AddDays(7).AddSeconds(5), 0), true) is null,
            "Turning off discards work waiting to be sent");
        return Task.CompletedTask;
    }

    public static async Task TemporaryPrompt()
    {
        var now = DateTimeOffset.UtcNow;
        var recovery = new WeeklyQuotaRecovery.Recovery(Account, Email.ToUpperInvariant(), now.AddMinutes(-1),
            now.AddHours(-1).ToUnixTimeSeconds());
        var cwd = Path.Combine(Path.GetTempPath(), "quota-cycle");
        foreach (var (mode, expected) in new[]
        {
            ("weekly-complete", QuotaPrimerOutcome.Completed),
            ("weekly-consumed", QuotaPrimerOutcome.Skipped),
            ("weekly-approval", QuotaPrimerOutcome.Failed)
        })
        {
            await using var client = new CodexClient(Environment.ProcessPath!, null, ["--fake", mode]);
            var actual = await CodexQuotaPrimer.RunAsync(client, recovery, cwd, () => true, default);
            Check(actual == expected, $"Temporary prompt result {mode}: {actual}");
        }
        await using var mismatch = new CodexClient(Environment.ProcessPath!, null, ["--fake", "weekly-complete"]);
        Check(await CodexQuotaPrimer.RunAsync(mismatch, recovery with { Email = "someone-else@example.com" }, cwd, () => true, default)
            == QuotaPrimerOutcome.Skipped, "Do not send after login or workspace changes");
        await using var disabled = new CodexClient(Environment.ProcessPath!, null, ["--fake", "weekly-complete"]);
        var checks = 0;
        Check(await CodexQuotaPrimer.RunAsync(disabled, recovery, cwd, () => ++checks < 4, default)
            == QuotaPrimerOutcome.Skipped, "Recheck the switch immediately before sending");
    }

    internal static async Task Fake(string mode)
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        var idle = mode == "weekly-idle-fixture";
        var integration = idle || mode == "weekly-fixture";
        var account = idle ? "idle-account" : Account;
        var email = idle ? "idle@example.com" : Email;
        var shortWindow = integration ? Path.Combine(home!, ".quota-test-short-window") : null;
        var requests = 0;
        var threadStarted = false;
        var usageRead = false;
        async Task Send(object response) => await Console.Out.WriteLineAsync(JsonSerializer.Serialize(response));
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var doc = JsonDocument.Parse(line);
            var rpc = doc.RootElement;
            if (!rpc.TryGetProperty("id", out var idValue)) continue;
            var id = idValue.GetInt64();
            var p = rpc.GetProperty("params");
            switch (rpc.Str("method"))
            {
                case "initialize": await Send(new { id, result = new { } }); break;
                case "account/read":
                    await Send(new { id, result = new { account = new { type = "chatgpt", email },
                        workspaceRouting = new { chatgptAccountId = account } } });
                    break;
                case "account/rateLimits/read":
                    usageRead = true;
                    var used = integration ? int.Parse(File.ReadAllText(Path.Combine(home!, ".quota-test-used-percent"))) : mode == "weekly-consumed" ? 1 : 0;
                    var resetsAt = idle ? DateTimeOffset.UtcNow.AddDays(7).AddSeconds(-1).ToUnixTimeSeconds()
                        : integration ? long.Parse(File.ReadAllText(Path.Combine(home!, ".quota-test-resets-at"))) : DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();
                    var shortQuota = File.Exists(shortWindow) ? File.ReadAllLines(shortWindow!) : null;
                    var secondary = shortQuota is not null
                        ? new { usedPercent = int.Parse(shortQuota[0]), windowDurationMins = 300, resetsAt = long.Parse(shortQuota[1]) } : null;
                    await Send(new { id, result = new { accountId = account, ordinaryUsageAllowed = secondary?.usedPercent != 100,
                        rateLimits = new { primary = new { usedPercent = used, windowDurationMins = 10080, resetsAt }, secondary } } });
                    break;
                case "config/read":
                    Check(usageRead && p.Bool("includeLayers") == false, "Read only the effective config after checking the account");
                    await Send(new { id, result = new { config = new { mcp_servers = new { external_fixture = new { enabled = true } } } } });
                    break;
                case "thread/start":
                    Check(usageRead && mode != "weekly-consumed" && !threadStarted && p.Bool("ephemeral") == true
                        && p.Str("sandbox") == "read-only" && p.Str("approvalPolicy") == "never" && p.Str("modelProvider") == "openai"
                        && Path.GetFileName(p.Str("cwd")) == "quota-cycle"
                        && (!integration || Environment.GetEnvironmentVariable("CODEX_API_KEY") is null)
                        && p.GetProperty("config").GetProperty("mcp_servers").GetProperty("external_fixture").Bool("enabled") == false,
                        "Verify quota and disable configured MCP servers before opening the isolated ephemeral chat");
                    threadStarted = true;
                    await Send(new { id, result = new { thread = new { id = "temporary-chat" } } });
                    break;
                case "turn/start":
                    var input = p.GetProperty("input");
                    Check(threadStarted && ++requests == 1 && p.Str("threadId") == "temporary-chat" && input.GetArrayLength() == 1
                        && input[0].Str("type") == "text" && input[0].Str("text") == "回我\"1\"", "Send exactly one fixed prompt to the temporary chat");
                    if (integration) File.AppendAllLines(Path.Combine(home!, ".quota-test-weekly-prompts"), [input[0].Str("text")!]);
                    if (idle) File.WriteAllText(Path.Combine(home!, ".quota-test-used-percent"), "1");
                    if (File.Exists(shortWindow))
                        File.WriteAllLines(shortWindow!, ["1", DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeSeconds().ToString()]);
                    if (mode == "weekly-approval")
                    {
                        await Send(new { id, method = "item/commandExecution/requestApproval", @params = new { threadId = "temporary-chat" } });
                        break;
                    }
                    await Send(new { id, result = new { turn = new { id = "once" } } });
                    await Send(new { method = "turn/completed", @params = new { threadId = "temporary-chat", turn = new { id = "once", status = "completed" } } });
                    break;
                default: throw new InvalidOperationException("Unexpected probe RPC");
            }
        }
    }

    private static UsageSnapshot Usage(DateTimeOffset at, DateTimeOffset until, double used,
        string email = Email, int duration = 10080, string plan = "prolite", bool allowed = true) => new()
    {
        AccountId = Account, Email = email, FetchedAt = at, OrdinaryUsageAllowed = allowed,
        Buckets = [new() { LimitId = "codex", Plan = plan,
            Windows = [new() { Kind = "primary", DurationMinutes = duration, UsedPercent = used, ResetsAt = until.ToUnixTimeSeconds() }] }]
    };

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
