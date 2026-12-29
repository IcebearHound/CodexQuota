using System.Text;
using Quota.Core;

Console.OutputEncoding = Encoding.UTF8;
Console.WriteLine("Codex 个人资料修复  ·  Windows 商店版\n");
if (CodexSidebarGroupSync.DesktopIsRunning())
    return Finish("Codex 仍在运行。请保存工作，按 Ctrl+Q 完全退出 Codex 后再运行本工具。");

var last = CodexProfileRecovery.LastBackup;
Console.WriteLine("1  备份并重建浏览器资料（内置浏览器中的网站可能需要重新登录）");
if (last is not null) Console.WriteLine($"2  还原 {last:yyyy-MM-dd HH:mm:ss} 的备份，另存当前浏览器资料");
Console.WriteLine("\n仅处理商店版和旧版的浏览器资料，不改动 .codex 中的账号和会话。");
Console.WriteLine("完成后会重新打开 Codex。其他输入取消。");
Console.Write(last is null ? "\n输入 1 并回车确认：" : "\n输入 1 或 2 并回车确认：");
var choice = Console.ReadLine();
if (choice != "1" && !(choice == "2" && last is not null)) return 0;
var restore = choice == "2";
Console.WriteLine(restore ? "正在还原并检查 Codex 启动…" : "正在备份、重建并检查 Codex 启动…");
var result = await CodexProfileRecovery.RunAsync(restore ? last : null);
var operation = restore ? "已还原备份" : "已备份原资料";
return Finish(result switch
{
    ProfileRecoveryResult.Verified => operation + "。Codex 主窗口已打开，启动检查通过。",
    ProfileRecoveryResult.DesktopRunning => "请先从托盘完全退出 Codex。",
    ProfileRecoveryResult.Busy => "资料仍被占用或无法访问，未更改资料。请稍后重试。",
    ProfileRecoveryResult.Unavailable => "未找到商店版 Codex 的启动入口。",
    ProfileRecoveryResult.NoProfile => "未找到可备份的浏览器资料。",
    ProfileRecoveryResult.NoBackup => "备份已变化或不完整。请重新打开工具查看。",
    ProfileRecoveryResult.Interrupted => "操作未完成。请保留 Codex.QuotaBackups 目录，勿删除或覆盖其中的文件。",
    ProfileRecoveryResult.StartupDialog => operation + "，但检测到启动弹窗。请处理弹窗并保留截图。",
    ProfileRecoveryResult.Unverified => operation + "，但启动检查未通过。请从开始菜单检查 Codex。",
    _ => "未能完成操作。请确认 Codex 已退出、资料目录可写且未使用链接。"
}, result == ProfileRecoveryResult.Verified);

static int Finish(string message, bool success = false)
{
    Console.WriteLine(message);
    if (!Console.IsInputRedirected)
    {
        Console.Write("\n按回车键关闭此工具。");
        Console.ReadLine();
    }
    return success ? 0 : 1;
}
