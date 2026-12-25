using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Quota.Core;

namespace Quota.Desktop;

internal static class TaskbarIdentity
{
    // Explorer resolves the group button separately from each window's WM_GETICON.
    // Supply the app host's icon even for portable installs without a Start shortcut.
    private const uint RelaunchCommand = 2, RelaunchIcon = 3, RelaunchName = 4, AppId = 5;
    private static readonly Guid AppModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    internal static void Apply(nint handle)
    {
        if (Environment.ProcessPath is not { } exe || !Path.GetFileName(exe).Equals("CodexQuota.exe", StringComparison.OrdinalIgnoreCase)) return;
        if (HwndSource.FromHwnd(handle) is not { } source) return;
        source.AddHook(ClearOnDestroy);
        SetProperties(handle, exe);
    }

    private static nint ClearOnDestroy(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0002) SetProperties(handle, null); // WM_DESTROY
        return 0;
    }

    private static void SetProperties(nint handle, string? exe)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(handle, in iid, out var store) < 0) return;
        try
        {
            // Set the identity last, after the shell has all relaunch information.
            Set(RelaunchCommand, exe is null ? null : $"\"{exe}\"");
            Set(RelaunchName, exe is null ? null : "Codex Quota");
            Set(RelaunchIcon, exe is null ? null : $"{exe},-32512");
            Set(AppId, exe is null ? null : CodexAppIdentity.AppUserModelId);
        }
        finally { Marshal.ReleaseComObject(store); }

        void Set(uint id, string? text)
        {
            var key = new PropertyKey(AppModel, id);
            var value = text is null ? default : new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(text) }; // VT_LPWSTR
            try { store.SetValue(in key, in value); }
            finally { Marshal.FreeCoTaskMem(value.Pointer); }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)] private readonly record struct PropertyKey(Guid Format, uint Id);
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(in PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(in PropertyKey key, in PropVariant value);
    }
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetPropertyStoreForWindow(nint window, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
}
