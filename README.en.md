# <img src="Quota.Desktop/Assets/brand.svg" alt="" width="36"> CodexQuota

[简体中文](README.md) · **English**

Monitor Codex account quotas, reset timers and session issues from one Windows app. Connect accounts with **one-click CC Switch import** or **native Codex sign-in**.

**[Download the latest release](https://github.com/IcebearHound/CodexQuota/releases/latest)** · [Quick start](#quick-start) · [Changelog](CHANGELOG.md)

## Recent highlights

- **[Quota trends by account](#explore-recent-usage):** Compare 5-hour and weekly quota usage across subscriptions, and see when an early reset was observed versus when the reset was originally due.
- **[Global resets and Frenzy mode](#promotional-resets-and-frenzy-mode):** Open Frenzy controls from a reset announcement, then get a separate alert when monitors observe quota recovery. If the main quota runs out, Frenzy can switch to a backup account with confirmed quota remaining and resume the original chat.
- **[Start the weekly window after quota recovers](#start-the-weekly-window-after-quota-recovers):** Turn this on to start the timer with one temporary chat after the same account’s weekly quota refills in a new window, without switching sign-ins.
- **[In-place updates and rollback](#in-place-updates):** A successful restart clears update caches and keeps just one complete rollback per installation. Skip the current update or turn automatic checks off entirely.

Screenshots use demo data.

| Compact widget (main window) | Taskbar widget and expanded panel |
| --- | --- |
| <img src="docs/images/compact-ring-en.png" alt="Complete compact ring view with quotas and reset timers for four accounts" width="252"> | <img src="docs/images/taskbar-preview-en.png" alt="Taskbar quota strip with its complete expanded four-account panel" width="380"> |

- Track short-term and weekly reset windows independently, with same-email accounts grouped together.
- Choose ring or status-bar mode separately for the compact main window and taskbar widget. The expanded taskbar panel follows the widget's layout.
- Open an affected chat, ignore one occurrence or ignore all current session issues.

| Multi-account dashboard | Session issues |
| --- | --- |
| <img src="docs/images/main-en.png" alt="Light dashboard with account quotas and reset timers" width="320"> | <img src="docs/images/session-issues-en.png" alt="Light session list with errors, interruptions and actions" width="400"><br>See chat titles, issue types and timestamps.<br>Use the arrow to open a chat or the ignore icon to dismiss an occurrence. |

## Plan until the next reset

The **quota card** at the top of the main panel shows which account to use first and how to pace usage. Below it, the pace bar sits next to the reset countdown. The center tick marks an even pace (100%). A dot to the left means a tighter budget; to the right, more room. The right edge represents 200% or more.

**Hover** for the full account name and remaining balance. **Click the card** to open **Usage statistics → Account quotas**. For each window, compare quota left (bar) against time left (tick). A bar that falls short of the tick indicates a tight budget. Below the chart, see which window resets next and how much to keep in windows that reset later.

Among accounts with quota left and a pace of at least 100%, the panel favors the earliest reset or card expiration. If all are behind, it suggests the highest pace. Suggestions never switch accounts or redeem cards.

Each window’s pace is its cumulative available percentage divided by the percentage of time left. Without expiring cards, cumulative capacity equals the current balance. For each account, the panel takes the lower pace and lower balance across the 5-hour and weekly windows, then averages accounts equally, regardless of plan price. Duplicate sign-ins for the same workspace count once. Exhausted accounts have zero actual balance and are not recommended until replenished. API credits, cached or failed readings and expired windows awaiting refresh are excluded. Partial coverage appears as a count, such as “3/4 counted”.

The main panel shows the earlier countdown: a circular arrow for a cycle reset or a globe for a **global reset**. With expiring cards, the second row compares the current balance and total capacity with cards. Hover for the suggested account and both countdowns. Each active window uses the earlier reset to estimate pace. “≈” marks an estimate. If the forecast has no time or its target has passed, pace uses the normal cycle. Refresh to confirm the actual balance.

**Expiring reset cards** count toward pace. Each active window counts one full allowance per available card expiring between now and its next reset, including the deadline. Cards with no known expiration, permanent cards and announced grants do not count. A card can affect both windows but counts only once in the total number of cards.

**Left** is the current reading. **Total with expiring cards** estimates cumulative capacity if you spend each allowance before manually resetting. For example, 30% left in a single window plus one expiring card gives up to 130% over the cycle. Resetting early forfeits the unused portion. Hover for the earliest known expiration and its account.

## Explore recent usage

Open **Settings → Usage statistics**. The chart icon and the compact panel, taskbar, and tray menus open the same tab. Pick today, 7 days or 30 days, then select a metric to chart. Hover to inspect a period; the heatmap shows which local hours were busiest.

<img src="docs/images/statistics-en.png" alt="Seven-day quota loss trend, working time, average working TPS and a weekday-by-hour activity heatmap" width="640">

- **Working time and TPS:** Parallel chats count once toward working time. TPS is the time-weighted average of the local 60-second output readings while work was running. Turning off local output rate in **Settings → Quota monitoring** stops new TPS samples.
- **Quota loss:** The 5-hour and weekly Codex windows are measured separately for the sign-in active at the time: observed percentage points lost divided by hours of comparable readings. Intervals that cross an hour are split proportionally. Resets, account changes and gaps longer than an hour are not bridged. Zero means the readings showed no loss.
- **Account quotas:** Compare the active and connected standby subscriptions side by side. Choose the 5-hour or weekly window to see each account’s last reported balance, percentage points lost in the selected period and average loss per hour. Select a row for its trend. Duplicate sign-ins for the same account and workspace are counted once.
- **Usage breakdown:** See total tokens and 5-hour and weekly quota loss by task (chat), project folder, model, or local time. Today breaks down by hour; 7 and 30 days break down by day. Hover for input, cached input, and output counts. Tokens come from local Codex logs, including archived chats, independently of the live TPS setting. The first scan shows progress. Subsequent reads, even after a restart, reuse a local index and read only new records in growing logs. The index stores hourly counts, grouping metadata and file positions, not chat titles or content.
- **Quota attribution:** The time view shows the observed percentage-point drop for the active subscription. Codex has no task-, project-, or model-level quota bill. If an hour has one identifiable local subscription group, its row shows an estimate marked “≈”; otherwise the loss stays in “Unattributed quota.” Other devices can use the same quota, and tokens are never converted into quota.
- **Reset markers:** A blue circle marks the originally scheduled natural reset; an amber diamond marks when an early reset was first observed. The table pairs the two times even if the original deadline falls outside the chart. Hover over the early reading for its observation interval. An announcement or a balance correction alone is not a reset.
- Recording continues in the tray and retains 30 local calendar days. Per-account history starts with the first version that supports it and stores no raw email or workspace ID. Earlier device totals remain available without being assigned to an account. Unsampled periods stay blank; TPS and working time remain device-wide.

<img src="docs/images/statistics-accounts-en.png" alt="Quota pace, recommended weekly reserve until the next reset, and account usage comparison" width="640">

## Act on session issues

Hover over the status light to distinguish a quota read error for the current account from a chat error. The tooltip shows why the quota could not be read. For chat errors, click the light to open the issue list. When both occur, the tooltip lists them separately.

Open the issue list from the main window, a status light or the taskbar menu. Review errors and interruptions, ignore a single occurrence or choose **Ignore all**. The list refreshes automatically, filters out archived chats, attached history snapshots and internal subagents, and clears old interruptions when work resumes. A new issue in the same chat triggers a fresh alert. Input requests, errors, interruptions and exhausted quotas appear in a compact notification window.

## Quick start

1. If the release includes a `-setup.exe`, run it. Setup defaults to `D:\Program Files\CodexQuota`. When you choose another parent folder, it appends `CodexQuota`. Alternatively, extract the entire Windows x64 portable ZIP and run `CodexQuota.exe`. Both include .NET. Usage is queried through the locally installed Codex app.
2. Open the guide from the installer’s finish page. Connect accounts, place the taskbar widget, and choose whether Codex Quota should start in the tray when you sign in to Windows.
3. Reopen the guide from **Settings → General → Guide and manual**. You can switch chapters freely.

### CC Switch import and native sign-in

- Choose **Import from CC Switch** to scan existing local Codex accounts, then confirm to sync credentials and account names.
- Choose **Sign in with Codex** to authenticate through the official browser page. Added accounts use separate credential directories, and you can repeat the flow to connect more accounts.

After sign-in, the app uses your Codex username or, if unavailable, your email address. Hover over the name and click the pencil, or choose **⋯ → Rename account**. Your custom name is kept when you sign in again.

<img src="docs/images/guide-accounts-en.png" alt="First-run accounts guide with CC Switch import, native sign-in, and the automatic switch toggle" width="560">

### Switch accounts when quota runs out

After connecting a backup, enable **Switch accounts when quota runs out** under **Connect accounts** in the guide or **Settings → Accounts**. It is off by default. Once Codex Quota verifies that the active account is out of quota and a backup has quota, it asks the desktop app to quit. If it is still running after 8 seconds, Codex Quota forces it to quit, switches accounts, restarts the app and reopens the chat. It leaves the login unchanged if no backup has quota or only the CLI is running.

To continue work automatically, also enable **Resume tasks after automatic switching** (off by default). The backup receives the context of running and recently quota-blocked desktop tasks. Codex Quota restores goals or uses queued messages first. Only chats with neither get one “继续” (Continue) message. Tasks awaiting input or approval stay pending. With this option off, resume work manually in the reopened chat.

If the desktop app still cannot quit, Codex Quota keeps the original login, tries to show the window again and retries on later refreshes. It warns only once for consecutive failures with the same cause on the same account. The warning clears when the switch succeeds or quota recovers.

### Start the weekly window after quota recovers

Enable **Start the weekly window after quota recovers** under **Settings → Accounts** or **Settings → Quota monitoring**. Both pages control the same setting, which is off by default. When live readings confirm that the same account's weekly window has renewed and its quota is full, Codex Quota sends `回我"1"` once in a temporary chat on that account. This uses a small amount of quota without switching your sign-in or using any existing chat. A single full-quota reading, a new banked reset card, or a five-hour refresh cannot trigger it.

A reset can happen while the app is closed. If two live readings at least 10 seconds apart show a full week and the deadline moves forward with the clock, the panel shows **Week not started** in amber. A fixed deadline that also displays `6d23h` does not trigger this reminder.

Enable **Switch accounts to start idle weeks** on either page to handle one such account per refresh. This is off by default. If the account is already active, the app sends `回我"1"` once in a temporary chat. Otherwise it waits for Codex to be idle, switches accounts and restarts the desktop app if running before sending. This uses a small amount of quota, keeps the new sign-in and refreshes the reading. If another automation has already handled that week, the app skips the switch and prompt.

The same section has a separate **Refresh quota after a scheduled reset** switch, off by default. When live readings cross the scheduled reset of a used 5-hour or weekly window, Codex Quota sends one short prompt in a temporary chat and then reads that account’s quota again, even if the service still shows the expired window. If another window is still exhausted, it waits until quota is available. A reset that qualifies for both switches sends only one prompt.

### Promotional resets and frenzy mode

On the compact widget, taskbar and flyout, **the center of the light shows Codex status and the outer ring marks unread notifications**. A blue ring means regular notices, amber means a warning or error, and no ring means you’re caught up. Hover for status and the unread count. Click to open **Notification Center**. If a session needs attention, clicking opens the issue list first. You can still reach Notification Center from the widget’s context menu, the dashboard bell or the tray menu.

The center shows live local Codex status and public announcements from [codex-reset.com](https://codex-reset.com/) in the Windows local timezone. It retains the latest 200 notifications on this device and lets you filter unread notices, mark them as read, or clear history.

Click the **Codex Quota** title in the dashboard or taskbar flyout to open the Frenzy controls. The title turns red and shows a flame while Frenzy is active. Use the monitor icon at the top right of the flyout to open the dashboard instead.

While a global reset announcement is current and Frenzy is off, choose **Enable frenzy mode** from the alert or its Notification Center entry to select participating accounts. A separate alert appears when monitored accounts regain quota. Resets may roll out in batches, so check your own quota readings.

Open **Notification settings** from the center. **Global reset announcements and arrivals** controls both alerts. Banked reset and reset-card expiry alerts have separate controls. Muting alerts does not hide the current announcement, and clearing history does not change alert preferences.

When a global reset is announced, the taskbar flyout shows both countdowns on one line. “≈” marks the global estimate. The taskbar strip and simplified widget count down to the earlier reset and identify a global reset with a globe or a “Global” label.

Click a notification or any history row to open the related account quota, reset, Codex chat, or settings and mark the notification as read. If the original destination is unavailable, you can still read the saved alert.

Windows delivers low-quota, API grant and expiry, and reset-card expiry alerts. Click a new Windows notification to view the relevant account directly. If Windows suppresses banners, the history is still available in Notification Center.

Under **Settings → Frenzy mode**, choose **Enable frenzy mode** and select your connected accounts. The **Frenzy mode** guide chapter explains how it works and links to the same settings. A banked reset requires redemption in Codex and does not refill quota by itself. Frenzy shows a red warning if there is only a banked reset or no public announcement.

- Frenzy switches among the accounts you select, independently of the **Switch accounts when quota runs out** setting.
- When the active account resets, Frenzy switches to a selected account still awaiting its reset, preferring one with quota, and continues the original chat. If only exhausted accounts remain, it switches and waits without starting a turn. A backup resetting first does not interrupt the current task. A pending approval or another working chat defers the switch.
- When the main quota runs out and a selected backup has verified quota, Frenzy captures all running or quota-blocked local desktop chats, then asks Codex to quit. It force-closes Codex after eight seconds if needed. Without a usable backup, no restart occurs.
- To pick a different account yourself, select **Resume tasks after restart** in the switch dialog, then click **Restart and resume**. If Frenzy is on and you choose a selected account still awaiting its reset, resumption is selected by default and Frenzy stays on after the restart.
- **Restart and resume** and **Frenzy** restore goals or use existing queued input without adding a message. Only ordinary chats with neither a goal nor queued input receive one “继续” (“Continue”) message. Wake retries never resend it.
- Goals that were active or quota-limited before the switch resume with their original objective, budget, and usage. Manually paused work, chats awaiting input or approval, and independent CLI sessions are left alone. A notification lists any chats whose continuation could not be confirmed.
- Connect a saved login for the starting account to keep verifying its quota after switching away; select that login only if Frenzy should use it for work again.
- The public estimate is not the delivery time. Frenzy verifies each account from live quota readings and checks recent readings if the public confirmation arrives late. An account that was unused before and after the confirmed rollout can also be verified. Accounts without enough evidence stay in rotation.
- When the tracked turn finishes, Frenzy notifies you immediately. The status light flashes red for completion only when all observed local tasks are complete. An interrupted tracked turn still triggers an immediate notification and flashing red light. If continuation needs approval or user input, open the original chat to continue.
- **Pause work after all accounts reset** and **Turn frenzy off after all accounts reset** are independent and both default on. Once the starting account and every selected account have reset, Frenzy interrupts its continuation and quits Codex to stop all desktop tasks. If the desktop does not exit or an independent CLI remains, a notification asks you to pause remaining work. Upgrades keep saved preferences.
- **Reset and frenzy alerts: pop-up and sound**, under **Notifications**, is off by default. The bottom-right notification still appears; enabling the option adds a pop-up and chime.

### Keep local project groups when switching accounts

When you switch manually or automatically through CodexQuota, it fills in missing local project groups for the destination after the Codex desktop app closes. Existing assignments take priority. Chats, remote projects, and ChatGPT cloud projects are not copied. This option is on by default under **Settings → Accounts**.

Choose **Restart now** to apply the groups before the destination opens. If you choose **Restart later**, leave CodexQuota running and let Codex exit completely before reopening it. The destination needs an existing local sidebar setup. Switching directly in Codex or CC Switch does not trigger this feature.

### Track OpenAI API promotional credits

Enable **Monitor API promotional credits** in the guide’s **API credits** chapter or under **Settings → Quota monitoring**. It is off by default. Choose **Connect API account** and sign in to OpenAI Platform. The app reads billing for the selected organization and returns to the quota panel automatically. Each organization appears once as `API · account name` and is never used for Codex account switching. No API key or payment details are needed. Sign-ins stay in local Microsoft Edge WebView2 profiles.

- Read the promotional USD balance and next expiry date from [OpenAI Platform Billing overview](https://platform.openai.com/settings/organization/billing/overview). If the page shows only a date, the app doesn’t infer a time. If it doesn’t show a separate promotional balance, a mixed or wallet balance is not counted.
- The verified balance appears as soon as the billing overview confirms the organization, without waiting for grant details. On a timeout or temporary page load failure, the last verified balance for that organization stays visible with a “Cached” label and timestamp. The app retries once after about a minute, or sooner if the network or proxy changes.
- The status light turns red on a sync failure. Cached readings never trigger quota alerts. A dash appears if there is no previous reading, sign-in is required or the organization does not match. The next successful sync restores the latest balance and expiry.
- If you see **Cloudflare verification required**, open that API account’s **⋯ → Reconnect API sign-in** and complete verification in the window that opens. The app then checks the organization and reads the balance automatically.
- Open the API account’s **⋯ → Full-cycle API allowance** to set the 100% mark (for example, US$100 for Pro100). The displayed balance still comes from billing, and a prorated first grant is not counted as spending.
- Low-balance, exhaustion and new-grant alerts use the quota settings. Disable API expiry alerts separately under **Settings → Notifications**. A low-balance percentage requires a confirmed original grant amount. Disabling monitoring stops checks and alerts but keeps your connections.
- Under **Settings → Widgets → Show API credits**, choose whether the full main panel, simplified widget, taskbar strip and taskbar flyout each show API credits. The strip shows the API balance and expiry beside Codex when space allows. Scroll over the API section to change only the displayed API account. In tight layouts, the flyout still shows API credits if enabled.

### Quota and status walkthrough

The quota example switches between remaining and used quota and explains independent reset windows. Select a status example to explore working, completed, waiting for input, low quota, exhausted, error, interrupted and offline signals.

After a network or Windows system proxy change, accounts that are not synced retry without waiting for the next scheduled refresh. A timeout marks previously read quota as **Stale**. Other failures show **Action needed** with the reason. Stale quota for an inactive account does not turn the status light red.

If Codex cannot connect or a workspace will not open, open **Diagnostics** from the tray menu or its own tab in **Settings**:

<img src="docs/images/diagnostics-en.png" alt="Diagnostics in Settings with the scan checklist, findings, and automatic repair action" width="640">

- **Start scan**: Check the network, system settings, Codex runtime, account, and local workspaces. Each check shows its status and any issues as the scan runs. Open **Full scan report** for details.
- **Repair automatically**: Retry transient failures, test an automatic route when an explicit proxy setting fails, or find a working executable when the saved one is stale. Changes must pass verification before they are saved and can be undone in the same window. Windows proxy, hosts, and environment settings are not edited.
- **Refresh IPv6 address**: If an unreachable proxy resolves only to IPv6 and the machine has no usable source address, the scan lists it separately. When one DHCPv6 adapter can be identified, confirm to run `ipconfig /release6` and `ipconfig /renew6` on that adapter only (administrator approval may be required and connections may briefly drop). CodexQuota then retests the proxy and shows the IPv6 lines from `ipconfig /all`. If the network does not assign IPv6 addresses, check the router or use an IPv4-capable proxy.
- **Relink folder**: Choose the new location of a moved project. If Codex App Server exposes one matching single-folder project and the new folder passes the configuration check, CodexQuota updates the registration and reads it back. Save your work and quit Codex Desktop first. If there is no match, add the new folder in Codex. This does not move files or change existing chats' working directories.
- **Local checks only**: Inspect manual proxy, PAC, auto-detect, WinHTTP, hosts mappings, and the names of network variables in the process, user, system and `CODEX_HOME/.env` scopes without going online. To test a draft Direct, HTTP, HTTPS, or SOCKS5 route, open **Scan settings**.

If Codex keeps reconnecting before falling back to HTTPS, or Remote Control cannot connect, open **Settings → Proxy & TUN**. The page detects the current Windows proxy and local ports on common proxy clients. If several are detected, choose one. You can also enter a credential-free HTTP, HTTPS, or SOCKS5 endpoint and choose the client to launch. Clients with only a proprietary interface need to expose a standard proxy port first.

Choose **Start TUN**. CodexQuota checks the proxy, downloads and verifies the official sing-box build if needed, then requests Windows administrator approval. The tunnel forwards matching Codex and ChatGPT TCP traffic without changing Windows proxy settings. Stop other TUN/VPN sessions first. To stop this tunnel, press **Ctrl+C** in the sing-box console.

Enable **Launch Codex through TUN by default** to use **Codex (TUN)**. The shortcut starts the selected proxy client, waits for the tunnel, then opens Microsoft Store Codex. Editable Codex shortcuts for the current user are backed up and replaced. Turn the option off to restore them. Replace Windows-managed Store app pins by pinning **Codex (TUN)** yourself. If CodexQuota starts with Windows, it will also try to prepare TUN in the background.

Two rates appear beside the status heartbeat by default. Turn either off in the guide’s **Quota monitoring** chapter or **Settings → Quota monitoring**:

- **Local output rate (TPS)**: The dashboard shows the average output tokens per second logged by local Codex sessions over the last 60 seconds. Logs update in batches, so this is not live generation speed.
- **Quota consumption rate**: Averages the signed-in local account’s most constrained quota window over the last hour using existing refreshes. Until an hour has been sampled, it uses the available interval; hover to see its length. `2.00/h` means two percentage points consumed per hour on average. Very small positive rates are shown per day. Codex reports whole percentages, so “No change” means the reported value stayed the same. A dash appears after a reset or when there is insufficient data.

The dashboard and compact widget show rates in their headers. The pinned widget also shows them when there is room; the flyout omits both. Browsing another account does not change the active account’s rate.

<details>
<summary>View the quota and status guide</summary>

<img src="docs/images/guide-quota-en.png" alt="Light quota guide" width="500">

<img src="docs/images/guide-status-en.png" alt="Light status-light guide" width="500">

</details>

## Taskbar and compact views

Click the taskbar widget once to pin its account panel open and again to close it. Hover for a temporary preview. Its context menu changes the layout of both the widget and the expanded panel without changing the main window. See the [ring panel](docs/images/taskbar-ring-panel-en.png) or the [single-column status-bar panel](docs/images/taskbar-preview-en.png).

The strip shows the quota for the current Codex login, or a dash until verified. Scroll over the API section to browse organizations.

For **Plus accounts**, the outer ring and center percentage show the 5-hour quota. The inner ring shows the weekly quota. In bar mode, the 5-hour bar is on the left and the weekly bar on the right. Both fill from the bottom. When space is tight, the strip keeps the 5-hour reading. Open the flyout to see both.

<img src="docs/images/plus-taskbar-rings-en.png" alt="Nested Plus rings with the 5-hour quota of 72% in the center" width="182"> &nbsp; <img src="docs/images/plus-taskbar-bars-en.png" alt="Paired Plus bars showing 72% for 5 hours and 35% for the week" width="210">

Turn on **Show overall quota pace** under **Settings → Widgets → Taskbar widget** (off by default) to add a vertical gauge to the right of the account quota. The center tick marks an even pace (100%), and the top represents 200% or more. Hover for the recommended account and remaining balance.

<img src="docs/images/taskbar-bar-en.png" alt="Current account quota on the left and overall pace with a midpoint tick on the right" width="218">

The flyout always shows the recommendation and reset countdown. Click the card to compare balances and reset times under **Usage statistics → Account quotas**. A recommendation never switches accounts.

Compact mode shows account names, quotas, reset timers and a live status light that opens session issues. Double-click blank space to switch between compact and full mode; buttons, account text and the light do not trigger this shortcut. Esc and the context menu also restore the full interface. Drag near a screen’s work-area edge or corner to snap the compact panel without covering the taskbar; drag away to release.

To keep the compact widget above other windows, turn on **Settings → Appearance → Main panel → Keep compact widget on top**. It’s off by default and applies only in compact mode when **Window mode** is set to **Normal**. Settings and the full main panel never stay on top.

| Compact ring | Compact status bar |
| --- | --- |
| <img src="docs/images/compact-ring-en.png" alt="Light compact ring" width="176"> | <img src="docs/images/compact-bar-en.png" alt="Light compact status bar" width="176"> |

## Make it fit your desktop

**Black & White** is now the default palette and appears first. It follows Windows light and dark mode. Mint, Ocean, Violet and Amber are also available, along with manual light/dark controls. Upgrades preserve your selected palette.

| Black & White · Light | Black & White · Dark |
| --- | --- |
| <img src="docs/images/mono-light.png" alt="Black & White palette in light mode" width="252"> | <img src="docs/images/mono-dark.png" alt="Black & White palette in dark mode" width="252"> |

Liquid glass uses native blur and a neutral frost to soften background colors and keep text readable. It appears on first open without another click. Solid colors are used when the system backdrop is unavailable or the window is embedded in the desktop.

<img src="docs/images/glass-light.png" alt="Light liquid glass on the main window and taskbar flyout softens the demo background" width="760">

<details>
<summary>Appearance, startup and other options</summary>

<img src="docs/images/settings-en.png" alt="Light palette and panel-material settings" width="340">

Enable **Start with Windows** in **Settings → General → Window behavior** to launch straight into the tray at Windows sign-in without opening the main window. Quota and reset-credit alerts, Chinese and English, account renaming and privacy display are supported.

<img src="docs/images/startup-en.png" alt="Light startup setting" width="340">

<img src="docs/images/taskbar-menu-en.png" alt="Light taskbar context menu" width="176">

</details>

## In-place updates

The first time you open Codex Quota each day, it checks for a stable release in the background. When an update is available, the popup shows what’s new and offers **Download and update**, **Skip this update**, and **Never remind me**. Skipping applies only to that version. Before turning off automatic checks, **Never remind me** warns that you could miss bug fixes and critical security updates and asks you to confirm. You can still check manually or turn reminders back on in **Settings → General → Version and updates**.

After verifying the GitHub-provided SHA-256 digest, the app restarts briefly, replaces files in its original folder and refreshes the existing startup path. Once the new version passes its startup check, it clears the downloaded ZIP, staging files and idle .NET extraction caches, keeping just the latest complete rollback per installation. If startup fails, it restores the previous version automatically. Accounts and settings stay in place.

<img src="docs/images/updates-en.png" alt="Version and update settings with automatic and manual checks" width="460">

Self-updating starts with the **complete 2.3 portable ZIP**. Users of 2.2 or old Win+W packages need to download this version once. See [update architecture and recovery](docs/updates.md#english).

## Data and upgrades

Accounts and settings are stored in `%LOCALAPPDATA%\CodexQuotaWidget`. Codex usage is queried through the local Codex app-server; API promotional credits use separate WebView2 sign-ins. Exit the previous version before starting an upgrade.

**Starting with 2.3, Windows Win+W Widgets board support and its extension package are discontinued. The taskbar widget remains supported.** First verify and back up your accounts and settings in the portable build, then remove the old package from Windows Installed apps. If data is missing, keep the old package until backup and migration are complete. Keep the data directory above.

<details>
<summary>Build and verification</summary>

Requires Windows and the .NET 10 SDK. `global.json` specifies SDK 10.0.100 and allows newer feature bands.

```powershell
dotnet build Quota.Desktop -c Release
dotnet run --project Quota.Tests -c Release
dotnet run --project Quota.Presentation.Tests -c Release
```

UI regression checks require an interactive Windows desktop and an isolated data directory.

```powershell
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('CodexQuota-' + [guid]::NewGuid().ToString('N'))
dotnet run --project Quota.Presentation.Tests -c Release -- --guide-smoke --demo --guide --data-dir $fixture
```

Publish a self-contained single-file build.

```powershell
./Publish-Release.ps1 -OutputDirectory artifacts/release
```

The release script packages the self-contained single-file app, licenses and `install-files.json` for future in-place updates. The updater reuses the app executable instead of shipping another .NET runtime.

With Inno Setup 6.7.3 or newer, pass `-InstallerCompiler` and the path to `ISCC.exe` to also build the installer from the same files.

</details>

## License

[MIT License](LICENSE). The Lucide license is in [Assets/lucide/LICENSE](Quota.Desktop/Assets/lucide/LICENSE). Portable builds include .NET runtime licenses and third-party notices.
