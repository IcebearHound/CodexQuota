using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Xml.Linq;
using Microsoft.Win32;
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
    private string? logoPath;
    private string Sender => AppId + profileSuffix;
    private string Scheme => (Protocol + profileSuffix.Replace('.', '-')).ToLowerInvariant();

    internal void Show(string title, string detail)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        try
        {
            notifier ??= Register();
            var xml = new XmlDocument();
            xml.LoadXml(BuildPayload(title, detail, new Uri(logoPath!), Scheme).ToString(SaveOptions.DisableFormatting));
            notifier.Show(new ToastNotification(xml));
        }
        catch (Exception error) when (StartupRegistration.IsAccessFailure(error) || error is ArgumentException or System.Xml.XmlException)
        {
            // The app's inbox already contains the alert. Don't replace a failed toast with an overlay.
            Trace.TraceWarning("Windows quota notification failed: 0x{0:X8}", error.HResult);
        }
    }

    internal static XElement BuildPayload(string title, string detail, Uri logo, string scheme) =>
        new("toast", new XAttribute("activationType", "protocol"), new XAttribute("launch", scheme + ":"),
            new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("image", new XAttribute("placement", "appLogoOverride"), new XAttribute("src", logo.AbsoluteUri)),
                new XElement("text", title), new XElement("text", detail))));

    private ToastNotifier Register()
    {
        var iconDirectory = Path.Combine(dataDirectory, "notifications");
        Directory.CreateDirectory(iconDirectory);
        logoPath = Path.Combine(iconDirectory, "brand.png");
        using (var source = Application.GetResourceStream(new Uri("pack://application:,,,/CodexQuota;component/Assets/brand.png")).Stream)
        using (var destination = new MemoryStream())
        {
            source.CopyTo(destination);
            var brand = destination.ToArray();
            if (!File.Exists(logoPath) || !brand.AsSpan().SequenceEqual(File.ReadAllBytes(logoPath)))
                File.WriteAllBytes(logoPath, brand);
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
            // No URI substitution: clicking a toast can only open the registered profile's inbox.
            command.SetValue("", launchCommand);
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

    internal static void UnregisterInstalledCopy()
    {
        const string key = @"Software\Classes\" + Protocol;
        using var command = Registry.CurrentUser.OpenSubKey(key + @"\shell\open\command");
        if (!string.Equals(command?.GetValue("") as string, CurrentCommand(), StringComparison.OrdinalIgnoreCase)) return;
        Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\AppUserModelId\" + AppId, throwOnMissingSubKey: false);
    }
}
