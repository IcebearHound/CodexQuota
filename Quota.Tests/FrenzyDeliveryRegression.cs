using System.Text.Json;
using Quota.Core;

internal static class FrenzyDeliveryRegression
{
    private static readonly DateTimeOffset ResetAt = new(2026, 12, 2, 4, 46, 2, TimeSpan.Zero);
    private const int Week = 7 * 24 * 60;

    public static Task PreviewCommitment()
    {
        var now = new DateTimeOffset(2026, 12, 29, 2, 5, 0, TimeSpan.Zero);
        var deadline = new DateTimeOffset(2026, 12, 30, 7, 59, 59, 999, TimeSpan.Zero);
        static JsonElement Forecast(string type, DateTimeOffset? target) => JsonSerializer.SerializeToElement(new
        {
            official_signal = new
            {
                tweet_id = "42", at = "2026-12-29T00:58:05Z", url = "https://x.com/thsottiaux/status/42",
                signal_type = type, window = new { target_at = target }
            }
        });
        var forecast = Forecast("dated_commitment", deadline);
        var preview = Read("""
            {"events":[{"id":"42","scope":"global","type":"reset","preview":true,"announcement_state":"hinted",
             "observation_result":"unknown","reset_verification_status":"pending"}]}
            """);
        var state = PromotionalResetFeed.ParseState(forecast, preview, now);
        Check(state is { Notice: { Id: "42", Kind: PromotionalResetKind.Global, IsAnnouncement: true, ExpectedAt: var target },
            LatestGlobalReset: null } && target == deadline, "A dated commitment supplies a countdown even while the feed shows a preview");
        Check(PromotionalResetFeed.ParseState(forecast, preview, deadline).LatestGlobalReset is null,
            "Reaching the announced deadline is not an observation");
        Check(PromotionalResetFeed.Parse(Forecast("promise", null), preview, now) is { IsAnnouncement: true, ExpectedAt: null },
            "An untimed promise on a preview is visible without an invented deadline");
        Check(PromotionalResetFeed.Parse(Forecast("tease", deadline), preview, now) is null,
            "A hint alone cannot promote a preview, even with a target time");
        var banked = Read("""{"events":[{"id":"42","group":"credits","preview":true,"banked_state":"announced"}]}""");
        Check(PromotionalResetFeed.Parse(forecast, banked, now) is null, "A banked preview remains excluded");
        var delivered = Read("""
            {"events":[{"id":"42","scope":"global","type":"reset","preview":false,
             "observation_result":"reset_observed","observed_at":"2026-12-30T07:59:59.999Z"}]}
            """);
        Check(PromotionalResetFeed.ParseState(forecast, delivered, deadline)
            is { Notice: null, LatestGlobalReset: { Id: "42", At: var at } } && at == deadline,
            "A positive observation replaces the preview even while the forecast still carries the commitment");
        return Task.CompletedTask;
    }

    public static Task ForecastAndObservation()
    {
        var upcoming = Read("""
            {"official_signal":{"tweet_id":"first","at":"2026-12-01T06:13:50Z","url":"https://x.com/thsottiaux/status/42",
             "signal_type":"promise","window":null}}
            """);
        const string pending = """
            {"id":"first","type":"reset","scope":"global","reset_verification_status":"pending"}
            """;
        Check(PromotionalResetFeed.ParseState(upcoming, Read("{\"events\":[" + pending + "]}"), ResetAt.AddMinutes(-10))
            is { Notice: { Id: "first", ExpectedAt: null, Kind: PromotionalResetKind.Global }, LatestGlobalReset: null },
            "An explicit global promise opens the watch without inventing a countdown");
        Check(PromotionalResetFeed.ParseState(upcoming, Read("{\"events\":[" + pending.Replace("global", "regional") + "]}"), ResetAt)
            is { Notice: null, LatestGlobalReset: null }, "A promise not classified as global is ignored");

        var holiday = """
            {"official_signal":{"tweet_id":"first","at":"2026-12-27T01:21:52Z","url":"https://x.com/thsottiaux/status/42",
             "signal_type":"promise","window":null,"summary":"Tomorrow there is another one to celebrate the holidays. Lands by 4pm PST."}}
            """;
        var poll = new DateTimeOffset(2026, 12, 27, 18, 0, 0, TimeSpan.Zero);
        var deadline = new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.FromHours(8));
        PromotionalResetFeedState Holiday(string signal, string row = pending) =>
            PromotionalResetFeed.ParseState(Read(signal), Read("{\"events\":[" + row + "]}"), poll);
        Check(Holiday(holiday) is { Notice: { ExpectedAt: var target, WindowEnd: var end }, LatestGlobalReset: null }
            && target == deadline && end == deadline, "Tomorrow by 4pm PST uses the Pacific posting date even after midnight UTC");
        Check(Holiday(holiday.Replace("4pm PST", "4:30 PM PDT")).Notice?.ExpectedAt == deadline.AddMinutes(-30),
            "Explicit daylight offsets and minutes are respected");
        foreach (var vague in new[] { "4pm", "4pm PT", "25pm PST" })
            Check(Holiday(holiday.Replace("4pm PST", vague)).Notice is { ExpectedAt: null }, "No deadline from ambiguous or invalid times");
        var window = """{"end_at":"2026-12-28T02:00:00Z"}""";
        var timedRow = pending.Replace("\"pending\"", "\"pending\",\"official_window\":" + window);
        Check(Holiday(holiday, timedRow).Notice?.ExpectedAt == deadline.AddHours(2)
            && Holiday(holiday.Replace("null", window.Replace("02:00", "03:00")), timedRow).Notice?.ExpectedAt == deadline.AddHours(3),
            "Structured signal and matching feed windows take precedence over text");

