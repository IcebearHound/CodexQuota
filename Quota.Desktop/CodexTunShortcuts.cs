using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Quota.Desktop;

internal static class CodexTunShortcuts
{
    internal const string LinkName = "Codex (TUN).lnk";
    private const string JournalName = "tun-shortcuts.json";
    private sealed record Entry(string Path, byte[]? Original, byte[] Replacement);
    private sealed record Link(string Target, string Arguments);

    internal static string[] Folders() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar")
    ];

    internal static string Arguments(string dataRoot)
    {
        var trailing = dataRoot.Length - dataRoot.TrimEnd('\\').Length;
        return "--codex-tun --data-dir \"" + dataRoot + new string('\\', trailing) + "\"";
    }

    internal static bool MatchesCodex(string target, string arguments, string desktop, string applicationId)
    {
        // Leave shortcuts with custom arguments and every other application alone.
        if (string.IsNullOrEmpty(arguments) && target.Equals(desktop, StringComparison.OrdinalIgnoreCase)) return true;
        var registered = "shell:AppsFolder\\" + applicationId;
        return string.IsNullOrEmpty(arguments) && target.Equals(registered, StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(target).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
                && arguments.Trim().Trim('"').Equals(registered, StringComparison.OrdinalIgnoreCase);
    }

    internal static int Apply(string dataRoot, string app, string desktop, string applicationId, string[] folders)
    {
        var journal = Path.Combine(dataRoot, JournalName);
        var entries = Read(journal);
        var replacement = BuildLink(dataRoot, app, desktop);
        var affected = 0;
        foreach (var folder in folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var paths = Directory.EnumerateFiles(folder, "*.lnk", new EnumerationOptions
            {
                RecurseSubdirectories = true, MaxRecursionDepth = 5, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).ToArray();
            if (folders.Take(2).Contains(folder, StringComparer.OrdinalIgnoreCase))
                paths = paths.Append(Path.Combine(folder, LinkName)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var path in paths)
            {
                try
                {
                    if (!InOwnFolder(path, folders) || entries.Any(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
                    byte[]? original = null;
                    if (File.Exists(path))
                    {
                        if (new FileInfo(path).Length > 65_536 || !ReadLink(path, out var link)
                            || !MatchesCodex(link!.Target, link.Arguments, desktop, applicationId)) continue;
                        original = File.ReadAllBytes(path);
                    }
                    else if (!string.Equals(Path.GetFileName(path), LinkName, StringComparison.OrdinalIgnoreCase)) continue;
                    var entry = new Entry(path, original, replacement);
                    entries.Add(entry);
                    WriteAtomically(journal, JsonSerializer.SerializeToUtf8Bytes(entries));
                    WriteAtomically(path, replacement);
                    affected++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException) { }
            }
        }
        return affected;
    }

    internal static int Restore(string dataRoot, string[] folders)
    {
        var journal = Path.Combine(dataRoot, JournalName);
        var entries = Read(journal);
        var retained = new List<Entry>();
        var count = 0;
        foreach (var entry in entries)
        {
            try
            {
                if (!InOwnFolder(entry.Path, folders) || !File.Exists(entry.Path) || new FileInfo(entry.Path).Length != entry.Replacement.Length
                    || !File.ReadAllBytes(entry.Path).SequenceEqual(entry.Replacement)) continue;
                if (entry.Original is { } original) WriteAtomically(entry.Path, original);
                else File.Delete(entry.Path);
                count++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { retained.Add(entry); }
        }
        if (retained.Count == 0) File.Delete(journal);
        else WriteAtomically(journal, JsonSerializer.SerializeToUtf8Bytes(retained));
        return count;
    }

    private static List<Entry> Read(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllBytes(path)) ?? [] : [];

    private static bool InOwnFolder(string path, string[] roots)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var root in roots.Where(Path.IsPathFullyQualified))
        {
            var full = Path.GetFullPath(path);
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            for (var current = full; !current.Equals(folder, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current)!)
            {
                if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    return false;
            }
            return true;
        }
        return false;
    }

    private static byte[] BuildLink(string dataRoot, string app, string codex)
    {
        var temporary = Path.Combine(dataRoot, Guid.NewGuid() + ".lnk");
        try
        {
            UseShortcut(temporary, shortcut =>
            {
                shortcut.TargetPath = app;
                shortcut.Arguments = Arguments(dataRoot);
                shortcut.IconLocation = codex + ",0";
                shortcut.WorkingDirectory = Path.GetDirectoryName(app);
                shortcut.Description = "Codex · TUN";
                shortcut.Save();
            });
            return File.ReadAllBytes(temporary);
        }
        finally { File.Delete(temporary); }
    }

    private static bool ReadLink(string path, out Link? link)
    {
        Link? item = null;
        UseShortcut(path, shortcut => item = new((string)shortcut.TargetPath, (string)shortcut.Arguments));
        link = item;
        return item is not null;
    }

    private static void UseShortcut(string path, Action<dynamic> action)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(path);
            try { action(shortcut); }
            finally { Marshal.FinalReleaseComObject(shortcut); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temporary, bytes); File.Move(temporary, path, overwrite: true); }
        finally { File.Delete(temporary); }
    }
}
