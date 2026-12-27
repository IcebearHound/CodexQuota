using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Quota.Core;

namespace Quota.Desktop;

public sealed class AccountGroupViewModel : Observable, IDisposable
{
    private readonly AccountViewModel[] sources;
    private readonly ResetStatusViewModel? resetStatus;
    private AccountViewModel[] selected = [];
    private AccountViewModel primary;
    private bool disposed;
    private bool showUsed;
    public bool ShowUsed
    {
        get => showUsed;
        set
        {
            showUsed = value;
            foreach (var bucket in Buckets) foreach (var window in bucket.Windows) window.ShowUsed = value;
            if (CurrentTaskbarPair is null && CurrentTaskbarWindow is { } current) current.ShowUsed = value;
            SetPairBasis(CurrentTaskbarPair);
            if (!ReferenceEquals(CurrentTaskbarPair, FlyoutQuotaPair)) SetPairBasis(FlyoutQuotaPair);
            Raise(nameof(FocusWindow)); Raise(nameof(FocusCaption)); Raise(nameof(MetricTooltip)); Raise(nameof(TaskbarQuotaTooltip)); Raise(nameof(HasLowQuota)); Raise(nameof(StatusColor));
        }
    }
    public WindowViewModel? FocusWindow => Buckets.SelectMany(bucket => bucket.Windows).OrderBy(window => window.Remaining).FirstOrDefault();
    public string FocusCaption => FocusWindow is { } window ? window.Caption + " · " + window.Label : "";
    public string ResetCardSummary => selected.Length > 1 ? string.Join(Environment.NewLine, selected.Select((source, index) => L.F("工作区 {0} · {1}", "Workspace {0} · {1}", index + 1, source.ResetCardSummary))) : primary.ResetCardSummary;
    public string ResetInfoSummary => resetStatus?.UpcomingGlobalReset is { } global ? ResetCardSummary + Environment.NewLine + global : ResetCardSummary;
    public bool WeeklyTimerPending => selected.Any(source => source.WeeklyTimerPending);
    private bool CurrentWeekPending => IsCurrent && CurrentLogin!.WeeklyTimerPending;
    private static string PendingLabel => L.F("周额度待计时", "Week not started");
    private static string PendingHint => L.F("周额度已满，重置时间仍在顺延。用该账号发送一条消息即可开始计时。",
        "Weekly quota is full and its reset keeps moving. Send a message on this account to start the timer.");
    public string ResetColor => WeeklyTimerPending ? ThemeService.WarningColor : ThemeService.SecondaryColor;
    public string? PanelResetText => WeeklyTimerPending ? PendingLabel : FocusWindow?.ResetText;
    public string? ResetTimeTooltip => WeeklyTimerPending ? PendingHint + Environment.NewLine + ResetDetails : ResetDetails;
    private string? ResetDetails => resetStatus?.UpcomingGlobalReset is not { } global ? FocusWindow?.ResetTooltip
        : FocusWindow is { } window ? L.F("自然重置 · {0}", "Scheduled reset · {0}", window.ResetTooltip) + Environment.NewLine + global : global;
    public string CardResetText
    {
        get
        {
            if (WeeklyTimerPending) return PendingLabel;
            var focus = FocusWindow;
            var now = DateTimeOffset.UtcNow;
            if (resetStatus?.UpcomingGlobalReset is null || resetStatus.UpcomingGlobalResetAt <= now)
                return focus?.ResetText ?? "—";
            var scheduled = focus?.ScheduledResetAt is { } at ? WindowViewModel.CompactCountdown(at - now) : "—";
            var global = resetStatus.UpcomingGlobalResetAt is { } estimate
                ? "≈" + WindowViewModel.CompactCountdown(estimate - now) : L.F("未定", "TBD");
            return L.F("自然 {0} · 全局 {1}", "Cycle {0} · Global {1}", scheduled, global);
        }
    }
    public bool HasMetric => FocusWindow is not null;
    public string MetricTooltip => string.Join(Environment.NewLine, new[]
    {
        primary.ApiCacheLabel is not null ? primary.UpdatedTooltip : null,
        WeeklyTimerPending ? PendingHint : null,
        Identity, SourceSummary, ResetInfoSummary,
        string.Join(Environment.NewLine, Buckets.SelectMany(bucket => bucket.Windows.Select(window =>
            $"{bucket.Name} · {window.Label} · {window.RingCaption} {window.Percent} · {window.ResetText}"))),
        FocusWindow?.ApiCycleTooltip, Error
    }.Where(line => !string.IsNullOrEmpty(line)));