        var completedForecast = Read("""
            {"last_reset_at":"2026-12-02T04:46:02Z","official_signal":null}
            """);
        const string rollout = """
            {"events":[{"id":"first","scope":"global","type":"reset","reset_verification_status":"pending",
             "observation_result":"reset_observed","observed_at":"2026-12-02T04:46:02Z","preview":false}]}
            """;
        var observed = PromotionalResetFeed.ParseState(completedForecast, Read(rollout), ResetAt.AddMinutes(5));
        Check(observed is { Notice: null, LatestGlobalReset.Id: "first" } && observed.LatestGlobalReset.At == ResetAt,
            "The completed rollout survives the forecast losing its official signal without resurfacing as a countdown");
        Check(PromotionalResetFeed.ParseState(upcoming, Read(rollout), ResetAt.AddMinutes(5)) is { LatestGlobalReset.At: var arrival }
            && arrival == ResetAt, "The observation does not rely on the forecast clock advancing");
        Check(PromotionalResetFeed.ParseState(default, Read(rollout), ResetAt.AddMinutes(5))
            is { ForecastAvailable: false, LatestGlobalReset.Id: "first" }, "A missing forecast does not discard positive arrival evidence");
        var next = Read("""
            {"last_reset_at":"2026-12-02T04:46:02Z","official_signal":{"tweet_id":"next","at":"2026-12-02T04:44:12Z",
             "url":"https://x.com/thsottiaux/status/43","signal_type":"dated_commitment","window":{"target_at":"2026-12-03T07:59:59.999Z"}}}
            """);
        var both = Read(rollout.Replace("}]}", "},{\"id\":\"next\",\"scope\":\"global\",\"type\":\"reset\"}]}"));
        Check(PromotionalResetFeed.ParseState(next, both, ResetAt.AddMinutes(5))
            is { Notice.Id: "next", LatestGlobalReset.Id: "first" },
            "The next announcement and the completed rollout coexist");
        foreach (var invalid in new[] {
            rollout.Replace("reset_observed", "unknown"),
            rollout.Replace("reset_observed", "no_change_observed").Replace("\"preview\":false", "\"confirmed\":true"),
            rollout.Replace("reset_observed", "unknown").Replace("pending", "verified"),
            rollout.Replace("04:46:02", "05:00:00"),
            rollout.Replace("observed_at", "announced_at"),
            rollout.Replace("false", "true"),
            rollout.Replace("\"type\":\"reset\"", "\"type\":\"reset\",\"reset_kind\":\"banked\"")
        })
            Check(PromotionalResetFeed.ParseState(completedForecast, Read(invalid), ResetAt.AddMinutes(5)).LatestGlobalReset is null,
                "Claims, negative observations, future times, previews and banked grants are not arrival evidence");
        return Task.CompletedTask;
    }

    public static Task DelayedConfirmation()
    {
        var reset = new GlobalResetObservation("first", ResetAt);
        var watch = new FrenzyWatch(null, ResetAt.AddMinutes(-15), ["current", "unused", "late"]);
        var before = ResetAt.AddSeconds(-25);
        var first = ResetAt.AddSeconds(-10); // The account rolled over just before the tracker recorded it.
        var after = ResetAt.AddSeconds(20);
        var natural = ResetAt.AddDays(4);
        watch.Observe(Usage("current", before, natural, 3));
        watch.Observe(Usage("current", first, first.AddMinutes(Week), 1));
        watch.Observe(Usage("current", after, first.AddMinutes(Week), 2));
        watch.Observe(Usage("unused", before, before.AddMinutes(Week), 0));
        watch.Observe(Usage("unused", after, after.AddMinutes(Week), 0));
        watch.Observe(Usage("late", before, natural, 60));
        watch.Observe(Usage("late", after, natural, 62));
        Check(!watch.HasLanded("current") && !watch.HasLanded("unused"), "Without an event, live readings are evidence only");
        Check(watch.ConfirmGlobalReset(reset).ToHashSet().SetEquals(["current", "unused"])
            && !watch.AllAccountsLanded, "A delayed report replays live samples, including low usage and already unused rolling windows");
        watch.AttachAnnouncement(new("next", PromotionalResetKind.Global, ResetAt.AddMinutes(-2), ResetAt.AddDays(1), null));
        Check(watch.Announcement is null && watch.EndsAt == ResetAt.AddDays(1), "A future forecast cannot replace the observed rollout in this watch");
        Check(watch.ConfirmGlobalReset(reset).Count == 0, "Polling the same observation cannot deliver twice");
        var late = ResetAt.AddMinutes(4);
        Check(watch.Observe(Usage("late", late, late.AddMinutes(Week), 0)) && watch.AllAccountsLanded,
            "The final participant can still receive its reset after the public confirmation");
        return Task.CompletedTask;
    }

    public static Task NoUnverifiedPause()
    {
        var reset = new GlobalResetObservation("rollout", ResetAt);
        var before = ResetAt.AddSeconds(-20);
        var after = ResetAt.AddSeconds(20);
        var natural = ResetAt.AddDays(3);
        var watch = new FrenzyWatch(null, ResetAt.AddMinutes(-15), ["first-only", "natural", "banked", "unchanged", "unused", "incomplete"]);
        watch.Observe(Usage("first-only", after, after.AddMinutes(Week), 0));
        watch.Observe(Usage("natural", before, ResetAt, 99));
        watch.Observe(Usage("natural", after, ResetAt.AddMinutes(Week), 0));
        watch.Observe(Usage("banked", before, natural, 30));
        watch.Observe(Usage("banked", after, after.AddMinutes(Week), 0, cards: 1));
        watch.Observe(Usage("unchanged", before, natural, 3));
        watch.Observe(Usage("unchanged", after, natural, 1));
        watch.Observe(Usage("unused", before.AddSeconds(-30), natural, 0));
        watch.Observe(Usage("unused", before, natural, 0));
        var incomplete = Usage("incomplete", before, natural, 0);
        incomplete.Buckets[0].Windows.Add(new() { Kind = "primary", DurationMinutes = 300, UsedPercent = 10, ResetsAt = natural.ToUnixTimeSeconds() });
        watch.Observe(incomplete);
        watch.Observe(Usage("incomplete", after, after.AddMinutes(Week), 0));
        Check(watch.ConfirmGlobalReset(reset).Count == 0 && !watch.AllAccountsLanded,
            "Missing live history, natural renewal, card redemption, a steady deadline and incomplete windows are not delivery");
        Check(watch.Observe(Usage("unused", after, after.AddMinutes(Week), 0)) && !watch.AllAccountsLanded,
            "An unused account only qualifies once a live reading crosses the reported event");
        Check(!watch.Observe(Usage("first-only", after.AddSeconds(30), after.AddMinutes(Week), 0)),
            "Two readings taken after the event cannot stand in for a pre-reset baseline");
        var rearmed = new FrenzyWatch(null, after, ["current"]);
        rearmed.Observe(Usage("current", after, natural, 0));
        Check(rearmed.ConfirmGlobalReset(reset).Count == 0
            && !rearmed.Observe(Usage("current", after.AddSeconds(30), natural, 0)),
            "A reset from before this watch started must not pause a later task");
        var next = new PromotionalReset("next", PromotionalResetKind.Global, ResetAt.AddMinutes(-2), ResetAt.AddDays(1), null);
        var pinned = new FrenzyWatch(next, ResetAt.AddMinutes(-1), ["current"]);
        pinned.Observe(Usage("current", before, natural, 0));
        pinned.Observe(Usage("current", after, natural, 0));
        Check(pinned.ConfirmGlobalReset(reset).Count == 0 && pinned.Announcement == next,
            "A watch expressly started for the next announced reset ignores the previous rollout");
        return Task.CompletedTask;
    }

    private static UsageSnapshot Usage(string id, DateTimeOffset at, DateTimeOffset expires, double used, int cards = 2) => new()
    {
        AccountId = id, FetchedAt = at, ResetCreditAvailableCount = cards,
        Buckets = [new() { LimitId = "codex", Windows = [new() { Kind = "secondary", DurationMinutes = Week, UsedPercent = used, ResetsAt = expires.ToUnixTimeSeconds() }] }]
    };

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static JsonElement Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
