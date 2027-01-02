# CodexQuota portable

Extract and run `CodexQuota.exe`; the .NET runtime is included. Exit older versions from their tray menus before upgrading. Keep `install-files.json` in the application folder.

Use **Settings → General → Version and updates** to check stable releases. After confirmation, the app downloads and verifies the package, restarts briefly, replaces files in place and refreshes its startup path. Accounts and settings are retained. Failed startup checks automatically restore the previous version. Automatic checks can be disabled; manual ZIP upgrades remain available.

After a healthy restart, CodexQuota removes the downloaded package, extracted staging files and older update jobs. Each installation keeps only its latest complete rollback in `%LOCALAPPDATA%\CodexQuotaUpdater\jobs`. For manual recovery, exit CodexQuota and follow the job's `RECOVERY.txt`.

Use **Settings → General → Clean up storage** to remove app logs, downloaded updates, unused temporary files, caches, and notification history. Sign-ins, settings, usage statistics, and update recovery backups stay. CodexQuota does not scan your Windows Downloads folder and skips files that are in use.

When adding an account with native sign-in, choose **Edge InPrivate** to open the sign-in page directly. In another browser, choose **Private window**, generate and copy the sign-in link, then paste it into that browser's private window.

After connecting a backup, enable **Switch accounts when quota runs out** in the guide or **Settings → Accounts**. After verifying backup quota, Codex Quota requests Quit (Ctrl+Q) and forces shutdown only if Codex is still running after 8 seconds. Once the desktop app and its app servers have exited, it switches accounts, restarts Codex and reopens the chat. If you also enable **Resume tasks after automatic switching**, the backup receives the context of running or quota-blocked desktop tasks and continues them. Tasks awaiting input or approval stay pending.

When you switch through CodexQuota, missing local project groups are filled in after Codex closes, as long as the destination already has local sidebar settings. Existing assignments take priority. Choose **Restart now** for the most reliable handoff. Turn this off in **Settings → Accounts**.

For a profile error only when switching, select **Wait for me to quit Codex** after the new login is saved. Choose whether to resume tasks and click **Start waiting**. Save your work and press **Ctrl+Q** in Codex. CodexQuota waits for the desktop and its app servers to exit and the profile files to become available before reopening Codex. It never forces a shutdown in this mode. **Stop waiting** leaves the new login saved.

While **Reopening Codex** is displayed, wait for the main window instead of launching again. A cold start can take tens of seconds. CodexQuota tries to restore a hidden or minimized main window and waits for it to be visible before opening the original chat.

**Settings → Diagnostics → Codex desktop & profile** is included in both **Start scan** and **Local checks only**. CodexQuota also watches for these issues in the background:

- **Unresponsive window**: select **View diagnostics**. Wait for the window to respond instead of launching another copy. Diagnostics lists the most recent Windows hang event for Codex in the past 24 hours separately.
- **Unreadable preferences**: select **Review repair options**. After a forced exit, quit normally and wait before reopening. Once Codex exits, CodexQuota checks the format of existing preference files and database headers. A temporary lock alone does not indicate corruption.

If the Store version of Codex shows a profile error even on a normal start, save your work and quit Codex with **Ctrl+Q**. In CodexQuota, select **Back up and rebuild** in **Diagnostics** or **Settings → Accounts → Codex profile repair**. After confirmation, CodexQuota backs up the Store and legacy browser profiles and reopens Codex. You may need to sign in to websites again. The tool leaves sign-ins and chats in `.codex` alone. To undo, quit Codex and choose **Restore last backup**. The newer browser profile is kept separately. Switching accounts never runs this repair automatically.

Dashboard banners close after five seconds. Results are saved as read in Notification Center. Select the dashboard bell to open **Notification Center**. On the compact widget and taskbar, a blue ring around the status light indicates unread notifications. Amber indicates unread warnings or errors. Hover for the count. Select the light to open Notification Center unless there are session issues, which take priority. In that case, use the context menu for notifications.

When a global reset is announced, account cards show both countdowns on one line. “≈” marks the global estimate. The taskbar strip and simplified widget count down to the earlier reset and identify it when it is global.

The taskbar strip follows the current Codex login and shows a dash until its quota is verified. For Plus accounts, the outer ring or left bar shows the five-hour quota, and the inner ring or right bar shows the weekly quota. The five-hour quota takes priority when space is limited. Open the flyout to see other Codex accounts. Scroll over the separate API section to browse API organizations.

Open **Usage statistics** from the chart icon on the dashboard or the tray menu to see working time, average working TPS, quota loss trends, and a heatmap of active hours. The app records these statistics locally starting the first time you run this version.

Connect accounts with CC Switch import or native Codex browser sign-in. Quota queries require the locally installed Codex app. Main and taskbar layouts are independent. The expanded taskbar panel follows the taskbar widget's ring or status-bar mode; click the widget to pin the panel open and again to close it. Compact mode includes a live status light with session-issue access. Double-click blank space to switch between compact and full mode. Drag the compact panel near a screen work-area edge or corner to snap, and drag away to release.

Enable optional API promotional credit monitoring in the guide’s **API credits** chapter or **Settings → Quota monitoring**. It needs the Microsoft Edge WebView2 Runtime. API organizations appear separately, without API keys or Codex account switching. Choose which panels show them under **Settings → Widgets**.

Starting with 2.3, the Windows Win+W Widgets board and its extension package are no longer supported. The taskbar widget remains supported. Old Win+W users should exit the old app and download the complete portable ZIP. Verify and back up accounts and settings before uninstalling the old package. If data is missing, keep the old package until backup and migration are complete. Keep `%LOCALAPPDATA%\CodexQuotaWidget`.

[Full English guide](https://github.com/IcebearHound/CodexQuota/blob/main/README.en.md)