    public string Key { get; }
    public IReadOnlyList<AccountViewModel> Sources => sources;
    internal IReadOnlyList<AccountViewModel> Workspaces => selected;
    public ObservableCollection<BucketViewModel> Buckets { get; } = [];
    public string Name => sources.FirstOrDefault(source => source.Record.CustomName)?.Name ?? sources.FirstOrDefault(source => source.Managed)?.Name ?? primary.Name;
    public bool IsApi => primary.Record.IsApi;
    public bool ShowCodexSwitch => !IsApi;
    public string DisplayName => IsApi ? "API · " + Name : Name;
    public string? WidgetResetText => WeeklyTimerPending ? PendingLabel : FormatWidgetReset(FocusWindow, includeSource: false);
    public string? LabeledWidgetResetText => primary.ApiCacheLabel ?? (WeeklyTimerPending ? PendingLabel : FormatWidgetReset(FocusWindow, includeSource: true));
    public string? ApiStripCaption => primary.ApiCacheLabel ?? FocusWindow?.StripApiExpiry;
    public bool WidgetShowsGlobalReset => !WeeklyTimerPending && EarlierGlobalReset(DateTimeOffset.UtcNow, FocusWindow) is not null;

    internal bool HasCurrentLogin => CurrentLogin is not null;
    private AccountViewModel? CurrentLogin { get; }
    // A group can include several workspaces on the same email; the taskbar uses only the local login's reading.
    public WindowViewModel? CurrentTaskbarWindow { get; private set; }
    public TaskbarQuotaPair? CurrentTaskbarPair { get; private set; }
    public TaskbarQuotaPair? FlyoutQuotaPair { get; private set; }
    public bool FlyoutShowsPair => FlyoutQuotaPair is not null;
    public bool FlyoutShowsSingleQuota => !FlyoutShowsPair;
    private bool TaskbarTimerPending => CurrentTaskbarPair is null && CurrentWeekPending;
    public string? TaskbarResetText => TaskbarTimerPending ? L.F("待计时", "Idle") : FormatWidgetReset(CurrentTaskbarWindow, includeSource: false);
    public string? LabeledTaskbarResetText => TaskbarTimerPending ? PendingLabel : FormatWidgetReset(CurrentTaskbarWindow, includeSource: true);
    public bool TaskbarShowsGlobalReset => !TaskbarTimerPending && EarlierGlobalReset(DateTimeOffset.UtcNow, CurrentTaskbarWindow) is not null;
    public string? TaskbarQuotaTooltip => CurrentLogin is not { } login ? null : string.Join(Environment.NewLine, new[]
    {
        L.F("当前 Codex 登录 · {0}", "Current Codex login · {0}", DisplayName),
        CurrentWeekPending ? PendingHint : null,
        CurrentTaskbarPair is { } pair ? Describe(pair.Short.Window) + Environment.NewLine + Describe(pair.Weekly.Window) :
        CurrentTaskbarWindow is { } window ? Describe(window) :
            L.F("尚未核实当前登录的额度", "Quota for the current login has not been verified"),
        login.AwaitingRestart ? L.F("等待 Codex 重启，显示换号前的额度。", "Showing the previous account until Codex restarts.") : null,
        CurrentTaskbarWindow is null ? login.ErrorDetail : login.Updated,
        resetStatus?.UpcomingGlobalReset
    }.Where(line => !string.IsNullOrEmpty(line)));

    private static string Describe(WindowViewModel window) => $"{window.Label} · {window.Caption} {window.Percent} · {window.ResetText}";

    private TaskbarQuotaPair? PlusPair(AccountViewModel source)
    {
        if (source.Snapshot?.PlusQuotaWindows() is not { } windows) return null;
        TaskbarQuotaCycle Cycle(QuotaWindow window, bool weekly)
        {
            var model = new WindowViewModel(window) { ShowUsed = showUsed };
            return new(model, weekly, () =>
            {
                if (weekly && source.WeeklyTimerPending) return L.F("待计时", "Idle");
                var now = DateTimeOffset.UtcNow;
                return EarlierGlobalReset(now, model) is { } global
                    ? "≈" + WindowViewModel.CompactCountdown(global - now) : model.CompactResetText;
            });
        }
        return new(Cycle(windows.Short, false), Cycle(windows.Weekly, true));
    }

