using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Quota.Core;

namespace Quota.Desktop;

internal sealed record ElevatedUpdateRequest(UpdatePlan Plan, string Archive, UpdateArchiveIdentity Identity, string WorkerHash, string UserSid);

// The elevated process only verifies and replaces files. The ordinary coordinator
// owns the handoff and starts the candidate with the original user's token.
internal static class UpdateElevation
{
    internal const string RequestName = "administrator-request.json";
    private const byte Ready = 1, Backup = 2, Start = 3, Finish = 4, Yes = 1;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private static string PipeName(string nonce) => "CodexQuota.Update." + nonce;
    internal static string ProtectedJob(string nonce) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CodexQuota.Update-" + nonce);

    internal static async Task<ProcessStartInfo> BuildLauncherAsync(UpdatePlan plan, string archive, UpdateArchiveIdentity identity, CancellationToken cancel)
    {
        using var user = WindowsIdentity.GetCurrent();
        var current = Path.Combine(plan.InstallRoot, "CodexQuota.exe");
        using var stream = File.OpenRead(current);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancel));
        var request = new ElevatedUpdateRequest(plan with { JobRoot = ProtectedJob(plan.Nonce), RestartArguments = [], CoordinateElevation = false },
            archive, identity, hash, user.User!.Value);
        var data = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request));
        using var scriptResource = typeof(UpdateElevation).Assembly.GetManifestResourceStream("Quota.Desktop.UpdateElevation.ps1")!;
        using var reader = new StreamReader(scriptResource);
        var script = "$data = '" + data + "'\r\n" + await reader.ReadToEndAsync(cancel);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory, WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(arg);
        return start;
    }

    internal static async Task<int> CoordinateAsync(UpdatePlan plan, string? protectedJob = null, CancellationToken cancellation = default,
        Func<UpdatePlan, Task<bool>>? checkCandidate = null)
    {
        using var user = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.AddAccessRule(new(user.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var pipe = NamedPipeServerStreamAcl.Create(PipeName(plan.Nonce), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, acl);
        var protectedPlan = plan with { JobRoot = protectedJob ?? ProtectedJob(plan.Nonce) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var parentExited = false;
        var backupReady = false;
        var finished = false;
        try
        {
            await pipe.WaitForConnectionAsync(token);
            while (true)
            {
                switch (await ReceiveAsync(pipe, token))
                {
                    case Ready when !parentExited:
                        using (var parent = UpdateRunner.OpenParent(plan))
                        {
                            using var ready = EventWaitHandle.OpenExisting(UpdateRunner.EventName(plan.Nonce, "Ready"));
                            ready.Set();
                            await parent.WaitForExitAsync(token);
                        }
                        parentExited = true;
                        break;
                    case Backup when parentExited && !backupReady:
                        try { CopyRecovery(protectedPlan, plan); backupReady = true; }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
                        await SendAsync(pipe, backupReady ? Yes : (byte)0, token);
                        break;
                    case Start when backupReady:
                        var healthy = false;
                        try { healthy = await (checkCandidate ?? UpdateRunner.CheckCandidateAsync)(plan); }
                        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { }
                        await SendAsync(pipe, healthy ? Yes : (byte)0, token);
                        break;
                    case Finish:
                        var result = UpdateInstaller.Read<UpdateResult>(Path.Combine(protectedPlan.JobRoot, "result.json"));
                        UpdateInstaller.Write(Path.Combine(plan.JobRoot, "result.json"), result);
                        await SendAsync(pipe, Yes, token);
                        if (parentExited && result.Status is ("failed" or "rolled-back")) UpdateRunner.Start(plan, false).Dispose();
                        finished = true;
                        return result.Status switch
                        {
                            "success" => 0,
                            "recovery-needed" when result.PermissionDenied => UpdateRunner.RecoveryPermissionDenied,
                            _ => 1
                        };
                    default:
                        throw new IOException("Invalid update handshake.");
                }
            }
        }
        finally
        {
            // A broken pipe can precede the worker's rollback. Do not start an
            // executable from an installation whose final state is still unknown.
            if (!finished && parentExited && !backupReady)
            {
                for (var retry = 0; retry < 10 && UpdateMaintenance.BlocksStartup(plan.InstallRoot); retry++) await Task.Delay(250);
                UpdateRunner.Start(plan, false).Dispose();
            }
        }
    }

    private static void CopyRecovery(UpdatePlan source, UpdatePlan destination)
    {
        var journal = UpdateInstaller.ReadBackup(source);
        var backup = Path.Combine(destination.JobRoot, "backup");
        foreach (var file in journal.Files.Where(entry => entry.Existed))
        {
            var path = UpdateInstaller.FileAt(backup, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(UpdateInstaller.FileAt(Path.Combine(source.JobRoot, "backup"), file.Path), path);
        }
        UpdateInstaller.Write(Path.Combine(destination.JobRoot, "transaction.json"), journal);
    }

    internal static Task<int> WorkAsync(string requestPath)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return Task.FromResult(1);
        var request = UpdateInstaller.Read<ElevatedUpdateRequest>(requestPath);
        var plan = request.Plan;
        if (!Guid.TryParseExact(plan.Nonce, "N", out _) || plan.JobRoot != ProtectedJob(plan.Nonce)
            || !Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).Equals(plan.JobRoot, StringComparison.OrdinalIgnoreCase)
            || !requestPath.Equals(Path.Combine(plan.JobRoot, RequestName), StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(1);
        return RunWorkerAsync(request);
    }

    internal static async Task<int> RunWorkerAsync(ElevatedUpdateRequest request)
    {
        var plan = request.Plan;
        await using var pipe = new NamedPipeClientStream(".", PipeName(plan.Nonce), PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        await pipe.ConnectAsync(token);
        var ownsLease = false;
        PinnedDirectories? pinned = null;
        UpdateResult result;
        try
        {
            var volume = Path.GetPathRoot(plan.InstallRoot);
            if (volume is not { Length: 3 } || volume[1] != ':' || new DriveInfo(volume).DriveType == DriveType.Network)
                throw new IOException("Administrator updates must use a local installation path.");
            using var parent = UpdateRunner.OpenParent(plan);
            var stage = Path.Combine(plan.JobRoot, "stage");
            await using var archive = await request.Identity.OpenVerifiedAsync(request.Archive, token);
            var manifest = await UpdatePackage.ExtractAsync(archive, stage, Version.Parse(plan.Version), token);
            UpdateRunner.CheckStagedVersion(plan, stage);
            pinned = new PinnedDirectories(plan.InstallRoot);
            pinned.PinParents(plan.InstallRoot, manifest.Files.Union(UpdateInstaller.ReadInstalled(plan.InstallRoot).Files, StringComparer.OrdinalIgnoreCase));
            _ = UpdateInstaller.Validate(plan);
            if (UpdateMaintenance.BlocksStartup(plan.InstallRoot)) throw new IOException("Another update is already running.");
            using (var self = Process.GetCurrentProcess())
                UpdateMaintenance.WriteLease(plan.InstallRoot, new(self.Id, self.StartTime.ToUniversalTime().Ticks, plan.Nonce, plan.JobRoot));
            ownsLease = true;
            await SendAsync(pipe, Ready, token);
            using (var parentTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                parentTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                await parent.WaitForExitAsync(parentTimeout.Token);
            }
            parent.Dispose();
            pinned.PinParents(plan.InstallRoot, manifest.Files, createMissing: true);
            result = await UpdateInstaller.ApplyAsync(plan, async () =>
            {
                await SendAsync(pipe, Start, token);
                return await ReceiveAsync(pipe, token) == Yes;
            }, async () =>
            {
                await SendAsync(pipe, Backup, token);
                if (await ReceiveAsync(pipe, token) != Yes) throw new IOException("The recovery backup was not acknowledged.");
            }, CopyPhysicalBackup);
        }
        catch (Exception error)
        {
            result = new("failed", plan.Version, error.ToString(), error is UpdateInstallAccessException);
        }
        finally
        {
            if (ownsLease) UpdateRunner.ReleaseLease(plan);
            pinned?.Dispose();
        }
        UpdateInstaller.Write(Path.Combine(plan.JobRoot, "result.json"), result);
        try
        {
            await SendAsync(pipe, Finish, token);
            if (await ReceiveAsync(pipe, token) == Yes) return 0;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException) { }
        // Keep protected recovery files if the original user did not receive the outcome.
        return 1;
    }

    private static void CopyPhysicalBackup(string source, string destination)
    {
        using var handle = CreateFileW(source, 0x80000000, FileShare.Read, IntPtr.Zero, FileMode.Open, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || info.NumberOfLinks != 1)
            throw new IOException("The elevated updater cannot back up a reparse point or hard link.");
        using var input = new FileStream(handle, FileAccess.Read);
        using var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static async Task<byte> ReceiveAsync(PipeStream pipe, CancellationToken cancellation)
    {
        var buffer = new byte[1];
        await pipe.ReadExactlyAsync(buffer, cancellation);
        return buffer[0];
    }
    private static ValueTask SendAsync(PipeStream pipe, byte value, CancellationToken cancellation)
        => pipe.WriteAsync(new byte[] { value }, cancellation);

    // Keep the physical path fixed while an administrator performs filesystem
    // operations. Open directories without following junctions or sharing rename.
    private sealed class PinnedDirectories : IDisposable
    {
        private readonly Dictionary<string, SafeFileHandle> handles = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FileStream> guards = new(StringComparer.OrdinalIgnoreCase);
        internal PinnedDirectories(string root)
        {
            try { Pin(Path.GetFullPath(root)); Guard(root); }
            catch { Dispose(); throw; }
        }
        internal void PinParents(string root, IEnumerable<string> files, bool createMissing = false)
        {
            foreach (var file in files)
            {
                var directory = Path.GetDirectoryName(UpdateInstaller.FileAt(root, file))!;
                Pin(directory, createMissing);
                if (handles.ContainsKey(directory)) Guard(directory);
            }
        }
        private void Pin(string path, bool createMissing = false)
        {
            if (handles.ContainsKey(path)) return;
            if (Path.GetDirectoryName(path) is { } parent) Pin(parent, createMissing);
            var handle = CreateFileW(path, 0x81, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            var error = Marshal.GetLastPInvokeError();
            if (handle.IsInvalid && error is 2 or 3)
            {
                handle.Dispose();
                if (createMissing) { Directory.CreateDirectory(path); Pin(path); }
                return;
            }
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            {
                error = handle.IsInvalid ? error : Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new System.ComponentModel.Win32Exception(error);
            }
            handles.Add(path, handle);
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("The elevated updater cannot traverse a reparse point.");
        }
        private void Guard(string directory)
        {
            if (guards.ContainsKey(directory)) return;
            var path = Path.Combine(directory, ".codexquota-update-" + Guid.NewGuid().ToString("N") + ".guard");
            var guard = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.DeleteOnClose);
            guards.Add(directory, guard);
            // A nonempty directory cannot acquire a reparse point, and the guard
            // cannot be renamed or removed while its handle remains open.
            var final = new StringBuilder(32768);
            var size = GetFinalPathNameByHandleW(guard.SafeFileHandle, final, (uint)final.Capacity, 0);
            if (size == 0 || size >= final.Capacity || !final.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The installation directory changed during preparation.");
        }
        public void Dispose()
        {
            foreach (var guard in guards.Values) guard.Dispose();
            foreach (var handle in handles.Values) handle.Dispose();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal FileAttributes Attributes;
        private System.Runtime.InteropServices.ComTypes.FILETIME created, accessed, modified;
        private uint volumeSerial, sizeHigh, sizeLow;
        internal uint NumberOfLinks;
        private uint indexHigh, indexLow;
    }
}
