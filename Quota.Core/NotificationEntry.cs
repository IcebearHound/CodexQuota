namespace Quota.Core;

public enum NotificationCategory { Application, Session, Quota, Reset, Frenzy }
public enum NotificationTone { Neutral, Success, Warning, Error }
public enum NotificationDestination
{
    None, SessionIssues, Updates, Frenzy,
    Thread, AccountQuota, ResetCards, ResetAnnouncement, Accounts, Widgets, Proxy, CodexProgram, NotificationSettings, ProfileRepair
}

public sealed record NotificationEntry(
    Guid Id, DateTimeOffset OccurredAt, string Title, string Detail,
    NotificationCategory Category, NotificationTone Tone, NotificationDestination Destination = NotificationDestination.None,
    bool ResetSource = false, bool IsRead = false, string? Occurrence = null, string[]? Targets = null);
