using System.Runtime.InteropServices;

namespace Quota.Core;

public sealed record WindowsProxySettings(bool AutoDetect, string? Script, string? Server, string? Bypass)
{
    public static WindowsProxySettings? Read()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var success = WinHttpGetIEProxyConfigForCurrentUser(out var config);
        var error = Marshal.GetLastPInvokeError();
        try
        {
            if (!success) return error == 2 ? new(false, null, null, null) : null; // No configured proxy settings.
            return new(config.AutoDetect, Marshal.PtrToStringUni(config.Script), Marshal.PtrToStringUni(config.Server), Marshal.PtrToStringUni(config.Bypass));
        }
        finally
        {
            if (config.Script != 0) GlobalFree(config.Script);
            if (config.Server != 0) GlobalFree(config.Server);
            if (config.Bypass != 0) GlobalFree(config.Bypass);
        }
    }

    // The static WinHTTP default is separate from the current user's browser proxy/PAC.
    internal static bool? HasWinHttpStaticProxy()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var success = WinHttpGetDefaultProxyConfiguration(out var config);
        try { return success ? config.AccessType == 3 : null; } // WINHTTP_ACCESS_TYPE_NAMED_PROXY
        finally
        {
            if (config.Server != 0) GlobalFree(config.Server);
            if (config.Bypass != 0) GlobalFree(config.Bypass);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProxyConfig
    {
        [MarshalAs(UnmanagedType.Bool)] public bool AutoDetect;
        public nint Script, Server, Bypass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WinHttpConfig
    {
        public uint AccessType;
        public nint Server, Bypass;
    }

    [DllImport("winhttp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinHttpGetIEProxyConfigForCurrentUser(out ProxyConfig config);
    [DllImport("winhttp.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinHttpGetDefaultProxyConfiguration(out WinHttpConfig config);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);
}
