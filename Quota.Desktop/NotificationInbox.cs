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
    internal event Action? Cleared;
    private AccountStore? store;
    public IReadOnlyList<NotificationEntry> Entries { get; private set; } = [];
    internal NotificationEntry? PendingInput { get; private set; }
    public int UnreadCount { get; private set; }
    public bool HasUnread => UnreadCount > 0;
    public NotificationBadge Badge { get; private set; }
    public bool Saved { get; private set; } = true;

    internal void Load(AccountStore source)
    {
        store = source;
        var history = source.LoadNotificationHistory();
        // Earlier versions saved each waiting set as a permanent, unkeyed notification.
        var removed = history.RemoveAll(entry => entry is
        {
            Category: NotificationCategory.Session, Tone: NotificationTone.Warning, Occurrence: null,
            Destination: NotificationDestination.Thread or NotificationDestination.None,
            Title: "需要你的输入" or "Your input is needed"
        });
        Replace(history.Where(entry => entry is { Title.Length: > 0, Detail: not null })
            .Take(Capacity).ToArray(), save: removed > 0);
    }

    internal void SetPendingInput(NotificationEntry? input)
    {
        if (input == PendingInput) return;
        if (input is not null && input.Id == PendingInput?.Id)
            Replace(Entries.Select(entry => entry.Id == input.Id ? input : entry).ToArray());
        else
        {
            var history = Entries.Where(entry => entry != PendingInput);
            Replace((input is null ? history : history.Prepend(input)).Take(Capacity).ToArray());
        }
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

    // Banners arrive after their display interval. Keep newer alerts ahead of them
    // and save the read state in one write, without flashing the unread badge.
    internal void ArchiveInline(NotificationEntry entry)
        => Replace(Entries.Prepend(entry).OrderByDescending(item => item.OccurredAt).Take(Capacity).ToArray());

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
        if (Saved) { Cleared?.Invoke(); Replace([], save: false); }
        else Raise("");
        return result;
    }

    private void Replace(IReadOnlyList<NotificationEntry> entries, bool save = true)
    {
        Entries = entries;
        PendingInput = entries.FirstOrDefault(entry => entry.Category == NotificationCategory.Session
            && entry.Occurrence?.StartsWith("input/", StringComparison.Ordinal) == true);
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
