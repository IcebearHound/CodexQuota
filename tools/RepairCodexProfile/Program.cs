using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Quota.Core;

Console.OutputEncoding = Encoding.UTF8;
Console.WriteLine("Codex 个人资料恢复  ·  Windows 商店版\n");
Console.WriteLine("工具会在资料文件释放后打开 Codex，由它重建空的浏览历史库。");
Console.WriteLine("不会关闭进程、切换账号或删除个人资料。\n");
using var current = Process.GetCurrentProcess();
var session = current.SessionId;
var root = CodexDesktopProfile.Root;

try
{
    if (CodexDesktopRestart.DesktopRunning(session))
        return Finish("Codex 仍在运行。请保存工作，按 Ctrl+Q 完全退出 Codex 后再运行本工具。");
    if (!Directory.Exists(Path.Combine(root, "Default")))
        return Finish("找不到商店版 Codex 的本地个人资料。请确认已用当前 Windows 用户打开过 Codex。");
    if (!await CodexDesktopProfile.WaitForReleaseAsync(root, TimeSpan.FromSeconds(8))
        || CodexDesktopRestart.DesktopRunning(session))
        return Finish("个人资料仍被占用或无法访问。请确认已从托盘退出 Codex，稍后重试。");

    var initialized = CodexDesktopProfile.HasHistorySchema(root);
    Console.WriteLine(initialized ? "已找到浏览历史库。正在检查 Codex 启动…" : "正在启动 Codex，等待浏览历史库初始化…");
    if (!CodexDesktopRestart.OpenInstalledDesktop())
        return Finish("未找到商店版 Codex 启动入口。请检查开始菜单。");

    var window = await CodexDesktopRestart.WaitForDesktopWindowAsync();
    if (window == DesktopWindow.Dialog)
        return Finish("Codex 显示了启动弹窗。请处理弹窗，等主窗口打开后按 Ctrl+Q 退出，再运行一次本工具。");
    if (window != DesktopWindow.Ready)
        return Finish("尚未检测到 Codex 主窗口。请查看任务栏，确认 Codex 是否已打开。");
    if (!CodexDesktopProfile.HasHistorySchema(root))
        return Finish("主窗口已打开，但未确认浏览历史库初始化。请按 Ctrl+Q 退出后再试一次。若仍报错，请保留弹窗截图。");
    return Finish(initialized ? "检查通过：主窗口已打开，浏览历史库已初始化。" : "恢复完成：主窗口已打开，浏览历史库已重建。", success: true);
}
catch (Exception error) when (error is Win32Exception or COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
{
    return Finish($"未能完成启动检查（0x{error.HResult:X8}）。请尝试从开始菜单打开 Codex。");
}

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
