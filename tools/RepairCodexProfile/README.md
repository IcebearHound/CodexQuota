# 商店版 Codex 个人资料恢复

换号重启后如果出现「发生个人资料错误」，先保存工作，在 Codex 中按 **Ctrl+Q** 完全退出，再运行 `RepairCodexProfile.exe`。只关闭窗口可能仍会驻留托盘。

工具等个人资料文件释放后，通过 Windows 注册入口打开 Codex，由 Codex 自己初始化空的浏览历史库。工具检查主窗口和 `Default\History` 的 SQLite 文件头，不清空资料、不修改登录和聊天记录，也不恢复已丢失的浏览历史。

若第一次启动又弹出警告，处理弹窗，等主窗口出现，再按 **Ctrl+Q** 退出并重试一次。如果仍然失败，保留弹窗截图和工具输出，不要删除整个资料目录。

在仓库根目录使用 .NET 10 SDK 构建独立工具：

```powershell
dotnet publish tools/RepairCodexProfile -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/profile-repair
```
