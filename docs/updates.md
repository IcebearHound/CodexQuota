# 原地自更新与恢复

## 使用

每天首次打开时在后台检查固定 GitHub 仓库 `IcebearHound/CodexQuota` 的较新正式版。若已是最新版（包括通过备用清单确认），只更新设置中的状态，不弹窗。托盘后台启动也会检查，发现新版时等到应用窗口打开再提示。弹窗上方显示版本、更新摘要和下载大小，下方有三个选项：

- **下载并更新**：开始下载，下载期间可取消；校验通过后应用会重启完成更新。
- **跳过本次更新**：不再自动提醒这个版本，新版本仍会提醒。
- **永不提醒**：先提示可能错过功能修复和关键安全更新，确认后关闭自动检查。

在「设置 → 通用 → 版本与更新」仍可手动检查和更新，也可重新开启自动检查。

确认更新后，如果 Windows 拒绝读写安装文件，应用会直接请求 Windows UAC 授权。取消授权不会退出当前应用；可以从更新弹窗或「设置 → 通用 → 版本与更新」选择「以管理员身份重试」。重试复用与该版本匹配且完整的已校验更新包；也可以选择「打开 GitHub 下载页」手动升级。

自更新从 2.3 完整便携版开始支持。2.2 及旧 Win+W 包没有自更新入口，应手动下载当前正式版的完整便携包。2.3 起不再支持 Windows 内置小组件，更新不再进行 Appx/COM 扩展注册；任务栏小组件继续支持。

GitHub API 限流时，更新器改从同一正式版的 `CodexQuota-update.json` 附件读取版本和校验信息。自动检查通过备用清单发现新版时，仍显示同样的更新弹窗；若附件没有更新摘要，可点击弹窗中的 GitHub 链接查看完整说明。手动检查遇到限流时，弹窗会提供「前往 GitHub」入口；备用清单确认有新版时，也可在「版本与更新」中安装。

正常打开主程序时，已启用的默认配置开机启动项会迁移为当前用户的登录任务，绕过传统启动项的排队。已禁用的启动项保持关闭。显式使用自定义数据目录的旧启动项，可从对应配置的设置中重新启用以迁移。

## 更新过程

1. 从 GitHub Releases API 获取版本、固定名称的 Windows x64 ZIP、大小及 SHA-256 摘要。API 限流时，也可从同一正式版的静态更新附件获取。HTTPS 下载只允许 GitHub 及其资产域名跳转，按流写盘并校验摘要。
2. 校验安装清单与归档内容，拒绝路径穿越、链接、重复路径及账号、配置等非程序文件。只接受自包含单 EXE 与许可、说明文件；清单版本必须一致，实际 EXE 版本也必须匹配。
3. 把**当前程序自身**复制到独立更新目录作为 `Updater.exe`，不在发布包中增加另一套运行时。后台额度刷新不阻止交接；账号连接、切换或狂暴模式接管的续跑仍受保护。更新器检查目录及写权限，通过握手后主程序才退出。
4. 更新器等待旧进程完全退出并释放句柄。先保存完整备份与恢复清单，再使用临时文件和同目录重命名替换受管理文件；只移除旧清单声明、而新版不再包含的文件。
5. 启动新程序，等待界面加载确认，并检查两秒内未退出。失败时关闭此次启动的候选进程、恢复旧文件并重新启动旧版。维护租约阻止更新过程中误开旧程序，过期租约不会阻挡启动。
6. 新版通过启动检查且回滚备份完整后，删除下载 ZIP、解压暂存和该安装目录的旧更新任务，只保留本次的独立回滚。新版后台清理不再使用的 CodexQuota .NET 解包缓存；使用中的文件会保留，后续启动可以重试清理。

管理员重试只提升文件验证和替换进程。它从受保护的临时目录运行，按原发布摘要重新验证缓存 ZIP，再解压和安装。普通权限的协调进程保留恢复备份，并用原来的 Windows 用户身份启动新版和检查启动状态。已校验的缓存包会保留到更新成功；包缺失或校验不符时才重新下载。

账号数据、设置和安装目录中的未知文件不参与覆盖或删除。校验或准备失败（包括安装文件权限不足）时，正在运行的程序不退出。多个更新或恢复任务不能同时安装。

## 异常中断后的独立恢复

更新记录位于 `%LOCALAPPDATA%\CodexQuotaUpdater\jobs\<编号>`。设置中的「更新记录与恢复」可打开最近一次目录。完整备份准备后才会出现 `transaction.json`；该目录同时保留旧文件和独立的更新器。

退出 CodexQuota 后，在该目录中按 `RECOVERY.txt` 执行：

```powershell
./Updater.exe --recover-update ./plan.json
```

恢复器不依赖安装目录中的 EXE 完整，也不需要重新下载。若仍有程序占用文件，先退出该程序再恢复；若 Windows 拒绝访问安装文件，请让管理员检查安装目录权限，再按恢复说明重试。每个安装目录只保留最近一次成功更新的完整回滚；未完成的新任务不会挤掉这份备份。

## 发布约定

运行 `Publish-Release.ps1` 生成完整 ZIP 和 `CodexQuota-update.json`。保留 `CodexQuota-<版本>-win-x64/` 顶层目录及 `install-files.json`，清单列出所有实际文件。GitHub Release 使用 `v主版本.次版本.修订号` 正式标签，将 ZIP 和静态更新附件上传到同一个正式版；两处公布的 ZIP 大小和 SHA-256 摘要应一致。静态更新附件不放入 ZIP 内。

