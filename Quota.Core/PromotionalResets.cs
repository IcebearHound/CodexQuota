using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Quota.Core;

public enum PromotionalResetKind { Global, Banked }

public sealed record PromotionalReset(string Id, PromotionalResetKind Kind, DateTimeOffset AnnouncedAt,
    DateTimeOffset? ExpectedAt, DateTimeOffset? WindowEnd, bool BankedAvailable = false)
{
    public bool IsAnnouncement { get; init; } = !BankedAvailable;
    // A public target is not an account's delivery time. Keep watching through a staggered rollout.
    public DateTimeOffset WatchUntil => (WindowEnd ?? ExpectedAt ?? AnnouncedAt).AddHours(24);
}

public sealed record GlobalResetObservation(string Id, DateTimeOffset At);
public sealed record PromotionalResetFeedState(PromotionalReset? Notice, GlobalResetObservation? LatestGlobalReset, bool ForecastAvailable = true);

public sealed class PromotionalResetThrottledException(DateTimeOffset retryAt) : HttpRequestException
{
    public DateTimeOffset RetryAt { get; } = retryAt;
}

public sealed class PromotionalResetFeed(HttpClient http)
{
    public const string Source = "https://codex-reset.com/";

    public async Task<PromotionalReset?> ReadAsync(DateTimeOffset now, CancellationToken token)
        => (await ReadStateAsync(now, token).ConfigureAwait(false)).Notice;

    public async Task<PromotionalResetFeedState> ReadStateAsync(DateTimeOffset now, CancellationToken token)
    {
        var forecast = ReadForecastAsync(token);
        var feed = ReadDocumentAsync("feed", token);
        await Task.WhenAll(forecast, feed).ConfigureAwait(false);
        return ParseState(await forecast.ConfigureAwait(false), await feed.ConfigureAwait(false), now);
    }

    private async Task<JsonElement> ReadForecastAsync(CancellationToken token)
    {
        try { return await ReadDocumentAsync("forecast", token).ConfigureAwait(false); }
        catch (Exception error) when (!token.IsCancellationRequested && error is not PromotionalResetThrottledException
            && error is HttpRequestException or System.IO.IOException or JsonException or OperationCanceledException)
        { return default; }
    }

