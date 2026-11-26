using System.Diagnostics;
using Tor.Application;
using Tor.Control;
using Tor.Core;

internal static partial class PublicTor
{
    internal static async Task RunPicoAsync(string boardProfile, string localProfile, string localPackage,
        string? pairingMarker = null, string? cli = null, bool useGui = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var token = deadline.Token;
        PrivateStorage.CreateNewDirectory(localProfile);
        var nativeProfiles = new PeerProfileStore(localProfile);
        using var nativeIdentity = nativeProfiles.CreateIdentity();
        await using var native = CrossService(localPackage, localProfile);
        await native.StartOnlineAsync(PickPort(), token);
        var pid = await ReadyAsync(native, "native peer", token);
        var profiles = new PeerProfileStore(boardProfile);
        var device = new PicoDevice(boardProfile, profiles);
        if (cli is null || pairingMarker is not null)
        {
            string code;
            if (pairingMarker is not null)
            {
                var marker = Path.GetFullPath(pairingMarker);
                var directory = Path.GetDirectoryName(marker) ?? throw new CheckFailed("Missing pairing marker directory.");
                code = await ReadMarkerAsync(directory, Path.GetFileName(marker), token, 129);
                File.Delete(marker);
            }
            else code = await Console.In.ReadLineAsync(token) ?? throw new CheckFailed("Missing temporary board pairing code.");
            await device.PairAsync(code, token);
            Console.WriteLine("PASS paired physical PICO over USB with a pinned TLS certificate.");
        }
        else Check.That(device.IsPaired, "The repeat CLI test requires a paired board profile.");
        using var boardIdentity = profiles.OpenIdentity() ?? throw new CheckFailed("Missing PC pairing identity.");

        var board = await device.FindAsync(token);
        while (board?.Status is not { Bootstrap: 100, Onion: not null })
        {
            await Task.Delay(1000, token);
            board = await device.FindAsync(token);
        }
        Console.WriteLine("PASS reconnected to paired PICO and read authenticated 100% bootstrap and v3 service.");
        var localTransport = native.GetPeerTransport() ?? throw new CheckFailed("Missing native SOCKS transport.");
        if (cli is not null)
        {
            await VerifyPicoSendAsync(cli, boardProfile, nativeProfiles, localTransport, nativeIdentity, boardIdentity, useGui, token);
            await StopVerifiedAsync(native, pid, token);
            return;
        }
        var boardTransport = new PicoOnionTransport(device, board.Value.Endpoint, token);
        await using var host = await PeerHost.StartAsync(boardTransport, boardIdentity, nativeIdentity.Fingerprint, token, PeerProtocol.Reliable);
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

    private static async Task VerifyPicoSendAsync(string cli, string boardProfile, PeerProfileStore nativeProfiles,
        IOnionPeerTransport localTransport, PeerIdentity nativeIdentity, PeerIdentity boardIdentity, bool useGui, CancellationToken token)
    {
        string label = "Native CLI receiver " + nativeIdentity.Fingerprint[..8];
        string message = useGui ? "physical PICO packaged GUI delivery" : "physical PICO packaged CLI delivery";
        var contact = nativeProfiles.Pair(nativeIdentity, "PICO CLI", boardIdentity.Fingerprint, null, true);
        var delivery = nativeProfiles.OpenDelivery(nativeIdentity, contact);
        await using var host = await PeerHost.StartAsync(localTransport, nativeIdentity, boardIdentity.Fingerprint,
            token, PeerProtocol.Reliable);
        using var publication = CancellationTokenSource.CreateLinkedTokenSource(token);
        publication.CancelAfter(TimeSpan.FromSeconds(130));
        await host.WaitForPublicationAsync(publication.Token);
        Check.That(await RunCliAsync("peer", "add", label, host.Address.Host, nativeIdentity.Fingerprint, "--confirmed")
            is { ExitCode: 0 }, "Packaged CLI failed to add the receiver.");
        using var listener = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receive = ReceiveAsync();
        try
        {
            if (useGui)
            {
                Console.WriteLine($"GUI_READY contact '{label}', message '{message}'");
                var confirmed = ReadMarkerAsync(boardProfile, "gui-receipt", token);
                await await Task.WhenAny(receive, confirmed);
                Check.That(confirmed.IsCompletedSuccessfully && await confirmed == "delivered" &&
                    delivery.Snapshot().Inbox.Any(item => item.Text == message),
                    "Packaged GUI and native receiver did not both confirm exact delivery through PICO Tor.");
                Console.WriteLine("PASS packaged GUI displayed delivery after the physical PICO peer received the exact message.");
                return;
            }
            var result = await RunCliAsync("peer", "send", label, message);
            bool delivered = result.Output.Trim() == "Delivered.";
            bool received = delivery.Snapshot().Inbox.Any(item => item.Text == message);
            Check.That(result.ExitCode == 0 && delivered && received,
                $"Packaged CLI delivery failed (exit {result.ExitCode}, sender ACK {delivered}, receiver payload {received}).");
            Console.WriteLine("PASS packaged CLI added a contact and sent exact text through physical PICO with a delivery ACK.");
        }
        finally
        {
            await listener.CancelAsync();
            try { await receive; }
            catch (OperationCanceledException) when (listener.IsCancellationRequested) { }
        }

        async Task ReceiveAsync()
        {
            await using var peer = await host.AcceptAsync(stage => Console.WriteLine($"Native CLI receiver: {stage}"), null, listener.Token);
            await new ReliablePeerSession(peer, delivery, static _ => { }).RunAsync(listener.Token);
        }

        async Task<(int ExitCode, string Output)> RunCliAsync(params string[] argv)
        {
            var start = new ProcessStartInfo(cli) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (string argument in new[] { "--state-dir", boardProfile }.Concat(argv)) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new CheckFailed("Packaged CLI did not start.");
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(token);
                await process.WaitForExitAsync(token);
                return (process.ExitCode, await output);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
        }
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
