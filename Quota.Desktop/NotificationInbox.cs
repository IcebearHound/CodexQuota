using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Quota.Core;

namespace Quota.Desktop;

public enum NotificationBadge { None, Unread, Important }

public sealed class NotificationInbox : Observable
{
    internal const int Capacity = 200;
    private AccountStore? store;
    public IReadOnlyList<NotificationEntry> Entries { get; private set; } = [];
    public int UnreadCount { get; private set; }
    public bool HasUnread => UnreadCount > 0;
    public NotificationBadge Badge { get; private set; }
    public bool Saved { get; private set; } = true;

    internal void Load(AccountStore source)
    {
        store = source;
        Replace(source.LoadNotificationHistory().Where(entry => entry is { Title.Length: > 0, Detail: not null })
            .Take(Capacity).ToArray(), save: false);
    }

    internal NotificationEntry Record(string title, string detail, NotificationCategory category, NotificationTone tone = NotificationTone.Neutral,
        NotificationDestination destination = NotificationDestination.None, bool resetSource = false, string? occurrence = null, string[]? targets = null)
    {
        if (occurrence is not null && Entries.FirstOrDefault(entry => entry.Occurrence == occurrence) is { } existing) return existing;
        var entry = new NotificationEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, title, detail, category, tone,
            destination, resetSource, Occurrence: occurrence, Targets: targets);
        Replace(Entries.Prepend(entry).Take(Capacity).ToArray());
        return entry;
    }

    internal void MarkRead(Guid id)
    {
        if (!Entries.Any(entry => entry.Id == id && !entry.IsRead)) return;
        Replace(Entries.Select(entry => entry.Id == id ? entry with { IsRead = true } : entry).ToArray());
    }

    internal void MarkAllRead()
    {
        if (HasUnread) Replace(Entries.Select(entry => entry.IsRead ? entry : entry with { IsRead = true }).ToArray());
    }

    internal StorageCleanupResult Clear()
    {
        var result = store?.ClearNotificationHistory() ?? default;
        Saved = result.Skipped == 0;
        if (Saved) Replace([], save: false);
        else Raise("");
        return result;
    }

    private void Replace(IReadOnlyList<NotificationEntry> entries, bool save = true)
    {
        Entries = entries;
        UnreadCount = entries.Count(entry => !entry.IsRead);
        Badge = entries.Any(entry => !entry.IsRead && entry.Tone is NotificationTone.Warning or NotificationTone.Error)
            ? NotificationBadge.Important : HasUnread ? NotificationBadge.Unread : NotificationBadge.None;
        if (save && store is not null)
        {
            try { store.SaveNotificationHistory(entries); Saved = true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Saved = false; }
        }
        Raise("");
    }
}