    private async Task<JsonElement> ReadDocumentAsync(string endpoint, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Source + "api/" + endpoint);
        request.Headers.UserAgent.ParseAdd("CodexQuota (+https://github.com/IcebearHound/CodexQuota)");
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests && response.Headers.RetryAfter is { } retry)
            throw new PromotionalResetThrottledException(retry.Date ?? DateTimeOffset.UtcNow + (retry.Delta ?? TimeSpan.Zero));
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        return document.RootElement.Clone();
    }

    internal static PromotionalReset? Parse(JsonElement forecast, JsonElement feed, DateTimeOffset now)
        => ParseState(forecast, feed, now).Notice;

    internal static PromotionalResetFeedState ParseState(JsonElement forecast, JsonElement feed, DateTimeOffset now)
    {
        JsonElement signal = default;
        var forecastAvailable = forecast.ValueKind == JsonValueKind.Object && forecast.TryGetProperty("official_signal", out signal);
        if (feed.ValueKind != JsonValueKind.Object || !feed.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
            throw new JsonException("Unexpected Codex Reset feed.");

        static bool Banked(JsonElement evt) => evt.Str("reset_kind") == "banked" || evt.Str("group") == "credits"
            || evt.Bool("banked_grant") == true || evt.Str("kind") is "banked" or "banked_announcement";
        static bool GlobalReset(JsonElement evt) => evt.Str("scope") == "global" && evt.Str("type") == "reset" && !Banked(evt);
        static bool Completed(JsonElement evt) => evt.Bool("confirmed") == true
            || evt.Str("reset_verification_status") == "verified" || evt.Str("observation_result") == "reset_observed";
        static bool SourcePost(JsonElement evt) => Uri.TryCreate(evt.Str("url"), UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && (uri.Host is "x.com" or "twitter.com")
            && uri.AbsolutePath.Contains("/status/", StringComparison.Ordinal);
        static DateTimeOffset? At(JsonElement evt, string key) =>
            evt.Str(key) is { } raw && raw.Contains('T') &&
            (raw.EndsWith('Z') || raw.LastIndexOfAny(['+', '-']) > raw.IndexOf('T')) &&
            DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : null;
        static (DateTimeOffset? Target, DateTimeOffset? End) Timing(JsonElement evt, string field)
        {
            if (evt.ValueKind != JsonValueKind.Object || !evt.TryGetProperty(field, out var window)) return default;
            var end = At(window, "end_at");
            return (At(window, "target_at") ?? end, end);
        }

        var id = signal.Str("tweet_id");
        var rows = events.EnumerateArray().Where(evt => evt.ValueKind == JsonValueKind.Object).ToArray();
        var lastResetAt = At(forecast, "last_reset_at");
        // A preview can back an explicit forecast commitment, but never a past reset or an arrival.
        var recordedResets = rows.Where(evt => GlobalReset(evt) && evt.Bool("preview") != true);
        // The forecast clock can advance on a completed announcement. Only the feed's
        // positive quota observation is evidence of arrival, and it can publish separately.
        var observed = recordedResets
            .Where(evt => evt.Str("observation_result") == "reset_observed" && evt.Str("id") is { Length: > 0 }
                && At(evt, "observed_at") is { } at && at <= now)
            .Select(evt => new GlobalResetObservation(evt.Str("id")!, At(evt, "observed_at")!.Value))
            .MaxBy(evt => evt.At);
        if (!forecastAvailable) return new(null, observed, ForecastAvailable: false);
        var lastResetId = lastResetAt is { } last && last <= now
            ? recordedResets.FirstOrDefault(evt => Completed(evt)
                && (At(evt, "observed_at") == last || At(evt, "effective_at") == last)).Str("id")
            : null;
        var matching = rows.FirstOrDefault(evt => evt.Str("id") == id && id is not null);
        var signalType = signal.Str("signal_type");
        if (id is { Length: > 0 } && At(signal, "at") is { } announced && announced <= now && SourcePost(signal)
            && (signalType is "dated_commitment" or "undated_commitment" or "future_commitment"
                || signalType == "promise" && GlobalReset(matching)))
        {
            var banked = Banked(signal) || Banked(matching);
            // A previous rollout can be recorded after the next one is announced.
            var global = !banked && GlobalReset(matching) && !Completed(matching)
                && (!(lastResetAt >= announced && lastResetAt <= now) || lastResetId is not null && lastResetId != id);
            var (target, end) = Timing(signal, "window");
            if (global && target is null)
            {
                (target, end) = Timing(matching, "official_window");
                if (target is null)
                    target = end = TomorrowDeadline(signal.Str("summary") ?? matching.Str("summary"), announced);
            }
            var notice = new PromotionalReset(id, banked ? PromotionalResetKind.Banked : PromotionalResetKind.Global, announced, target, end,
                banked && matching.Str("banked_state") == "available");
            if ((global || banked && matching.Bool("preview") != true) && now <= notice.WatchUntil) return new(notice, observed);
        }

        // A historical grant can trigger a notification, but cannot stand in for a current forecast.
        var bankedHistory = rows.Where(Banked).Where(evt => evt.Str("banked_state") is "announced" or "available"
                || evt.Bool("banked_grant") == true || evt.Str("kind") == "banked_announcement")
            .Where(evt => evt.Bool("preview") != true && (SourcePost(evt)
                || evt.Str("source") == "observed" && evt.Str("banked_state") == "available"))
            .Where(evt => At(evt, "announced_at") is { } at && at <= now && now - at <= TimeSpan.FromDays(7))
            .Select(evt =>
            {
                var (target, end) = Timing(evt, "official_window");
                return new PromotionalReset(evt.Str("id") ?? "", PromotionalResetKind.Banked, At(evt, "announced_at")!.Value,
                    target, end, evt.Str("banked_state") == "available") { IsAnnouncement = false };
            }).Where(evt => evt.Id.Length != 0).MaxBy(evt => evt.AnnouncedAt);
        return new(bankedHistory, observed);
    }

    private static DateTimeOffset? TomorrowDeadline(string? summary, DateTimeOffset announced)
    {
        // Some commitments have no structured window. Interpret "tomorrow" in the
        // post's explicit time zone, not relative to the polling date or the PC.
        if (summary is not { Length: > 0 and <= 1000 }) return null;
        var match = Regex.Match(summary,
            @"\btomorrow\b.{0,120}?\bby\s+(?<time>[0-9]{1,2}(?::[0-9]{2})?\s*[ap]m)\s+(?<zone>PST|PDT)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        if (!match.Success || !TimeOnly.TryParseExact(match.Groups["time"].Value, ["htt", "h:mmtt", "h tt", "h:mm tt"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return null;
        var offset = TimeSpan.FromHours(match.Groups["zone"].Value.Equals("PST", StringComparison.OrdinalIgnoreCase) ? -8 : -7);
        var tomorrow = announced.ToOffset(offset).Date.AddDays(1);
        return new DateTimeOffset(tomorrow + time.ToTimeSpan(), offset);
    }
}
