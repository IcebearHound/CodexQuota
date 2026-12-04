using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Xml.Linq;
using Microsoft.Win32;
using Quota.Core;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Quota.Desktop;

internal sealed class QuotaToast(string dataDirectory, string profileSuffix)
{
    internal const string OpenArgument = "--open-quota-notifications";
    private const string DisplayName = "Codex Quota";
    private const string AppId = "IcebearHound.CodexQuota.Notifications";
    private const string Protocol = "codexquota-notifications";
    // A stub CLSID lets unpackaged protocol toasts persist in Windows Notification Center.
    private const string ToastActivator = "{40EA046D-C05E-4C2B-AD3C-AD3E66D89217}";
    private ToastNotifier? notifier;
    private readonly Dictionary<QuotaToastIcon, Uri> contentIcons = new();
    private string IconDirectory => Path.Combine(dataDirectory, "notifications");
    private string Sender => AppId + profileSuffix;
    private string Scheme => SchemeFor(profileSuffix);
    private static string SchemeFor(string suffix) => (Protocol + suffix.Replace('.', '-')).ToLowerInvariant();

    internal void Show(NotificationEntry entry, QuotaToastIcon icon)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        try
        {
            notifier ??= Register();
            var xml = new XmlDocument();
            xml.LoadXml(BuildPayload(entry.Title, entry.Detail, ContentIcon(icon), Scheme, entry.Id).ToString(SaveOptions.DisableFormatting));
            notifier.Show(new ToastNotification(xml));
        }
        catch (Exception error) when (StartupRegistration.IsAccessFailure(error) || error is ArgumentException or System.Xml.XmlException)
        {
            // The app's inbox already contains the alert. Don't replace a failed toast with an overlay.
            Trace.TraceWarning("Windows quota notification failed: 0x{0:X8}", error.HResult);
        }
    }

    internal bool ClearHistory()
    {
        try
        {
            using var registration = Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId\" + Sender);
            if (registration is not null) ToastNotificationManager.History.Clear(Sender);
            return true;
        }
        catch (Exception error) when (StartupRegistration.IsAccessFailure(error) || error is ArgumentException)
        { return false; }
    }

    internal static XElement BuildPayload(string title, string detail, Uri contentIcon, string scheme, Guid id) =>
        new("toast", new XAttribute("activationType", "protocol"), new XAttribute("launch", scheme + ":" + id.ToString("N")),
            new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("image", new XAttribute("placement", "appLogoOverride"), new XAttribute("src", contentIcon.AbsoluteUri)),
                new XElement("text", title), new XElement("text", detail))));

    private Uri ContentIcon(QuotaToastIcon icon)
    {
        if (contentIcons.TryGetValue(icon, out var existing)) return existing;
        // Keep distinct, stable files: Windows may render these again from notification history.
        var path = Path.Combine(IconDirectory, icon.ToString() + ".png");
        SaveAsset(path, QuotaToastIcons.Render(icon));
        return contentIcons[icon] = new Uri(path);
    }

    private static void SaveAsset(string path, byte[] content)
    {
        if (!File.Exists(path) || !content.AsSpan().SequenceEqual(File.ReadAllBytes(path)))
            File.WriteAllBytes(path, content);
    }

    private ToastNotifier Register()
    {
        Directory.CreateDirectory(IconDirectory);
        var logoPath = Path.Combine(IconDirectory, "brand.png");
        using (var source = Application.GetResourceStream(new Uri("pack://application:,,,/CodexQuota;component/Assets/brand.png")).Stream)
        using (var destination = new MemoryStream())
        {
            source.CopyTo(destination);
            SaveAsset(logoPath, destination.ToArray());
        }

        using (var identity = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + Sender))
        {
            identity.SetValue("DisplayName", DisplayName);
            identity.SetValue("IconUri", logoPath);
            identity.SetValue("CustomActivator", ToastActivator);
        }
        using (var protocol = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + Scheme))
        {
            protocol.SetValue("", "URL:" + DisplayName + " Notifications");
            protocol.SetValue("URL Protocol", "");
            using var command = protocol.CreateSubKey(@"shell\open\command");
            var launchCommand = CurrentCommand();
            if (profileSuffix.Length != 0) launchCommand += " --data-dir " + StartupRegistration.QuotePath(dataDirectory);
            command.SetValue("", launchCommand + UriArgument);
        }
        return ToastNotificationManager.CreateToastNotifier(Sender);
    }

    private static string CurrentCommand()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("The executable path is unavailable.");
        var command = StartupRegistration.QuotePath(exe);
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            command += " " + StartupRegistration.QuotePath(Environment.GetCommandLineArgs()[0]);
        return command + " " + OpenArgument;
    }
    private const string UriArgument = " --notification-uri \"%1\"";

    internal static bool TryReadArguments(string[] args, out string? profile, out string? uri)
    {
        profile = null; uri = null;
        // The protocol URI must be the final, single argument. Never pass it to general startup parsing.
        switch (args)
        {
            case [OpenArgument]: return true;
            case [OpenArgument, "--data-dir", var directory]: profile = directory; return true;
            case [OpenArgument, "--notification-uri", var url]: uri = url; return true;
            case [OpenArgument, "--data-dir", var directory, "--notification-uri", var url]:
                profile = directory; uri = url; return true;
            default: return false;
        }
    }

    internal static bool TryReadId(string? uri, string suffix, out Guid id)
    {
        id = Guid.Empty;
        var prefix = SchemeFor(suffix) + ":";
        if (uri is null || uri.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return true; // Previous toasts opened the inbox.
        return uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && uri.Length == prefix.Length + 32
            && Guid.TryParseExact(uri.AsSpan(prefix.Length), "N", out id) && id != Guid.Empty;
    }

    internal static void UnregisterInstalledCopy()
    {
        const string key = @"Software\Classes\" + Protocol;
        using var command = Registry.CurrentUser.OpenSubKey(key + @"\shell\open\command");
        var registered = command?.GetValue("") as string;
        var current = CurrentCommand();
        if (!string.Equals(registered, current + UriArgument, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(registered, current, StringComparison.OrdinalIgnoreCase)) return;
        Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\AppUserModelId\" + AppId, throwOnMissingSubKey: false);
    }
}
