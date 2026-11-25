using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Tor.Control;
using Tor.Core;

namespace Tor.Application;

public sealed record PicoStatus(string? Onion, int? Bootstrap, bool Ethernet);

public sealed class PicoDevice(string profile, PeerProfileStore peers)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int Port = 17443;
    private readonly string pinPath = Path.Combine(profile, "pico-board.sha256");

    public static string DefaultProfile()
    {
        var local = Environment.GetFolderPath(OperatingSystem.IsLinux()
            ? Environment.SpecialFolder.UserProfile : Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local)) throw new IOException("Per-user application data is unavailable.");
        return Path.Combine(local, OperatingSystem.IsLinux() ? ".tor-manager" : "TorManagerOffline");
    }

    public static IReadOnlyList<IPEndPoint> Discover()
    {
        var found = new List<IPEndPoint>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || !IsNcm(nic)) continue;
            int? index = nic.GetIPProperties().GetIPv6Properties()?.Index;
            if (index is > 0)
                found.Add(new IPEndPoint(new IPAddress(IPAddress.Parse("fe80::70:6f:1").GetAddressBytes(), index.Value), Port));
        }
        return found;
    }

    private static bool IsNcm(NetworkInterface nic)
    {
        if (OperatingSystem.IsWindows()) return nic.Description.StartsWith("UsbNcm Host Device", StringComparison.OrdinalIgnoreCase);
        if (!OperatingSystem.IsLinux()) return false;
        var driver = Path.Combine("/sys/class/net", nic.Name, "device", "driver");
        try { return Directory.ResolveLinkTarget(driver, returnFinalTarget: false)?.Name == "cdc_ncm"; }
        catch (IOException) { return false; }
    }

    public bool IsPaired => ReadPin() is not null;

    public async Task PairAsync(string code, CancellationToken token)
    {
        var fields = code.Trim().Split('.');
        if (fields.Length != 2 || !IsHash(fields[0]) || !IsHash(fields[1]))
            throw new ArgumentException("Enter the complete pairing code supplied with the board.");
        if (ReadPin() is { } existing && !existing.Equals(fields[0], StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A different board is already paired to this profile.");
        using var identity = peers.OpenIdentity() ?? peers.CreateIdentity();
        foreach (var endpoint in Discover())
        {
            try
            {
                await using var session = await RequestAsync(endpoint, fields[0], identity, "PAIR " + fields[1], token).ConfigureAwait(false);
                if (await ReadReplyAsync(session, token).ConfigureAwait(false) != "OK")
                    throw new InvalidOperationException("The board rejected the pairing code.");
                SavePin(fields[0]);
                return;
            }
            catch (Exception error) when (IsUnavailable(error, token)) { }
        }
        throw new IOException("The board matching this code was not found on USB.");
    }

    public async Task<(IPEndPoint Endpoint, PicoStatus Status)?> FindAsync(CancellationToken token)
    {
        if (ReadPin() is not { } pin) return null;
        using var identity = peers.OpenIdentity() ?? throw new InvalidOperationException("The paired PC identity is unavailable.");
        foreach (var endpoint in Discover())
        {
            try { return (endpoint, await ReadStatusAsync(endpoint, pin, identity, token).ConfigureAwait(false)); }
            catch (Exception error) when (IsUnavailable(error, token)) { }
        }
        return null;
    }

    internal async Task<PicoStatus> ReadStatusAsync(IPEndPoint endpoint, CancellationToken token)
    {
        using var identity = peers.OpenIdentity() ?? throw new InvalidOperationException("The paired PC identity is unavailable.");
        return await ReadStatusAsync(endpoint, ReadPin() ?? throw new InvalidOperationException("Pair the board first."), identity, token)
            .ConfigureAwait(false);
    }

    private static async Task<PicoStatus> ReadStatusAsync(IPEndPoint endpoint, string pin, PeerIdentity identity, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        await using var session = await RequestAsync(endpoint, pin, identity, "STATUS", budget.Token).ConfigureAwait(false);
        var reply = await ReadReplyAsync(session, budget.Token).ConfigureAwait(false);
        if (!reply.StartsWith('{')) throw new AuthenticationException("The board rejected this PC.");
        var status = JsonSerializer.Deserialize<PicoStatus>(reply, Json) ?? throw new InvalidDataException("Missing board status.");
        if (status.Bootstrap is < 0 or > 100) throw new InvalidDataException("Invalid board bootstrap status.");
        if (status.Onion is not null) _ = OnionAddress.Parse(status.Onion);
        return status;
    }

    internal async Task<SslStream?> OpenTunnelAsync(IPEndPoint endpoint, string command, CancellationToken token)
    {
        using var identity = peers.OpenIdentity() ?? throw new InvalidOperationException("The paired PC identity is unavailable.");
        var session = await RequestAsync(endpoint, ReadPin() ?? throw new InvalidOperationException("Pair the board first."),
            identity, command, token).ConfigureAwait(false);
        try
        {
            var response = await ReadReplyAsync(session, token).ConfigureAwait(false);
            if (response == "OK") return session;
            if (command == "ACCEPT" && response == "ERR idle")
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            throw new IOException("The board could not open a Tor stream.");
        }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal static async Task<SslStream> RequestAsync(IPEndPoint endpoint, string pin, PeerIdentity identity, string command,
        CancellationToken token)
    {
        var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
        SslStream? session = null;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(3));
            await socket.ConnectAsync(endpoint, budget.Token).ConfigureAwait(false);
            session = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
            byte[] fingerprint = Convert.FromHexString(pin);
            await session.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "tor-pico.invalid",
                ClientCertificates = new X509CertificateCollection { identity.Certificate },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => identity.Certificate,
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert is X509Certificate2 remote &&
                    remote.NotBefore.ToUniversalTime() <= DateTime.UtcNow && remote.NotAfter.ToUniversalTime() >= DateTime.UtcNow &&
                    CryptographicOperations.FixedTimeEquals(remote.GetCertHash(HashAlgorithmName.SHA256), fingerprint),
                CertificateChainPolicy = new() { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck },
                EnabledSslProtocols = SslProtocols.Tls13,
                AllowTlsResume = false
            }, budget.Token).ConfigureAwait(false);
            if (!session.IsMutuallyAuthenticated) throw new AuthenticationException("The board did not negotiate mutual TLS.");
            await session.WriteAsync(Encoding.ASCII.GetBytes(command + "\n"), budget.Token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            else socket.Dispose();
            throw;
        }
    }

    internal static async Task<string> ReadReplyAsync(Stream stream, CancellationToken token)
    {
        var line = new byte[256];
        for (int offset = 0; offset < line.Length; offset++)
        {
            if (await stream.ReadAsync(line.AsMemory(offset, 1), token).ConfigureAwait(false) == 0)
                throw new EndOfStreamException();
            if (line[offset] == (byte)'\n') return Encoding.ASCII.GetString(line, 0, offset);
            if (line[offset] is < 32 or > 126) throw new InvalidDataException("Invalid board response.");
        }
        throw new InvalidDataException("Board response exceeded its size limit.");
    }

    private string? ReadPin()
    {
        try { _ = File.GetAttributes(pinPath); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        PrivateStorage.RequireOwnerOnlyFile(pinPath);
        if (new FileInfo(pinPath).Length != 64) throw new InvalidDataException("Invalid board credential.");
        var pin = File.ReadAllText(pinPath);
        return IsHash(pin) ? pin : throw new InvalidDataException("Invalid board credential.");
    }

    private void SavePin(string pin)
    {
        using var gate = PrivateStorage.OpenPrivateFile(pinPath + ".lock", FileMode.OpenOrCreate);
        if (ReadPin() is { } existing)
        {
            if (!existing.Equals(pin, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("A different board was paired.");
            return;
        }
        var temp = pinPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = PrivateStorage.OpenPrivateFile(temp, FileMode.CreateNew))
            {
                file.Write(Encoding.ASCII.GetBytes(pin));
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, pinPath);
        }
        finally { File.Delete(temp); }
    }

    private static bool IsHash(string hash) => hash.Length == 64 && hash.All(char.IsAsciiHexDigit);

    private static bool IsUnavailable(Exception error, CancellationToken token) => !token.IsCancellationRequested &&
        error is IOException or SocketException or AuthenticationException or OperationCanceledException;
}
