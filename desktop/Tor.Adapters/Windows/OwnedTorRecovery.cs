using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Tor.Control;
using Tor.Core;

namespace Tor.Adapters.Windows;

/// <summary>Remember and reconcile the process under the exclusive private task journal.</summary>
public static class OwnedTorRecovery
{
    private const string RecordName = "session-owner.json";
    private sealed record Owner(int Pid, string Started, string Session, string Sha256);

    public static void Record(Process process, string session, string digest)
    {
        var profile = Path.GetDirectoryName(session)!;
        var pending = Path.Combine(profile, "session-owner-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = PrivateStorage.OpenPrivateFile(pending, FileMode.CreateNew))
            {
                JsonSerializer.Serialize(output, new Owner(process.Id, StartIdentity(process), Path.GetFileName(session), digest));
                output.Flush(flushToDisk: true);
            }
            File.Move(pending, Path.Combine(profile, RecordName), overwrite: true);
        }
        finally { File.Delete(pending); }
    }

    public static async Task ReconcileAsync(string profile, Func<int, int, bool>? linuxListener, CancellationToken token)
    {
        var path = Path.Combine(profile, RecordName);
        if (!File.Exists(path)) return;
        PrivateStorage.RequireOwnerOnlyFile(path);
        Owner owner;
        using (var input = File.OpenRead(path))
        {
            if (input.Length > 1024) throw new InvalidDataException("Invalid Tor session receipt.");
            owner = JsonSerializer.Deserialize<Owner>(input) ?? throw new InvalidDataException("Missing Tor session receipt.");
        }
        if (owner.Pid < 1 || string.IsNullOrEmpty(owner.Started) ||
            !Regex.IsMatch(owner.Session ?? "", @"\Asession-[0-9a-f]{32}\z") ||
            !Regex.IsMatch(owner.Sha256 ?? "", @"\A[0-9a-f]{64}\z"))
            throw new InvalidDataException("Invalid Tor session receipt.");
        using var process = Find(owner.Pid);
        if (process is null || !IsSameProcess(process, owner))
        {
            File.Delete(path);
            return;
        }

        var session = Path.Combine(profile, owner.Session!);
        var executable = OperatingSystem.IsWindows() ? "runtime/tor.exe" : "bin/tor";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            PrivateStorage.RequireOwnerOnly(session);
            var store = new VerifiedFileStore(session);
            store.Verify(new(executable, owner.Sha256!));
            var expected = store.Resolve(executable);
            var actual = OperatingSystem.IsLinux() ? new FileInfo($"/proc/{process.Id}/exe").LinkTarget : process.MainModule?.FileName;
            if (!string.Equals(expected, actual, OperatingSystem.IsWindows() ?
                    StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("The previous process executable could not be verified.");

            var endpoint = store.Resolve("control-port");
            var cookiePath = store.Resolve("control-cookie");
            PrivateStorage.RequireOwnerOnlyFile(cookiePath);
            if (new FileInfo(endpoint).Length > 32 || new FileInfo(cookiePath).Length != 32)
                throw new InvalidDataException("The previous Tor control files are invalid.");
            var match = Regex.Match((await File.ReadAllTextAsync(endpoint, limit.Token).ConfigureAwait(false)).Trim(),
                @"\APORT=127\.0\.0\.1:([0-9]{1,5})\z");
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var port) || port is < 1 or > 65535 ||
                !(OperatingSystem.IsWindows() ? WindowsTcpOwner.OwnsListener(owner.Pid, port) :
                    linuxListener?.Invoke(owner.Pid, port) == true) || !IsSameProcess(process, owner))
                throw new InvalidDataException("The previous Tor control listener could not be verified.");

            await using var control = await TorControlClient.ConnectAsync(IPAddress.Loopback, port, limit.Token).ConfigureAwait(false);
            var cookie = await File.ReadAllBytesAsync(cookiePath, limit.Token).ConfigureAwait(false);
            try { await control.AuthenticateAsync(cookie, limit.Token).ConfigureAwait(false); }
            finally { CryptographicOperations.ZeroMemory(cookie); }
            if (IsSameProcess(process, owner)) await control.ShutdownAsync(limit.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or SocketException or
            UnauthorizedAccessException or InvalidOperationException or Win32Exception or OperationCanceledException or ChannelClosedException)
        {
            if (IsSameProcess(process, owner))
                throw new IOException("Manager could not safely reclaim the previous Tor session. Wait for it to exit and retry.", error);
        }
        File.Delete(path);
    }

    private static Process? Find(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
    }

    private static bool IsSameProcess(Process process, Owner owner)
    {
        try { return !process.HasExited && StartIdentity(process) == owner.Started; }
        catch (InvalidOperationException) { return false; }
        catch (FileNotFoundException) when (OperatingSystem.IsLinux()) { return false; }
        catch (DirectoryNotFoundException) when (OperatingSystem.IsLinux()) { return false; }
    }

    private static string StartIdentity(Process process)
    {
        if (!OperatingSystem.IsLinux()) return process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
        var stat = File.ReadAllText($"/proc/{process.Id}/stat");
        return stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19];
    }
}