    private void SetPairBasis(TaskbarQuotaPair? pair)
    {
        if (pair is null) return;
        pair.Short.Window.ShowUsed = pair.Weekly.Window.ShowUsed = showUsed;
    }

    private string? FormatWidgetReset(WindowViewModel? focus, bool includeSource)
    {
        var now = DateTimeOffset.UtcNow;
        if (EarlierGlobalReset(now, focus) is not { } global) return focus?.CompactResetText;
        var countdown = WindowViewModel.CompactCountdown(global - now);
        return includeSource ? L.F("全局 {0}", "Global {0}", countdown) : countdown;
    }

    // Only future times compete. Prefer the server's scheduled reset on a tie.
    private DateTimeOffset? EarlierGlobalReset(DateTimeOffset now, WindowViewModel? focus)
        => resetStatus?.UpcomingGlobalResetAt is { } global && global > now
            && (focus?.ScheduledResetAt is not { } scheduled || scheduled <= now || global < scheduled) ? global : null;
    public string EditableName => sources.FirstOrDefault(source => source.Record.CustomName)?.Record.Name ?? sources.FirstOrDefault(source => source.Managed)?.Record.Name ?? primary.Record.Name;
    public string Initial => Name.Length > 0 ? StringInfo.GetNextTextElement(Name).ToUpperInvariant() : "C";
    public bool ShowDetails => primary.ShowDetails;
    public bool ShowCompact => primary.ShowCompact;
    public string Identity => primary.Identity;
    public string? FlyoutIdentity => primary.SupplementalIdentity is { } detail && !string.Equals(detail, Name, StringComparison.OrdinalIgnoreCase) ? detail : null;
    public bool ShowFlyoutBucketNames => Buckets.Count > 1 || Buckets.Count == 1 && !IsApi && Buckets[0].Name != "CODEX";
    public string FlyoutStatus => IsApi || Plan == "—" ? Status : $"{Plan} · {Status}";
    public bool HasMultipleSources => sources.Length > 1;
    public bool IsCurrent => CurrentLogin is { Snapshot: not null } and ({ HasError: false, IsCached: false } or { AwaitingRestart: true });
    public bool CanSwitch => !IsCurrent && sources.Any(source => source.Managed);
    public string ActionHint => HasError ? sources.FirstOrDefault(source => source.HasError)?.ActionHint ?? primary.ActionHint : L.T("已同步");
    public string SourceSummary
    {
        get
        {
            var labels = sources.GroupBy(SourceName).Select(group => group.Count() > 1 ? $"{group.Key} ×{group.Count()}" : group.Key);
            var failed = sources.Count(source => source.HasError);
            return string.Join(" + ", labels) + (failed > 0 ? L.F(" · {0} 个来源需处理", " · {0} sources need attention", failed) : "");
        }
    }
    public string SourceTooltip => string.Join(Environment.NewLine, sources.Select(source => $"{SourceName(source)} · {source.Name} · {source.Status}"));
    public string Plan
    {
        get
        {
            var plans = selected.Select(source => source.Plan).Where(plan => plan != "—").Distinct().ToArray();
            return plans.Length > 1 ? L.T("多个套餐") : plans.FirstOrDefault() ?? primary.Plan;
        }
    }
    public bool IsRefreshing => sources.Any(source => source.IsRefreshing);
    public bool HasError => selected.Length > 0 ? selected.Any(source => source.HasError) : sources.All(source => source.HasError);
    public string? Error => HasError ? string.Join(" ", (selected.Length > 0 ? selected : sources).Where(source => source.HasError).Select(source => source.Error).Distinct()) : null;
    public bool NoSnapshot => Buckets.Count == 0;
    public bool Blocked => selected.Any(source => source.Blocked);
    public string BlockMessage => selected.Length > 1 ? L.T("服务端提示：部分工作区包含用量暂不可用。") : L.T("服务端提示：当前包含用量暂不可用。");
    public bool HasLowQuota => !(IsApi && (HasError || primary.IsCached)) && Buckets.SelectMany(bucket => bucket.Windows).Any(window => window.HasAlertMeasure && window.Remaining <= WindowViewModel.AlertThreshold);
    public string Updated => primary.Updated;
    public string UpdatedTooltip => string.Join(Environment.NewLine, selected.Select(source => $"{SourceName(source)} · {source.UpdatedTooltip}"));
    public string StatusColor => IsRefreshing ? ThemeService.AccentColor
        : HasError && (selected.Length > 0 ? selected : sources).Any(source => source.HasErrorAccent) ? ThemeService.DangerColor : ThemeService.SecondaryColor;
    public string Status
    {
        get
        {
            if (primary.ApiCacheLabel is { } label) return label;
            if (CurrentLogin?.AwaitingRestart == true) return L.F("待重启", "Restart pending");
            if (IsRefreshing) return L.T("更新中");
            if (HasError) return selected.Length > 1
                ? L.T(selected.Any(source => source.HasError && !source.IsStale) ? "需处理" : "部分过期") : primary.Status;
            if (selected.Length == 0) return primary.Status;
            return selected.Any(source => source.Status == L.T("缓存")) ? L.T("缓存") : IsCurrent ? L.T("使用中") : L.T("已同步");
        }
    }

