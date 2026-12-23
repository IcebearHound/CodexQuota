using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using Quota.Core;

namespace Quota.Desktop;

internal static class EdgePrivateBrowser
{
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe";
    private const string Policies = @"SOFTWARE\Policies\Microsoft\Edge";

    internal static Action<Uri>? Find()
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey(AppPaths);
            if (key?.GetValue(null) is string value && Installed(value.Trim('"')) is { } path)
                return uri => Open(path, uri);
        }
        foreach (var location in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData })
        {
            var directory = Environment.GetFolderPath(location);
            if (Installed(Path.Combine(directory, @"Microsoft\Edge\Application\msedge.exe")) is { } path)
                return uri => Open(path, uri);
        }
        return null;
    }

    private static string? Installed(string path) => Path.IsPathFullyQualified(path)
        && string.Equals(Path.GetFileName(path), "msedge.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;

    private static void Open(string path, Uri uri)
    {
        // Edge can ignore the switch under policy. Don't send the URL in that case.
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            using var key = root.OpenSubKey(Policies);
            if (key?.GetValue("InPrivateModeAvailability") is 1)
                throw new CodexException("Edge 策略已禁用 InPrivate。请选择「无痕窗口」，复制链接到其他浏览器。");
        }
        try { Process.Start(StartInfo(path, uri))?.Dispose(); }
        catch (Win32Exception)
        {
            throw new CodexException("无法打开 Edge InPrivate。请选择「无痕窗口」，复制链接后自行打开。");
        }
    }

    internal static ProcessStartInfo StartInfo(string path, Uri uri)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false };
        start.ArgumentList.Add("--inprivate");
        start.ArgumentList.Add(uri.AbsoluteUri);
        return start;
    }
}
