using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace Quota.Core;

public static class SingBoxInstall
{
    public const string Version = "1.14.7";
    internal const string ArchiveRoot = "sing-box-" + Version + "-windows-amd64";
    private const string Digest = "61B1041BF371C8C275FCA15987419110A1A4F4FAE3221D89B40C6B4B84CB9924";
    private const string EngineDigest = "314EF85CEFF7A847C8C44D99CBFABFB906B1C00E227655AD38B1DBBB2AA563A3";
    private const long Size = 33_200_836;
    public static readonly Uri Download = new($"https://github.com/SagerNet/sing-box/releases/download/v{Version}/{ArchiveRoot}.zip");
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static string InstalledPath(string root) => Path.Combine(root, "tun-engine", Version, "sing-box.exe");

    public static async Task<string> EnsureAsync(string root, CodexProxy proxy, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var executable = InstalledPath(root);
            var folder = Path.GetDirectoryName(executable)!;
            Directory.CreateDirectory(folder);
            if (await InstalledEngineIsVerifiedAsync(executable, token).ConfigureAwait(false)) return executable;
            var staging = Path.Combine(folder, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            var archive = Path.Combine(staging, "release.zip");
            var engine = Path.Combine(staging, "sing-box.exe");
            var license = Path.Combine(staging, "LICENSE");
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                var stop = timeout.Token;
                using var http = new HttpClient(new SocketsHttpHandler
                {
                    UseCookies = false, MaxAutomaticRedirections = 5,
                    Proxy = new WebProxy(proxy.Address ?? throw new ArgumentException("Choose a proxy before downloading the engine.", nameof(proxy)))
                });
                using var response = await http.GetAsync(Download, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } length && length != Size)
                    throw new InvalidDataException("Unexpected sing-box release size.");
                await using (var input = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false))
                await using (var output = File.Create(archive))
                {
                    var buffer = new byte[65536];
                    long received = 0;
                    for (int read; (read = await input.ReadAsync(buffer, stop).ConfigureAwait(false)) != 0;)
                    {
                        received += read;
                        if (received > Size) throw new InvalidDataException("The sing-box release is too large.");
                        await output.WriteAsync(buffer.AsMemory(0, read), stop).ConfigureAwait(false);
                    }
                    if (received != Size) throw new InvalidDataException("The sing-box release download is incomplete.");
                }
                await using (var file = File.OpenRead(archive))
                    if (!Convert.ToHexString(await SHA256.HashDataAsync(file, stop).ConfigureAwait(false)).Equals(Digest, StringComparison.Ordinal))
                        throw new InvalidDataException("The sing-box release checksum does not match.");
                Extract(archive, engine, license);
                if (!await InstalledEngineIsVerifiedAsync(engine, stop).ConfigureAwait(false))
                    throw new InvalidDataException("The extracted sing-box executable does not match.");
                File.Move(license, Path.Combine(folder, "LICENSE"), true);
                File.Move(engine, executable, true);
                return executable;
            }
            finally
            {
                foreach (var file in new[] { archive, engine, license })
                    try { File.Delete(file); } catch (IOException) { }
                try { Directory.Delete(staging); } catch (IOException) { }
            }
        }
        finally { Gate.Release(); }
    }

    private static async Task<bool> InstalledEngineIsVerifiedAsync(string executable, CancellationToken token)
    {
        if (!File.Exists(executable)) return false;
        await using var file = File.OpenRead(executable);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)) == EngineDigest;
    }

    internal static void Extract(string archive, string engine, string license)
    {
        using var zip = ZipFile.OpenRead(archive);
        CopyOne("sing-box.exe", engine, 160 * 1024 * 1024);
        CopyOne("LICENSE", license, 512 * 1024);
        void CopyOne(string name, string destination, long max)
        {
            var entry = zip.Entries.SingleOrDefault(item => item.FullName == ArchiveRoot + "/" + name);
            if (entry is null || entry.Length <= 0 || entry.Length > max) throw new InvalidDataException("Unexpected sing-box archive layout.");
            using var input = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew);
            input.CopyTo(output);
        }
    }
}