    public AccountGroupViewModel(string key, IEnumerable<AccountViewModel> sources) : this(key, sources, null) { }

    internal AccountGroupViewModel(string key, IEnumerable<AccountViewModel> sources, ResetStatusViewModel? resetStatus)
    {
        Key = key;
        this.sources = sources.ToArray();
        if (this.sources.Length == 0) throw new ArgumentException("An account group requires at least one source.", nameof(sources));
        primary = this.sources[0];
        CurrentLogin = this.sources.FirstOrDefault(source => source.Record.IsCurrent);
        this.resetStatus = IsApi ? null : resetStatus;
        if (this.resetStatus is not null) this.resetStatus.PropertyChanged += ResetStatusChanged;
        foreach (var source in this.sources) source.PropertyChanged += SourceChanged;
        Refresh();
    }

    public static string KeyFor(AccountViewModel source)
    {
        if (source.Record.IsApi) return "api/" + source.Record.ApiOrganizationId;
        var email = source.Snapshot?.Email;
        if (string.IsNullOrWhiteSpace(email) && !source.Record.IsCurrent) email = source.Record.Email;
        return string.IsNullOrWhiteSpace(email) ? "source/" + source.Record.Id : "email/" + email.Trim().ToUpperInvariant();
    }

    public static List<AccountGroupViewModel> Build(IEnumerable<AccountViewModel> accounts) => Build(accounts, null);

    internal static List<AccountGroupViewModel> Build(IEnumerable<AccountViewModel> accounts, ResetStatusViewModel? resetStatus)
        => accounts.GroupBy(KeyFor, StringComparer.Ordinal).Select(group => new AccountGroupViewModel(group.Key, group, resetStatus)).ToList();

    public static string SourceName(AccountViewModel source)
        => source.Record.IsApi ? "OpenAI Platform" : source.Record.IsCurrent ? L.T("本机 Codex") : source.Record.ImportKey is not null ? "CC Switch" : L.T("浏览器登录");

    private void ResetStatusChanged(object? sender, PropertyChangedEventArgs args)
    {
        Raise(nameof(ResetInfoSummary)); Raise(nameof(ResetTimeTooltip)); Raise(nameof(MetricTooltip)); Raise(nameof(TaskbarQuotaTooltip));
        RaiseResetLabels();
    }

    private void RaiseResetLabels()
    {
        Raise(nameof(WeeklyTimerPending)); Raise(nameof(PanelResetText)); Raise(nameof(ResetColor));
        Raise(nameof(CardResetText));
        Raise(nameof(ApiStripCaption));
        Raise(nameof(WidgetResetText)); Raise(nameof(LabeledWidgetResetText)); Raise(nameof(WidgetShowsGlobalReset));
        Raise(nameof(TaskbarResetText)); Raise(nameof(LabeledTaskbarResetText)); Raise(nameof(TaskbarShowsGlobalReset));
        CurrentTaskbarPair?.UpdateClock();
        if (!ReferenceEquals(CurrentTaskbarPair, FlyoutQuotaPair)) FlyoutQuotaPair?.UpdateClock();
    }

