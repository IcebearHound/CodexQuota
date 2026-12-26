using System;
using System.IO;
using System.Threading;
using Quota.Core;

namespace Quota.Desktop;

internal static class DesktopEntry
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Reserve the profile before loading WPF. Keep the wake signals alive
        // so a second launch during initialization still reaches this process.
        var instance = IsRegularLaunch(args) && !File.Exists(Path.Combine(AppContext.BaseDirectory, UpdateMaintenance.Marker))
            ? new DesktopInstance(DesktopProfile.From(args, demo: false)) : null;
        using var strip = instance is { IsOwner: true } ? new StartupStrip(instance.Profile.Root) : null;
        var app = new App { Instance = instance, EarlyStrip = strip };
        app.InitializeComponent();
        return app.Run();
    }

    private static bool IsRegularLaunch(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--background" or "--guide") continue;
            if (args[i] != "--data-dir" || ++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) return false;
        }
        return true;
    }
}

internal sealed record DesktopProfile(string Root, string Suffix, string InstanceName)
{
    internal static DesktopProfile From(string[] args, bool demo)
    {
        var name = demo ? @"Local\CodexQuotaWidget.Demo.v2" : @"Local\CodexQuotaWidget.v2";
        var index = Array.IndexOf(args, "--data-dir");
        if (index < 0 || index + 1 >= args.Length)
            return new(demo ? Path.Combine(Path.GetTempPath(), "CodexQuotaDemo") : AccountStore.DefaultDirectory, "", name);
        var root = Path.GetFullPath(args[index + 1]);
        var directory = root.TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
        var suffix = "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(directory)))[..16];
        return new(root, suffix, name + suffix);
    }
}

internal sealed class DesktopInstance : IDisposable
{
    private readonly Mutex mutex;
    internal DesktopProfile Profile { get; }
    internal bool IsOwner { get; }
    internal EventWaitHandle Wake { get; }
    internal EventWaitHandle Refresh { get; }
    internal NotificationWake Notifications { get; }

    internal DesktopInstance(DesktopProfile profile)
    {
        Profile = profile;
        var name = profile.InstanceName;
        Notifications = new(name + ".Notifications");
        Wake = new(false, EventResetMode.AutoReset, name + ".Wake");
        Refresh = new(false, EventResetMode.AutoReset, name + ".Refresh");
        mutex = new(true, name, out var created);
        IsOwner = created;
    }

    public void Dispose()
    {
        Refresh.Dispose(); Wake.Dispose(); Notifications.Dispose(); mutex.Dispose();
    }
}
