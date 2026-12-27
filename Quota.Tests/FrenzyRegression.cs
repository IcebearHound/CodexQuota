using System.Text.Json;
using Quota.Core;

internal static class FrenzyRegression
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static JsonElement Read(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static Task Announcements()
    {
        var forecast = Read("""
          {"mode":"announced","official_signal":{"tweet_id":"42","at":"2026-12-01T06:13:50Z",
            "url":"https://x.com/thsottiaux/status/42","signal_type":"dated_commitment",
            "window":{"target_at":"2026-12-02T00:00:00Z","end_at":"2026-12-02T01:00:00Z"}}}
          """);
        var feed = Read("""
          {"events":[{"id":"42","scope":"global","type":"reset","reset_verification_status":"pending"},
             {"id":"41","group":"credits","banked_state":"announced","announced_at":"2026-11-29T01:00:00Z",
              "url":"https://x.com/thsottiaux/status/41"}]}
          """);
        var announcement = PromotionalResetFeed.Parse(forecast, feed, Now);
        Check(announcement is { IsAnnouncement: true, Kind: PromotionalResetKind.Global, Id: "42" }
            && announcement.ExpectedAt == new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero), "Use the announced target, not its upper bound");
        Check(PromotionalResetFeed.Parse(forecast, feed, Now.AddDays(8)) is null, "An expired announcement and banked grant are not actionable");
        var noSignal = Read("""{"official_signal":null,"probabilities":{"rounded_24h":99}}""");
        Check(PromotionalResetFeed.Parse(noSignal, feed, Now)
            is { IsAnnouncement: false, Kind: PromotionalResetKind.Banked, Id: "41" }, "Feed history can notify without putting a card on the panel");
        Check(PromotionalResetFeed.Parse(noSignal, Read(feed.GetRawText().Replace("\"banked_state\":\"announced\"", "\"banked_state\":\"unknown\"")), Now)
            is null, "A historical credits post with unknown grant status is not a reset or a grant notification");
        Check(PromotionalResetFeed.Parse(Read(forecast.GetRawText().Replace("dated_commitment", "tease")), feed, Now)
            is { IsAnnouncement: false }, "A teaser does not promote an old banked event to a current announcement");
        var bankedFeed = Read("""{"events":[{"id":"42","group":"credits","banked_state":"announced"}]}""");
        Check(PromotionalResetFeed.Parse(forecast, bankedFeed, Now) is { Kind: PromotionalResetKind.Banked, IsAnnouncement: true },
            "A current banked commitment still appears on the panel");
        Check(PromotionalResetFeed.Parse(forecast, Read(bankedFeed.GetRawText().Replace("announced", "available")), Now)
            is { BankedAvailable: true, IsAnnouncement: false }, "An already available grant is not an upcoming reset");
        return Task.CompletedTask;
    }

    public static Task OverlappingAnnouncements()
    {
        var now = new DateTimeOffset(2026, 12, 2, 5, 40, 0, TimeSpan.Zero);
        var forecast = Read("""
          {"last_reset_at":"2026-12-02T04:46:02Z","official_signal":{"tweet_id":"42","at":"2026-12-02T04:44:12Z",
            "url":"https://x.com/thsottiaux/status/42","signal_type":"dated_commitment",
            "window":{"end_at":"2026-12-03T07:59:59.999Z","target_at":"2026-12-03T07:59:59.999Z"}}}
          """);
        const string upcoming = """
          {"id":"42","scope":"global","type":"reset","observation_result":"unknown","reset_verification_status":"pending"}
          """;
        const string previous = """
          {"id":"41","scope":"global","type":"reset","observation_result":"reset_observed","observed_at":"2026-12-02T04:46:02Z"}
          """;
        PromotionalReset? Parse(params string[] rows) => PromotionalResetFeed.Parse(forecast,
            Read("{\"events\":[" + string.Join(",", rows) + "]}"), now);

        Check(Parse(previous, upcoming) is { IsAnnouncement: true, Kind: PromotionalResetKind.Global, Id: "42" } announcement
            && announcement.ExpectedAt == new DateTimeOffset(2026, 12, 3, 7, 59, 59, 999, TimeSpan.Zero),
            "A previous reset recorded after a new announcement must not hide the new countdown");
        Check(Parse(previous, upcoming.Replace("unknown", "reset_observed")) is null,
            "An explicit observation for this announcement closes it even if a different reset shares the last-reset timestamp");
        Check(Parse(previous, upcoming.Replace("pending", "verified")) is null,
            "A verified announcement is not upcoming");
        Check(Parse(upcoming) is null && Parse(previous.Replace("reset_observed", "unknown"), upcoming) is null
            && Parse(previous.Replace("\"observed_at\"", "\"announced_at\""), upcoming) is null,
            "A later reset time without an observation tying it to a different event still suppresses the announcement");
        return Task.CompletedTask;
    }

    public static Task StaggeredRollout()
    {
        var evt = new PromotionalReset("42", PromotionalResetKind.Global, Now.AddMinutes(-5), Now.AddHours(10), null);
        var watch = new FrenzyWatch(evt, Now, ["a", "b"]);
        UsageSnapshot Usage(string id, DateTimeOffset at, DateTimeOffset resets, double used, int cards = 1)
            => new()
            {
                AccountId = id, FetchedAt = at, ResetCreditAvailableCount = cards,
                Buckets = [new() { LimitId = "codex", Windows = [new() { Kind = "secondary", DurationMinutes = 10080, UsedPercent = used, ResetsAt = resets.ToUnixTimeSeconds() }] }]
            };

        Check(!watch.Observe(Usage("a", Now, Now.AddDays(4), 100)), "First reading is a baseline");
        Check(!watch.Observe(Usage("b", Now, Now.AddMinutes(1), 100)), "First reading is a baseline");
        var recoveredB = Usage("b", Now.AddMinutes(1), Now.AddDays(7).AddMinutes(1), 0);
        Check(!watch.Observe(recoveredB) && !watch.HasLanded("b"), "Scheduled renewal is not an activity reset");
        Check(QuotaFailover.Capacity(recoveredB, Now.AddMinutes(1), TimeSpan.FromMinutes(3)) == 100, "Naturally recovered account is eligible again");
        Check(!watch.Observe(Usage("a", Now.AddSeconds(30), Now.AddDays(7), 0, cards: 0)), "Redeeming a banked credit isn't global");
        Check(!watch.Observe(Usage("a", Now.AddMinutes(2), Now.AddDays(7), 100, cards: 0)), "New baseline after subsequent consumption");
        Check(watch.Observe(Usage("a", Now.AddMinutes(3), Now.AddDays(7).AddMinutes(3), 0, cards: 0))
            && watch.HasLanded("a") && !watch.AllAccountsLanded, "One early recovery must not end the watch");
        Check(!watch.Observe(Usage("b", Now.AddMinutes(4), Now.AddDays(7).AddMinutes(1), 100)), "B is still usable before its own reset");
        var late = Now.AddHours(10).AddMinutes(2);
        Check(!watch.Observe(Usage("b", late, Now.AddDays(7).AddMinutes(1), 100)), "B remains blocked at the estimated delivery time");
        Check(watch.Observe(Usage("b", late.AddMinutes(1), late.AddDays(7).AddMinutes(1), 0))
            && watch.AllAccountsLanded, "A later delivery ends the selected cohort");
        Check(!watch.Observe(Usage("b", late.AddMinutes(1), late.AddDays(7).AddMinutes(1), 0)), "A duplicate reading cannot deliver twice");
        var correction = new FrenzyWatch(evt, Now, ["a"]);
        correction.Observe(Usage("a", Now, Now.AddDays(4), 75));
        Check(!correction.Observe(Usage("a", Now.AddMinutes(1), Now.AddDays(9), 0)) && !correction.AllAccountsLanded,
            "A corrected deadline whose new period has not begun cannot trigger a pause");
        return Task.CompletedTask;
    }

    internal const string AlreadyQueued = "97816c7e-a4f3-460e-978d-3e48fe600017";
    internal const string Finished = "97816c7e-a4f3-460e-978d-3e48fe600018";
    internal const string Rejected = "97816c7e-a4f3-460e-978d-3e48fe600019";
    internal const string NewGoal = "97816c7e-a4f3-460e-978d-3e48fe600020";

    public static async Task Continuation(string root)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "frenzy-handoff")).FullName;
        var goal = Guid.NewGuid().ToString();
        var paused = Guid.NewGuid().ToString();
        var limited = Guid.NewGuid().ToString();
        var turn = new CodexObservedTurn(AlreadyQueued, "old", Now, Now, CodexActivityKind.Working, false) { IsDesktop = true };
        var waiting = turn with { ThreadId = Guid.NewGuid().ToString(), Kind = CodexActivityKind.NeedsInput };
        var cli = turn with { ThreadId = Guid.NewGuid().ToString(), IsDesktop = false };
        var archived = Guid.NewGuid().ToString();
        var snapshot = new CodexActivitySnapshot(CodexActivityKind.Working) { Turns = [turn, waiting, cli,
            turn with { ThreadId = Finished }, turn with { ThreadId = Rejected }, turn with { ThreadId = paused, Kind = CodexActivityKind.Paused }] };
        using var sessions = new SessionDatabaseFixture(Path.Combine(home, "state_5.sqlite"));
        sessions.Execute("ALTER TABLE threads ADD COLUMN originator TEXT");
        using var goals = new SessionDatabaseFixture(Path.Combine(home, "goals_1.sqlite"));
        goals.Execute("CREATE TABLE thread_goals(thread_id TEXT PRIMARY KEY, goal_id TEXT, status TEXT, updated_at_ms INTEGER)");
        var ms = Now.ToUnixTimeMilliseconds();
        foreach (var (id, status) in new[] { (goal, "active"), (limited, "usage_limited"), (paused, "paused"), (waiting.ThreadId, "active"), (archived, "active") })
        {
            sessions.Execute($"INSERT INTO threads VALUES ('{id}','fixture',{(id == archived ? 1 : 0)},'Codex Desktop')");
            goals.Execute($"INSERT INTO thread_goals VALUES ('{id}','saved-{id}','{status}',{ms})");
        }
        var captured = FrenzyHandoff.Capture(FrenzyHandoff.WithGoals(home, snapshot, Now), Now);
        Check(captured.Select(chat => chat.ThreadId).ToHashSet().SetEquals([goal, limited, AlreadyQueued, Finished, Rejected]),
            "Capture running desktop chats and goal-only work; exclude manual pauses, archived chats, CLI and pending input");
        goals.Execute($"UPDATE thread_goals SET status='paused',updated_at_ms={ms + 500} WHERE thread_id='{goal}'");
        var cutoff = Now.AddSeconds(1);
        var calls = Path.Combine(home, "calls");
        async Task<FrenzyDelivery> Queue(string account, IReadOnlyList<FrenzyChat> batch)
        {
            await using var client = new CodexClient(Environment.ProcessPath!, home, ["--fake", "frenzy-queue"]);
            return await CodexContinuation.QueueAsync(client, account, batch, cutoff, _ => true, id => id,
                chat => FrenzyHandoff.GoalStatus(home, chat, cutoff), CancellationToken.None);
        }
        var ordinary = new FrenzyChat(Guid.NewGuid().ToString(), "old", null);
        var sent = await Queue("frenzy-account", [.. captured, ordinary, ordinary, new(NewGoal, "old", null)]);
        var trace = File.ReadAllLines(calls);
        Check(sent.Wake.ToHashSet().SetEquals([goal, limited, AlreadyQueued, ordinary.ThreadId]) && sent.Failed.SequenceEqual([Rejected]),
            "A failed sibling or a turn completed during shutdown must not prevent other chats from waking");
        Check(trace.Count(s => s == "thread/goal/set/" + goal) == 1 && trace.Contains("thread/goal/set/" + limited)
            && trace.Where(s => s.StartsWith("thread/queue/add/")).SequenceEqual(["thread/queue/add/" + Rejected, "thread/queue/add/" + ordinary.ThreadId])
            && !trace.Any(s => s.StartsWith("turn/") || s.StartsWith("thread/resume/")), "No background owner or duplicate input");
        goals.Execute($"UPDATE thread_goals SET status='active' WHERE thread_id='{goal}'");
        File.WriteAllText(calls, "");
        var active = await Queue("frenzy-account", [captured.Single(chat => chat.ThreadId == goal)]);
        Check(active.Wake.SequenceEqual([goal]) && !File.ReadLines(calls).Any(s => s.StartsWith("thread/goal/set/") || s.StartsWith("thread/queue/add/")),
            "An already active goal wakes without mutation or user input");
        File.WriteAllText(calls, "");
        Check((await Queue("unexpected-login", captured)).Wake.Count == 0 && !File.ReadAllText(calls).Contains("thread/"),
            "The wrong login may not queue work or reactivate a goal");
        var capturedGoal = captured.Single(chat => chat.ThreadId == goal);
        foreach (var status in new[] { "complete", "budget_limited", "blocked", "paused" })
        {
            goals.Execute($"UPDATE thread_goals SET status='{status}',updated_at_ms={ms + 2000} WHERE thread_id='{goal}'");
            Check(FrenzyHandoff.GoalStatus(home, capturedGoal, cutoff) is null, "Never override " + status + " after the handoff");
        }
        goals.Execute($"UPDATE thread_goals SET goal_id='replacement',status='active' WHERE thread_id='{goal}'");
        Check(FrenzyHandoff.GoalStatus(home, capturedGoal, cutoff) is null, "Do not revive a replaced goal");
    }
}
