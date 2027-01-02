# 商店版 Codex 个人资料恢复

如果正常打开 Codex 也反复提示「发生个人资料错误」，请保存工作，按 **Ctrl+Q** 完全退出 Codex。只关窗口可能仍会驻留托盘。

1. 运行 `RepairCodexProfile.exe`，输入 **1** 并回车确认。工具把新旧两处的浏览器资料移入带时间戳的本地备份，再打开 Codex 创建干净资料。内置浏览器的网站可能需要重新登录。
2. 检查启动时是否还弹窗。工具会检查主窗口、启动弹窗及 `History` 和 `Web Data` 数据库的初始化状态。若仍有报错，请保留弹窗截图、工具提示和备份，不要反复重建。
3. 要撤销，完全退出 Codex，再运行工具，输入 **2** 并回车。工具另存重建后的资料，恢复最近一次备份，然后打开 Codex。若备份中带有故障，原来的弹窗也可能回来。

也可以在 CodexQuota **设置 → 诊断中心 → Codex 桌面与个人资料** 或 **设置 → 账号 → Codex 个人资料修复** 使用「备份并重建」和「还原上次备份」。两种入口共用备份。升级和换号都不会自动重建资料。

只移动浏览器的 `Default`、`codex-browser-app` 和 `Local State`（存在时），不改动 `.codex` 的账号认证和会话。备份可能包含网站数据，请留在本机，勿上传。两处备份目录分别为：

- `%LOCALAPPDATA%\Packages\OpenAI.Codex_2p2nqsd0c76g0\LocalCache\Roaming\Codex\web\Codex.QuotaBackups`
- `%APPDATA%\Codex\web\Codex.QuotaBackups`

若工具提示操作中断，请保留这两处目录和原资料，不要手动删除标记文件或覆盖现有文件。

在仓库根目录使用 .NET 10 SDK 构建独立工具：

```powershell
dotnet publish tools/RepairCodexProfile -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/profile-repair
```
