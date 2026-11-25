using System.Net.Sockets;
using System.Security.Authentication;
using Tor.Application;
using Tor.Control;
using Tor.Core;

internal static partial class PublicTor
{
    internal static async Task RunCrossPlatformAsync(string role, string package, string state, string coordination)
    {
        Check.That(Path.IsPathFullyQualified(package) && Path.IsPathFullyQualified(state) &&
            Path.IsPathFullyQualified(coordination), "Use explicit absolute fixture paths.");
        PrivateStorage.CreateNewDirectory(state);
        using var overall = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var token = overall.Token;
        var profiles = new PeerProfileStore(state);
        using var identity = profiles.CreateIdentity();
        Publish(coordination, role + "-pin", identity.Fingerprint);
        var remotePin = await ReadMarkerAsync(coordination, role == "host" ? "client-pin" : "host-pin", token);
        profiles.Pair(identity, "Cross-platform fixture", remotePin, null, comparedOverTrustedChannel: true);
        int port = PickPort();

        if (role == "host")
        {
            using (var first = profiles.OpenIdentity())
                Check.That(first?.Fingerprint == identity.Fingerprint, "Host TLS identity could not be reopened.");
            OnionAddress? persisted = null;
            for (int round = 0; round < 2; round++)
            {
                await using var host = CrossService(package, state);
                await host.StartOnlineAsync(port, token);
                int pid = await ReadyAsync(host, "host", token);
                using var reopened = new PeerProfileStore(state).OpenIdentity();
                Check.That(reopened?.Fingerprint == identity.Fingerprint, "Restart changed the host TLS identity.");
                var store = new HostedOnionStore(state);
                Check.That(store.ReadAddress() == persisted, "The host did not reopen its saved onion key.");
                var transport = host.GetPeerTransport() as IPersistentOnionPeerTransport
                    ?? throw new CheckFailed("The host transport could not provide saved onion hosting.");
                await using (var onion = await PeerHost.StartAsync(transport, reopened!, remotePin, token,
                    register: (target, cancellation) => store.RegisterAsync(transport, target,
                        round == 0 ? HostingIdentityAction.Create : HostingIdentityAction.Restore, persisted, cancellation)))
                {
                    persisted ??= onion.Address;
                    Check.That(onion.Address == persisted, "Host restart returned a different address.");
                    await CheckPublicationAsync(onion, round == 0 ? "initial" : "restored", token);
                    Publish(coordination, "onion-" + round, onion.Address.Host);
                    await CrossExchangeAsync(round, cancellation => onion.AcceptAsync(cancellation), isHost: true, token);
                    Publish(coordination, "host-receipt-" + round, "verified");
                }
                await StopVerifiedAsync(host, pid, token);
            }
        }
        else
        {
            await using var client = CrossService(package, state);
            await client.StartOnlineAsync(port, token);
            int pid = await ReadyAsync(client, "client", token);
            OnionAddress? first = null;
            for (int round = 0; round < 2; round++)
            {
                var address = OnionAddress.Parse(await ReadMarkerAsync(coordination, "onion-" + round, token));
                first ??= address;
                Check.That(address == first && client.Snapshot.ProcessId == pid, "The restarted peer changed identity or client Tor was replaced.");
                var transport = client.GetPeerTransport() ?? throw new CheckFailed("Client SOCKS transport unavailable.");
                await CrossExchangeAsync(round, cancellation => PeerConnection.ConnectAsync(transport, address,
                    identity, remotePin, cancellation), isHost: false, token);
                // Keep the originating Tor alive until the host has read the close frame.
                Check.That(await ReadMarkerAsync(coordination, "host-receipt-" + round, token) == "verified",
                    "The host did not confirm the exchange and authenticated close.");
            }
            await StopVerifiedAsync(client, pid, token);
        }
        Console.WriteLine("PASS cross-platform public exchange, same identity after restart, and owned Tor exit 0.");
    }

    private static OfflineTorService CrossService(string package, string state) => OperatingSystem.IsWindows()
        ? OfflineTorService.CreateWindows(package, state)
        : OperatingSystem.IsLinux() ? OfflineTorService.CreateLinux(package, state)
        : throw new PlatformNotSupportedException();

    private static async Task CrossExchangeAsync(int round, Func<CancellationToken, Task<PeerConnection>> connect,
        bool isHost, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(190));
            var stage = "connect";
            try
            {
                await using var peer = await connect(deadline.Token);
                stage = "transfer";
                var content = new string(isHost ? 'H' : 'C', 4096) + round;
                var other = new string(isHost ? 'C' : 'H', 4096) + round;
                await peer.SendAsync(content, deadline.Token);
                Check.That(await peer.ReceiveAsync(deadline.Token) == other, "Payload integrity mismatch.");
                stage = "authenticated close";
                if (!isHost) await peer.CloseAsync();
                else Check.That(await peer.ReceiveAsync(deadline.Token) is null, "The client did not complete the authenticated close.");
                Console.WriteLine($"PASS round {round + 1} mutual TLS and exact payload in both directions.");
                return;
            }
            catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException)
            {
                Console.WriteLine($"Round {round + 1} {stage} attempt {attempt + 1} failed ({FailureCode(error)}).");
                if (attempt != 0 || token.IsCancellationRequested) throw;
            }
        }
    }

    private static void Publish(string channel, string name, string value)
    {
        var path = Path.Combine(channel, name);
        File.WriteAllText(path + ".pending", value);
        File.Move(path + ".pending", path);
    }

    private static async Task<string> ReadMarkerAsync(string channel, string name, CancellationToken token, int maximumLength = 128)
    {
        var path = Path.Combine(channel, name);
        while (!File.Exists(path)) await Task.Delay(100, token);
        if (new FileInfo(path).Length > maximumLength) throw new CheckFailed("Invalid coordination marker.");
        return await File.ReadAllTextAsync(path, token);
    }
}