    private void SourceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed) return;
        if (args.PropertyName == nameof(AccountViewModel.Updated))
        {
            foreach (var bucket in Buckets) bucket.UpdateClock();
            Raise(nameof(Updated)); Raise(nameof(Status)); Raise(nameof(FlyoutStatus)); Raise(nameof(UpdatedTooltip)); Raise(nameof(MetricTooltip)); Raise(nameof(TaskbarQuotaTooltip));
            RaiseResetLabels();
            return;
        }
        if (args.PropertyName is nameof(AccountViewModel.Identity) or nameof(AccountViewModel.Status) or nameof(AccountViewModel.Name) or nameof(AccountViewModel.ShowDetails)) Refresh();
    }

    private void Refresh()
    {
        selected = sources.Where(source => source.Snapshot is not null)
            .GroupBy(source => string.IsNullOrWhiteSpace(source.Snapshot!.AccountId) ? "source/" + source.Record.Id : "workspace/" + source.Snapshot.AccountId)
            .Select(group => Best(group)).ToArray();
        primary = Best(selected.Length > 0 ? selected : sources);
        Buckets.Clear();
        for (var index = 0; index < selected.Length; index++)
        {
            var source = selected[index];
            if (source.DisplaySnapshot is not { } display) continue;
            foreach (var bucket in display.Buckets)
            {
                var label = selected.Length > 1 ? L.F("{0} · 工作区 {1}", "{0} · workspace {1}", bucket.Name, index + 1) : null;
                Buckets.Add(source.BuildBucket(bucket, label));
            }
        }
        foreach (var bucket in Buckets) foreach (var window in bucket.Windows) window.ShowUsed = showUsed;
        CurrentTaskbarPair = IsCurrent ? PlusPair(CurrentLogin!) : null;
        // Keep the same primary reading when a crowded taskbar has room for only one gauge.
        CurrentTaskbarWindow = CurrentTaskbarPair?.Short.Window ?? (IsCurrent ? CurrentLogin!.FocusWindow : null);
        if (CurrentTaskbarPair is null && CurrentTaskbarWindow is { } current) current.ShowUsed = showUsed;
        FlyoutQuotaPair = ReferenceEquals(primary, CurrentLogin) ? CurrentTaskbarPair ?? PlusPair(primary) : PlusPair(primary);
        foreach (var property in new[]
        {
            nameof(Name), nameof(DisplayName), nameof(Initial), nameof(ShowDetails), nameof(ShowCompact), nameof(Identity),
            nameof(FlyoutIdentity), nameof(ShowFlyoutBucketNames), nameof(FlyoutStatus),
            nameof(SourceSummary), nameof(SourceTooltip), nameof(Plan), nameof(IsRefreshing), nameof(HasError),
            nameof(Error), nameof(NoSnapshot), nameof(Blocked), nameof(BlockMessage), nameof(HasLowQuota), nameof(IsCurrent), nameof(CanSwitch),
            nameof(Updated), nameof(UpdatedTooltip), nameof(StatusColor), nameof(Status), nameof(FocusWindow), nameof(CurrentTaskbarWindow), nameof(CurrentTaskbarPair), nameof(FlyoutQuotaPair), nameof(FlyoutShowsPair), nameof(FlyoutShowsSingleQuota), nameof(FocusCaption), nameof(HasMetric), nameof(MetricTooltip), nameof(TaskbarQuotaTooltip), nameof(ActionHint), nameof(ResetCardSummary), nameof(ResetInfoSummary), nameof(ResetTimeTooltip)
        }) Raise(property);
        RaiseResetLabels();
    }

    private static AccountViewModel Best(IEnumerable<AccountViewModel> candidates)
        => candidates.OrderBy(source => source.HasError).ThenBy(source => source.IsCached)
            .ThenByDescending(source => source.Snapshot?.FetchedAt ?? DateTimeOffset.MinValue).First();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (resetStatus is not null) resetStatus.PropertyChanged -= ResetStatusChanged;
        foreach (var source in sources) source.PropertyChanged -= SourceChanged;
    }
}

public sealed record TaskbarQuotaPair(TaskbarQuotaCycle Short, TaskbarQuotaCycle Weekly)
{
    internal void UpdateClock() { Short.UpdateClock(); Weekly.UpdateClock(); }
}

public sealed class TaskbarQuotaCycle(WindowViewModel window, bool weekly, Func<string> reset) : Observable
{
    public WindowViewModel Window { get; } = window;
    public string Caption => weekly ? L.F("周", "Wk") : "5h";
    public string Reset => reset();
    internal void UpdateClock() => Raise(nameof(Reset));
}
