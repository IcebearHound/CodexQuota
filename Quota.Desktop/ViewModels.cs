using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using Quota.Core;

namespace Quota.Desktop;
public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
public sealed class BoolVisibility : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo culture) => value is true ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type t, object p, CultureInfo culture) => value is Visibility.Visible;
}
public sealed class WindowViewModel(QuotaWindow window, QuotaPaceReading? pace = null, decimal? apiCycleAllowanceUsd = null) : Observable
{
    public static double AlertThreshold { get; set; } = 5;
    private bool showUsed;
    public bool ShowUsed
    {
        get => showUsed;
        set { showUsed = value; Raise(nameof(Value)); Raise(nameof(Percent)); Raise(nameof(StripValue)); Raise(nameof(Caption)); Raise(nameof(RingCaption)); Raise(nameof(CompactRingCaption)); Raise(nameof(Color)); Raise(nameof(SecondaryGaugeColor)); }
    }
    public bool IsApi => window.ApiCredit is not null;
    public bool HasProgress => !IsApi || ApiDisplayPercent is not null;
    public bool HasAlertMeasure => !IsApi || window.ApiCredit?.RemainingPercent is not null;
    public string Label => IsApi ? L.F("赠送额度", "Grant") : !L.IsEnglish ? window.Label : window.DurationMinutes == 10080 ? "Weekly" : window.DurationMinutes is > 0 ? L.F(L.T("{0} 小时"), "{0:0.#} hours", window.DurationMinutes.Value / 60d) : "Usage window";
    public double Remaining => window.ApiCredit?.RemainingPercent ?? window.Remaining;
    private bool DisplayUsed => ShowUsed && (!IsApi || window.ApiCredit is { RemainingUsd: >= 0, SpentUsd: not null });
    private double? ApiDisplayPercent => window.ApiCredit?.DisplayPercent(apiCycleAllowanceUsd, DisplayUsed);
    public double Value => IsApi ? ApiDisplayPercent ?? 0 : DisplayUsed ? Math.Clamp(window.UsedPercent, 0, 100) : Remaining;
    public string Caption => DisplayUsed ? L.T("已用") : L.T("剩余");
    public string RingCaption => ApiDisplayPercent is { } progress ? $"{Caption} · {progress:0.#}%" : Caption;
    public string CompactRingCaption => L.IsEnglish && ApiDisplayPercent is { } progress
        ? $"{progress:0.#}% {(DisplayUsed ? "used" : "left")}" : RingCaption;
    private decimal? ApiAmount => window.ApiCredit is { } api ? DisplayUsed ? api.SpentUsd : api.RemainingUsd : null;
    public string? ApiRemainingText => window.ApiCredit is { } api ? FormatUsd(api.RemainingUsd, "US$") : null;
    public string Percent => ApiAmount is { } amount ? FormatUsd(amount) : $"{Value:0}%";
    public string StripValue => ApiAmount is { } amount ? FormatUsd(amount, format: "0.##") : Percent;
    private static string FormatUsd(decimal amount, string currency = "$", string format = "0.00") =>
        (amount < 0 ? "-" : "") + currency + Math.Abs(amount).ToString(format, CultureInfo.InvariantCulture);
    public string StripApiExpiry => window.ApiCredit?.NextExpiry is { } date
        ? L.F("{0:MM-dd} 到期", "Expires {0:MM-dd}", date) : "—";
    public string? ApiCycleTooltip => window.ApiCredit is not { } api ? null :
        api.DisplayAllowance(apiCycleAllowanceUsd) is { } allowance
            ? ApiCreditReading.IsCycleAllowanceValid(apiCycleAllowanceUsd)
                ? L.F("本周期赠送上限：US${0:0.##}", "Full-cycle allowance: US${0:0.##}", allowance)
                : L.F("账单已发放额度：US${0:0.##}", "Grants issued by billing: US${0:0.##}", allowance)
            : L.F("周期上限未知。可在 API 账号菜单设置。", "Cycle allowance unknown. Set it in the API account menu.");
    internal QuotaPaceReading? CurrentQuotaPace
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            return pace is { } reading && window.ResetsAt > now.ToUnixTimeSeconds()
                && now - reading.SampledAt < QuotaPaceHistory.Lookback ? reading : null;
        }
    }
    private string? AlertColor => HasAlertMeasure && Remaining <= AlertThreshold ? ThemeService.DangerColor : HasAlertMeasure && Remaining <= 20 ? ThemeService.WarningColor : null;
    public string Color => AlertColor ?? ThemeService.AccentColor;
    public string SecondaryGaugeColor => AlertColor ?? ThemeService.DataBlueColor;
    public string ResetText
    {
        get
        {
            if (window.ApiCredit is { } api)
                return api.NextExpiry is { } date ? L.F("{0:yyyy-MM-dd} 到期", "Expires {0:yyyy-MM-dd}", date) : L.F("暂无下一笔到期日期", "No upcoming expiry shown");
            if (window.ResetsAt is not { } epoch) return L.T("重置时间未提供");
            DateTimeOffset reset; try { reset = DateTimeOffset.FromUnixTimeSeconds(epoch); } catch (ArgumentOutOfRangeException) { return L.T("重置时间未提供"); }
            var delta = reset - DateTimeOffset.UtcNow;
            if (delta <= TimeSpan.Zero) return L.T("已到重置时间 · 等待刷新");
            if (L.IsEnglish) return delta.TotalDays >= 1 ? $"Resets in {(int)delta.TotalDays}d {delta.Hours}h" : delta.TotalHours >= 1 ? $"Resets in {(int)delta.TotalHours}h {delta.Minutes}m" : $"Resets in {Math.Max(1, (int)delta.TotalMinutes)}m";
            var span = delta.TotalDays >= 1 ? $"{(int)delta.TotalDays}天 {delta.Hours}小时" : delta.TotalHours >= 1 ? $"{(int)delta.TotalHours}小时 {delta.Minutes}分" : $"{Math.Max(1, (int)delta.TotalMinutes)}分钟";
            return $"{span}后重置";
        }
    }
    public string ResetTooltip => window.ApiCredit is { } api
        ? api.NextExpiry is { } date && api.ExpiringUsd is { } amount
            ? L.F("{0:yyyy-MM-dd} 有 US${1:0.00} 到期", "US${1:0.00} expires {0:yyyy-MM-dd}", date, amount) : ResetText
        : LocalResetAt?.ToString("yyyy-MM-dd HH:mm zzz") ?? L.T("以服务端返回时间为准");
    internal DateTimeOffset? ScheduledResetAt => window.ResetsAt is >= 0 and < 253402300799 and { } epoch
        ? DateTimeOffset.FromUnixTimeSeconds(epoch) : null;
    private DateTimeOffset? LocalResetAt => ScheduledResetAt?.ToLocalTime();
    public string FlyoutResetTime
    {
        get
        {
            var now = DateTimeOffset.Now;
            if (LocalResetAt is not { } reset || reset <= now) return ResetText;
            return L.F("{0} 重置", "Resets {0}", reset.ToString(reset.Year == now.Year ? "MM-dd HH:mm" : "yyyy-MM-dd HH:mm"));
        }
    }
    public string CompactResetText
    {
        get
        {
            if (window.ApiCredit is { } api) return api.NextExpiry is { } date ? date.ToString("MM-dd", CultureInfo.InvariantCulture) : "—";
            return ScheduledResetAt is { } reset ? CompactCountdown(reset - DateTimeOffset.UtcNow) : "—";
        }
    }
    internal static string CompactCountdown(TimeSpan span) => span <= TimeSpan.Zero ? "0m"
        : span.TotalDays >= 1 ? $"{(int)span.TotalDays}d{span.Hours}h"
        : span.TotalHours >= 1 ? $"{(int)span.TotalHours}h{span.Minutes}m"
        : $"{Math.Max(1, (int)span.TotalMinutes)}m";
    public void UpdateClock() { Raise(nameof(ResetText)); Raise(nameof(CompactResetText)); Raise(nameof(FlyoutResetTime)); }
}
public sealed class BucketViewModel(QuotaBucket bucket, string? displayName = null, IReadOnlyDictionary<QuotaWindow, QuotaPaceReading>? quotaPace = null,
    decimal? apiCycleAllowanceUsd = null)
{
    public string Name => displayName ?? (bucket.Name.Equals("codex", StringComparison.OrdinalIgnoreCase) ? "CODEX" : bucket.Name);
    public ObservableCollection<WindowViewModel> Windows { get; } = new(bucket.Windows.Select(x => new WindowViewModel(x,
        quotaPace?.TryGetValue(x, out var rate) == true ? rate : null, apiCycleAllowanceUsd)));
    public bool NoWindows => Windows.Count == 0;
    public bool HasCredits => bucket.UnlimitedCredits || bucket.CreditBalance is not null;
    public string Credits => bucket.UnlimitedCredits ? L.T("额外额度：不限量") : L.T("额外额度余额：") + bucket.CreditBalance;
    public void UpdateClock() { foreach (var window in Windows) window.UpdateClock(); }
}
public sealed class AccountViewModel(AccountRecord record) : Observable
{
    public AccountRecord Record { get; } = record;
    public UsageSnapshot? Snapshot { get; private set; }
    internal bool HasTransientApiError { get; private set; }
    internal DateTimeOffset? ApiRetryAt { get; set; }
    internal UsageSnapshot? DisplaySnapshot => Record.IsApi && (Snapshot?.AccountId != Record.ApiOrganizationId
        || HasError && !HasTransientApiError) ? null : Snapshot;
    internal string? ApiCacheLabel
    {
        get
        {
            if (!Record.IsApi || DisplaySnapshot is not { } snapshot || !(HasTransientApiError || IsCached)) return null;
            var local = snapshot.FetchedAt.ToLocalTime();
            var stamp = local.ToString(local.Date == DateTime.Today ? "HH:mm" : "MM-dd", CultureInfo.InvariantCulture);
            return L.F("缓存 {0}", "Cached {0}", stamp);
        }
    }
    public string Name => privacy && Record.Name.Contains('@') ? MaskEmail(Record.Name) : Record.Name;
    public static string MaskEmail(string name)
    {
        var separator = name.IndexOf('@');
        return separator > 0 ? StringInfo.GetNextTextElement(name) + "•••" + name[separator..] : name;
    }
    public bool Managed => !Record.IsCurrent && !Record.IsApi;
    public string ResetCardSummary
    {
        get
        {
            if (Record.IsApi) return Buckets.SelectMany(bucket => bucket.Windows).FirstOrDefault()?.ResetTooltip ?? L.F("暂无赠送额度数据", "No promotional credit reading yet");
            if (Snapshot?.ResetCreditAvailableCount is not { } count) return L.T("重置卡信息未提供");
            if (count == 0) return L.T("暂无可用重置卡");
            var next = Snapshot.ResetCredits.Where(credit => credit.ExpiryKnown && credit.ExpiresAt is not null).OrderBy(credit => credit.ExpiresAt).FirstOrDefault();
            if (next?.ExpiresAt is { } expiry) return L.F("重置卡 {0} 张 · 最早 {1:MM-dd HH:mm} 到期", "{0} reset cards · earliest expiry {1:MMM d HH:mm}", count, DateTimeOffset.FromUnixTimeSeconds(expiry).ToLocalTime());
            if (Snapshot.ResetCreditDetailsKnown && Snapshot.ResetCredits.Count >= count && Snapshot.ResetCredits.All(credit => credit.ExpiryKnown && credit.ExpiresAt is null)) return L.F("重置卡 {0} 张 · 不过期", "{0} reset cards · no expiry", count);
            return L.F("重置卡 {0} 张 · 到期明细暂不可用", "{0} reset cards · expiry details unavailable", count);
        }
    }
    public string Initial => Name.Length > 0 ? StringInfo.GetNextTextElement(Name).ToUpperInvariant() : "C";
    private bool privacy = true, compact, refreshing, loadedFromCache, syncTimedOut;
    private string? error;
    private QuotaPaceHistory? quotaPaceHistory;
    private IReadOnlyDictionary<QuotaWindow, QuotaPaceReading>? quotaPace;
    public bool Privacy { set { privacy = value; Raise(nameof(Name)); Raise(nameof(Identity)); } }
    public bool Compact { set { compact = value; Raise(nameof(ShowDetails)); Raise(nameof(ShowCompact)); } }
    public bool ShowDetails => !compact;
    public bool ShowCompact => compact;
    public bool IsCached => loadedFromCache;
    private bool awaitingRestart;
    internal bool AwaitingRestart
    {
        get => awaitingRestart;
        set { awaitingRestart = value; Raise(nameof(Status)); }
    }
    public string Identity
    {
        get
        {
            if (Record.IsApi) return L.F("OpenAI Platform 组织 · {0}", "OpenAI Platform organization · {0}",
                privacy ? MaskEmail(Record.ApiOrganizationName ?? Record.Name) : Record.ApiOrganizationName ?? Record.Name);
            if (Record.IsCurrent && (IsCached || HasError) && Snapshot is not null)
                return privacy || string.IsNullOrEmpty(Snapshot.Email) ? L.T("上次读取账号 · 当前登录未验证") : L.F("上次账号 {0} · 当前登录未验证", "Previous account {0} · current sign-in unverified", Snapshot.Email);
            if (Record.IsCurrent) return privacy ? L.T("跟随本机 Codex 登录") : Snapshot?.Email ?? Record.Email ?? L.T("跟随本机 Codex 登录");
            return privacy ? L.T("独立登录 · 邮箱已隐藏") : Snapshot?.Email ?? Record.Email ?? L.T("独立登录账号");
        }
    }
    internal string? SupplementalIdentity => Record.IsApi
        ? Record.ApiOrganizationName is { } organization ? privacy ? MaskEmail(organization) : organization : null
        : Record.IsCurrent && IsCached && !HasError && Snapshot is not null ? Identity
        : privacy ? null : Snapshot?.Email ?? Record.Email;
    public string Plan
    {
        get
        {
            if (Record.IsApi) return "API";
            var plan = Snapshot?.Buckets.Select(x => x.Plan).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim().ToLowerInvariant();
            if (plan is null or "unknown") return "—";
            if (plan is "prolite" or "pro100") return "Pro100";
            if (plan is "pro" or "pro200") return "Pro200";
            if (plan is "promax" or "pro500") return "Pro500";
            if (plan.Contains("business", StringComparison.OrdinalIgnoreCase) || plan == "team") return "BUSINESS";
            if (plan.Contains("enterprise", StringComparison.OrdinalIgnoreCase) || plan == "ent26") return "ENTERPRISE";
            return plan.ToUpperInvariant().Replace('_', ' ');
        }
    }
    public bool IsRefreshing { get => refreshing; set { refreshing = value; Raise(); Raise(nameof(Status)); Raise(nameof(StatusColor)); } }
    public string StatusColor => IsRefreshing ? ThemeService.AccentColor : HasErrorAccent ? ThemeService.DangerColor : ThemeService.SecondaryColor;
    public string Status => ApiCacheLabel ?? (IsRefreshing ? L.T("更新中")
        : syncTimedOut ? L.T(Snapshot is null || Record.IsApi ? "同步超时" : "已过期")
        : HasError ? L.T("需处理")
        : Snapshot is null ? L.T("等待更新")
        : loadedFromCache || (DateTimeOffset.UtcNow - Snapshot.FetchedAt).TotalMinutes > 15 ? L.T("缓存") : L.T("已同步"));
    public bool HasError => error is not null;
    internal bool IsStale => syncTimedOut && Snapshot is not null;
    internal bool HasErrorAccent => HasError && (Record.IsCurrent || Record.IsApi || !syncTimedOut);
    internal string? ErrorDetail => error is null ? null : Record.IsApi ? error : L.Error(error);
    public string? Error => ErrorDetail is { } detail ? (Record.IsCurrent && Snapshot is not null ? L.T("当前登录未验证，以下为上次读取账号的额度。 ") : "") + detail : null;
    public string ActionHint => ApiCacheLabel is not null ? UpdatedTooltip
        : error is null ? L.T("已同步") : Record.IsApi ? L.F("刷新账单或重新连接 API 登录", "Refresh billing or reconnect API sign-in") : error.Contains("Codex") && error.Contains("找到") ? L.T("打开设置选择 Codex") : error.Contains("登录") || error.Contains("认证") || error.Contains("目录已丢失") ? L.T("重新登录以恢复认证") : error.Contains("网络") || error.Contains("连接") || error.Contains("超时") ? L.T("检查网络后刷新") : L.T("刷新或重新登录");
    public bool NoSnapshot => DisplaySnapshot is not { Buckets.Count: > 0 };
    public bool Blocked => Snapshot?.OrdinaryUsageAllowed == false;
    public ObservableCollection<BucketViewModel> Buckets { get; } = [];
    public WindowViewModel? FocusWindow => Buckets.SelectMany(bucket => bucket.Windows).MinBy(window => window.Remaining);
    public string Updated
    {
        get
        {
            if (Snapshot is null) return L.T("尚无额度数据");
            var local = Snapshot.FetchedAt.ToLocalTime(); var now = DateTimeOffset.Now;
            var format = local.Year != now.Year ? "yyyy-MM-dd HH:mm" : local.Date != now.Date ? "MM-dd HH:mm" : "HH:mm";
            return L.T("更新于 ") + local.ToString(format) + (error is not null ? L.T(" · 显示上次数据") : loadedFromCache ? L.T(" · 缓存") : "");
        }
    }
    public string UpdatedTooltip => Snapshot is null ? L.T("尚无成功读取记录") : L.F("最后成功读取 {0:yyyy-MM-dd HH:mm:ss zzz}", "Last successful update {0:yyyy-MM-dd HH:mm:ss zzz}", Snapshot.FetchedAt.ToLocalTime());
    public bool WeeklyTimerPending { get; private set; }
    public void SetSnapshot(UsageSnapshot snapshot, bool fromCache = false, bool weeklyTimerPending = false)
    {
        if (Record.IsCurrent && !fromCache) quotaPace = (quotaPaceHistory ??= new()).Observe(snapshot);
        else ClearQuotaPace();
        WeeklyTimerPending = weeklyTimerPending;
        Snapshot = snapshot;
        loadedFromCache = fromCache;
        error = null; syncTimedOut = HasTransientApiError = false; ApiRetryAt = null;
        if (!string.IsNullOrWhiteSpace(snapshot.Email)) Record.Email = snapshot.Email;
        RefreshDerived();
    }
    private void ClearQuotaPace() { quotaPaceHistory = null; quotaPace = null; }
    public void SetError(string message, bool timedOut = false, bool transient = false)
    {
        // A timeout cannot establish that a sign-in, organization or billing issue was resolved.
        if (Record.IsApi && HasError && !HasTransientApiError && (timedOut || transient)) return;
        WeeklyTimerPending = false; error = message; syncTimedOut = timedOut;
        HasTransientApiError = Record.IsApi && (timedOut || transient);
        ApiRetryAt = null;
        ClearQuotaPace(); RefreshDerived();
    }
    public void ClearSnapshot() { WeeklyTimerPending = false; Snapshot = null; loadedFromCache = false; error = null; syncTimedOut = HasTransientApiError = false; ApiRetryAt = null; ClearQuotaPace(); RefreshDerived(); }
    internal BucketViewModel BuildBucket(QuotaBucket bucket, string? displayName = null) => new(bucket, displayName, quotaPace, Record.ApiCycleAllowanceUsd);
    public void Rename(string name) { Record.Name = AccountStore.CleanName(name); Raise(nameof(Name)); Raise(nameof(Initial)); }
    public void RefreshDerived()
    {
        Buckets.Clear(); if (DisplaySnapshot is { } display) foreach (var b in display.Buckets) Buckets.Add(BuildBucket(b));
        foreach (var name in new[] { nameof(Identity), nameof(Plan), nameof(Status), nameof(StatusColor), nameof(HasError), nameof(Error), nameof(NoSnapshot), nameof(Blocked), nameof(Updated), nameof(UpdatedTooltip), nameof(ActionHint), nameof(ResetCardSummary) }) Raise(name);
    }
    public void UpdateClock() { foreach (var bucket in Buckets) bucket.UpdateClock(); Raise(nameof(Status)); Raise(nameof(Updated)); }
}
