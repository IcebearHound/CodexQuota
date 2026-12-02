using System.Globalization;

namespace Quota.Core;

public sealed record FrenzyChat(string ThreadId, string? TurnId, string? GoalId, bool QuotaBlocked = false)
{
    public DateTimeOffset? InterruptedAt { get; init; }
}

public static class FrenzyHandoff
{
    // Goals can be between turns and have no running rollout at all.
    public static CodexActivitySnapshot WithGoals(string home, CodexActivitySnapshot snapshot, DateTimeOffset watchStarted)
    {
        var path = Path.Combine(home, "goals_1.sqlite");
        if (snapshot.Kind == CodexActivityKind.Offline || !File.Exists(path)) return snapshot;
        using var db = new CodexLocalDatabase(path, readOnly: true);
        var goals = db.Read("""
            SELECT thread_id, goal_id FROM thread_goals
            WHERE status = 'active' OR (status = 'usage_limited' AND updated_at_ms >= CAST(? AS INTEGER))
            """, watchStarted.AddMinutes(-35).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        if (goals.Count == 0) return snapshot;
        var catalog = new CodexSessionCatalog(home);
        catalog.Refresh();
        var desktop = snapshot.Turns.Where(t => t.IsDesktop).Select(t => t.ThreadId).ToHashSet();
        return snapshot with { FrenzyGoals = goals.Where(g => (desktop.Contains(g.Key) || catalog.IsDesktop(g.Key))
            && catalog.ResolveThreadId(g.Key) == g.Key).ToDictionary(g => g.Key, g => g.Value) };
    }

    public static FrenzyChat[] Capture(CodexActivitySnapshot snapshot, DateTimeOffset watchStarted)
    {
        if (snapshot.Kind == CodexActivityKind.Offline) return [];
        var chats = new Dictionary<string, FrenzyChat>();
        var turns = snapshot.Turns.Where(t => t.IsDesktop).DistinctBy(t => t.ThreadId).ToDictionary(t => t.ThreadId);
        foreach (var (id, turn) in turns)
            if (!turn.WaitingForInput && (turn.Kind == CodexActivityKind.Working || turn.QuotaBlocked && turn.LastActivityAt >= watchStarted.AddMinutes(-35)))
                chats[id] = new(id, turn.TurnId, null, turn.QuotaBlocked);
        foreach (var (id, goal) in snapshot.FrenzyGoals)
        {
            var turn = turns.GetValueOrDefault(id);
            if (turn?.Kind == CodexActivityKind.NeedsInput || turn?.WaitingForInput == true || turn is { Kind: CodexActivityKind.Error, QuotaBlocked: false }) continue;
            chats[id] = new(id, turn?.TurnId, goal, turn?.QuotaBlocked == true);
        }
        return chats.Values.ToArray();
    }

    public static bool StillInterrupted(FrenzyChat chat, CodexActivitySnapshot observed)
    {
        var latest = observed.Turns.FirstOrDefault(turn => turn.ThreadId == chat.ThreadId);
        return latest is null || (!latest.WaitingForInput && latest.Kind != CodexActivityKind.NeedsInput
            && latest.StartedAt <= chat.InterruptedAt);
    }

    // A pause is ours to reverse only if this exact goal was runnable immediately before closing
    // and its pause was recorded by the time the desktop exited. Never reactivate a later user pause.
    internal static string? GoalStatus(string home, FrenzyChat chat, DateTimeOffset closedAt)
    {
        var path = Path.Combine(home, "goals_1.sqlite");
        if (!File.Exists(path)) return null;
        using var db = new CodexLocalDatabase(path, readOnly: true);
        return db.Read("""
            SELECT goal_id, status FROM thread_goals WHERE thread_id = ? AND goal_id = ?
            AND (status IN ('active','usage_limited') OR (status = 'paused' AND updated_at_ms <= CAST(? AS INTEGER)))
            """, chat.ThreadId, chat.GoalId!, closedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).SingleOrDefault().Value;
    }
}
