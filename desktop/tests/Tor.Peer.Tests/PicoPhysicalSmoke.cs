using Tor.Application;
using Tor.Control;
using Tor.Core;

internal static partial class PublicTor
{
    internal static async Task RunPicoAsync(string boardProfile, string localProfile, string localPackage, string? pairingMarker = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = deadline.Token;
        PrivateStorage.CreateNewDirectory(localProfile);
        var nativeProfiles = new PeerProfileStore(localProfile);
        using var nativeIdentity = nativeProfiles.CreateIdentity();
        await using var native = CrossService(localPackage, localProfile);
        await native.StartOnlineAsync(PickPort(), token);
        var pid = await ReadyAsync(native, "native peer", token);
        string code;
        if (pairingMarker is not null)
        {
            var marker = Path.GetFullPath(pairingMarker);
            var directory = Path.GetDirectoryName(marker) ?? throw new CheckFailed("Missing pairing marker directory.");
            code = await ReadMarkerAsync(directory, Path.GetFileName(marker), token, 129);
            File.Delete(marker);
        }
        else code = await Console.In.ReadLineAsync(token) ?? throw new CheckFailed("Missing temporary board pairing code.");

        var profiles = new PeerProfileStore(boardProfile);
        var device = new PicoDevice(boardProfile, profiles);
        await device.PairAsync(code, token);
        using var boardIdentity = profiles.OpenIdentity() ?? throw new CheckFailed("Missing PC pairing identity.");
        Console.WriteLine("PASS paired physical PICO over USB with a pinned TLS certificate.");

        var board = await device.FindAsync(token);
        while (board?.Status is not { Bootstrap: 100, Onion: not null })
        {
            await Task.Delay(1000, token);
            board = await device.FindAsync(token);
        }
        Console.WriteLine("PASS reconnected to paired PICO and read authenticated 100% bootstrap and v3 service.");
        var boardTransport = new PicoOnionTransport(device, board.Value.Endpoint, token);
        await using var host = await PeerHost.StartAsync(boardTransport, boardIdentity, nativeIdentity.Fingerprint, token, PeerProtocol.Reliable);
        var localTransport = native.GetPeerTransport() ?? throw new CheckFailed("Missing native SOCKS transport.");
        var boardContact = profiles.Pair(boardIdentity, "Native peer", nativeIdentity.Fingerprint, null, true);
        var localContact = nativeProfiles.Pair(nativeIdentity, "PICO peer", boardIdentity.Fingerprint, host.Address.Host, true);
        var boardDelivery = profiles.OpenDelivery(boardIdentity, boardContact);
        var localDelivery = nativeProfiles.OpenDelivery(nativeIdentity, localContact);
        const string fromBoard = "physical PICO to native peer";
        const string fromLocal = "native peer to physical PICO";
        var a = boardDelivery.Enqueue(fromBoard);
        var b = localDelivery.Enqueue(fromLocal);
        var inbound = host.AcceptAsync(stage => Console.WriteLine($"PICO host: {stage}"), null, token);
        await using var outbound = await ConnectPicoAfterPublicationAsync(localTransport, host.Address,
            nativeIdentity, boardIdentity.Fingerprint, token);
        await using var accepted = await inbound;
        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receivedAtBoard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedAtLocal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var boardSession = new ReliablePeerSession(accepted, boardDelivery, snapshot =>
        {
            if (snapshot.Outbox.Any(row => row.Id == a.Id && row.Status == PeerDeliveryStatus.Delivered) &&
                snapshot.Inbox.Any(row => row.Text == fromLocal))
                receivedAtBoard.TrySetResult();
        }).RunAsync(exchange.Token);
        var nativeSession = new ReliablePeerSession(outbound, localDelivery, snapshot =>
        {
            if (snapshot.Outbox.Any(row => row.Id == b.Id && row.Status == PeerDeliveryStatus.Delivered) &&
                snapshot.Inbox.Any(row => row.Text == fromBoard))
                receivedAtLocal.TrySetResult();
        }).RunAsync(exchange.Token);
        try
        {
            var verified = Task.WhenAll(receivedAtBoard.Task, receivedAtLocal.Task).WaitAsync(token);
            await await Task.WhenAny(verified, boardSession, nativeSession);
            Check.That(verified.IsCompletedSuccessfully, "Peer session ended before both authenticated acknowledgements.");
            Console.WriteLine("PASS physical PICO and native Tor exchanged exact text and delivery ACKs in both directions.");
        }
        finally
        {
            await exchange.CancelAsync();
            try { await Task.WhenAll(boardSession, nativeSession); }
            catch (OperationCanceledException) when (exchange.IsCancellationRequested) { }
        }
        await StopVerifiedAsync(native, pid, token);
    }

    private static async Task<PeerConnection> ConnectPicoAfterPublicationAsync(IOnionPeerTransport tor, OnionAddress address,
        PeerIdentity identity, string fingerprint, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var stream = await tor.ConnectAsync(address, token);
                Console.WriteLine($"Native peer: {PeerHandshakeStage.ClientSocksEstablished}");
                return await PeerConnection.AuthenticateAsync(stream, identity, PeerIdentity.ParseFingerprint(fingerprint),
                    false, tor.Lifetime, token, PeerProtocol.Reliable, stage => Console.WriteLine($"Native peer: {stage}"));
            }
            catch (Socks5ConnectException error) when (attempt < 8 && !token.IsCancellationRequested)
            {
                Console.WriteLine($"PICO Onion Service connect retry {attempt + 1}: SOCKS reply {error.ReplyCode}.");
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
    }
}