源码 ZIP 与截图不放入程序安装清单。未来若改变单文件分发格式或清单协议，需要明确安排兼容迁移，不能静默放宽客户端的文件白名单。

发布安装版时向同一脚本传入 `-InstallerCompiler`，将生成的 `CodexQuota-<版本>-win-x64-setup.exe` 作为额外附件。安装版仍下载同名便携 ZIP 原地更新；安装程序的卸载器和开始菜单快捷方式不属于 ZIP 清单。卸载保留账号和设置。

安装向导以当前用户权限打开。首次安装默认 `D:\Program Files\CodexQuota`，可更换上级目录。若已登记安装，向导会读取实际程序版本并沿用原目录：旧版可升级、同版可覆盖、程序缺失时可修复，较新的版本不会被降级。确认后会先正常关闭正在运行的 Codex Quota（包括托盘实例），再更新文件。若仍有进程占用程序文件，退出后可以重试。账号和设置保留。

同一时间只能打开一个安装向导。普通权限足够时只为当前用户安装；如果目标不可写或已有系统级安装，确认安装或升级后会直接请求 Windows UAC 授权。取消授权会留在向导中，可以重试。从向导启动主程序仍使用打开向导的用户身份。

自动部署可用 `/VERYSILENT /NORESTART /DIR="D:\Program Files\CodexQuota"`，其中 `/DIR` 是确切的最终目录。静默升级也会正常关闭目标安装中运行的程序；传入 `/NOCLOSEAPPLICATIONS` 可禁用自动退出，此时若程序仍在运行，安装会停止。需要系统级安装时，从已提权的进程再加 `/ALLUSERS`。静默安装不会自动申请提权，也不会打开导览。

发布前可用上一版的便携 EXE 做跨版本验收，测试只替换新建临时目录中的副本：

```powershell
dotnet run --project Quota.Presentation.Tests -c Release -- --update-lifecycle artifacts/upgrade-smoke 'C:/path/to/new/CodexQuota.exe' --from 'C:/path/to/old/CodexQuota.exe'
```

## English

The app checks stable releases in the background the first time it opens each day. If you're up to date, it updates the status in settings without showing a popup, even when it uses the fallback feed. A tray-only launch can check for updates, but waits for an app window before showing the popup. The popup shows the version, a short changelog and the download size. **Download and update** starts the download, which you can cancel. **Skip this update** suppresses reminders for that version only. **Never remind me** warns that you could miss bug fixes and critical security updates; it turns off automatic checks only after you confirm. Use **Settings → General → Version and updates** to check manually or turn automatic checks back on.

After you confirm the update, Windows asks for administrator approval if it denies access to installed files. Canceling keeps the app open and retains the verified ZIP. Use **Retry as administrator** in the update popup or settings to try again. Only the file replacement worker elevates; the app restarts as the original user. **Open GitHub downloads** remains available for manual updates.

In-app updates are supported from the complete 2.3 portable build onward. Users of 2.2 and older Win+W packages should download the current stable portable ZIP manually. Windows Widgets Board support and Appx/COM registration are retired; the ordinary taskbar widget remains supported.

Opening the main window normally migrates enabled default-profile startup entries to a per-user sign-in task, bypassing the traditional startup queue. Disabled entries stay disabled. If an older startup entry uses a custom data directory, re-enable startup from that profile to migrate it.

When GitHub rate limits update checks, the app reads the same stable release’s `CodexQuota-update.json` asset. If an automatic check finds a newer release this way, it shows the same update popup, with a GitHub link for the full notes. Manual checks offer **Open GitHub** when rate limited; a verified newer version can still be installed from settings.

Packages come only from the fixed GitHub repository, with HTTPS host checks, bounded streaming and a required SHA-256 digest. An exact installation manifest, safe archive paths and matching EXE version are required. Account data, settings and unknown files are never replaced. The app copies its current executable to an independent job directory as the updater, avoiding a second distributed runtime. It validates the installation before asking the app to quit, backs up owned files, replaces them atomically, and verifies the restarted UI. Failed startup rolls back and reopens the previous version. An active lease blocks accidental launches during installation; stale leases do not block startup.

After a healthy restart and verification of the recovery backup, the updater removes its downloaded ZIP, extracted staging files and older jobs for that installation. The restarted app also removes inactive CodexQuota .NET extraction caches. Files in use stay in place for a later cleanup attempt.

Recovery jobs live in `%LOCALAPPDATA%\CodexQuotaUpdater\jobs`. After exiting CodexQuota, follow the job's `RECOVERY.txt`, or run `./Updater.exe --recover-update ./plan.json` from that directory. A complete backup is represented by `transaction.json`. Recovery works without the installed EXE or another download. Each installation keeps the latest successful recovery job; an incomplete update does not replace it.

Publish with `Publish-Release.ps1`, preserving the versioned ZIP root and `install-files.json`. Upload the matching x64 ZIP and the generated `CodexQuota-update.json` as separate assets on the same stable `vMAJOR.MINOR.PATCH` GitHub release. The static feed must match GitHub's ZIP size and SHA-256 digest. Missing digests, unsupported package formats and unexpected payload files are rejected.

The Windows installer checks the actual version of a registered installation. It offers an in-place upgrade, a same-version reinstall or a repair if the executable is missing. It blocks downgrades. After you confirm, Setup closes the running copy (including a tray-only instance) before replacing program files. If the executable is still in use, close the app and retry. Accounts and settings are preserved.

Only one Setup wizard can run at a time. If the destination is protected or the existing installation is system-wide, Setup requests Windows administrator approval after you confirm. Canceling leaves the wizard open; the installed app still launches as the user who opened the wizard.
