using System.Net.Sockets;
using System.Security.Authentication;
using Tor.Application;
using Tor.Control;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, action) => { action.Cancel = true; stop.Cancel(); };
var token = stop.Token;
try
{
    if (args is [] or ["--help"])
    {
        Console.WriteLine("tor-manager-cli device status | device pair | peer add LABEL ONION FINGERPRINT --confirmed | peer send LABEL TEXT | peer listen LABEL");
        return 0;
    }
    var directory = PicoDevice.DefaultProfile();
    if (args is ["--state-dir", var state, .. var remaining])
    {
        if (!Path.IsPathFullyQualified(state)) throw new ArgumentException("Use an absolute private state directory.");
        directory = Path.GetFullPath(state);
        args = remaining;
    }
    var contacts = new PeerProfileStore(directory);
    var board = new PicoDevice(directory, contacts);
    switch (args)
    {
        case ["device", "status"]:
            if (await board.FindAsync(token) is { } connected)
            {
                using var identity = OpenIdentity(contacts);
                Console.WriteLine($"Board connected | bootstrap: {connected.Status.Bootstrap?.ToString() ?? "waiting"} | {connected.Status.Onion ?? "onion pending"}");
                Console.WriteLine($"Local certificate fingerprint: {identity.Fingerprint}");
                return 0;
            }
            Console.WriteLine(board.IsPaired ? "Paired board disconnected." :
                PicoDevice.Discover().Count > 0 ? "USB device detected. Pair the board first." : "Board disconnected.");
            return 2;
        case ["device", "pair"]:
            Console.Write("Board pairing code: ");
            if (Console.IsInputRedirected) throw new InvalidOperationException("Enter the pairing code at an interactive terminal.");
            var code = new List<char>(129);
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (code.Count > 0) code.RemoveAt(code.Count - 1);
                }
                else if (code.Count < 129 && key.KeyChar is >= '!' and <= '~') code.Add(key.KeyChar);
            }
            Console.WriteLine();
            await board.PairAsync(new string(code.ToArray()), token);
            Console.WriteLine("Board paired.");
            return 0;
        case ["peer", "add", var label, var onion, var fingerprint, "--confirmed"]:
            using (var identity = contacts.OpenIdentity() ?? contacts.CreateIdentity())
            {
                contacts.Pair(identity, label, fingerprint, onion, comparedOverTrustedChannel: true);
                Console.WriteLine($"Contact added. Local certificate fingerprint: {identity.Fingerprint}");
            }
            return 0;
        case ["peer", "send", var receiver, var message]:
            using (var identity = OpenIdentity(contacts))
            {
                var peer = FindContact(contacts, identity, receiver);
                var address = OnionAddress.Parse(peer.Onion ?? throw new ArgumentException("This contact needs an onion address."));
                var delivery = contacts.OpenDelivery(identity, peer);
                var item = delivery.Enqueue(message);
                var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(TimeSpan.FromMinutes(3));
                try
                {
                    var transport = await WaitForBoardAsync(board, wait: false, attempt.Token);
                    await using var connection = await PeerConnection.ConnectAsync(transport, address,
                        identity, peer.Fingerprint, attempt.Token, PeerProtocol.Reliable);
                    var run = new ReliablePeerSession(connection, delivery, snapshot =>
                    {
                        if (snapshot.Outbox.Any(row => row.Id == item.Id && row.Status == PeerDeliveryStatus.Delivered))
                            acknowledged.TrySetResult();
                    }).RunAsync(attempt.Token);
                    var result = await Task.WhenAny(run, acknowledged.Task);
                    if (result == run) await run;
                    if (acknowledged.Task.IsCompleted)
                    {
                        Console.WriteLine("Delivered.");
                        attempt.Cancel();
                        try { await run; }
                        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
                        return 0;
                    }
                }
                catch (Exception error) when (IsConnectionFailure(error)) { }
                Console.WriteLine("Queued. Delivery has not been confirmed.");
                return 2;
            }
        case ["peer", "listen", var sender]:
            using (var identity = OpenIdentity(contacts))
            {
                var peer = FindContact(contacts, identity, sender);
                var delivery = contacts.OpenDelivery(identity, peer);
                var displayed = delivery.Snapshot().Inbox.Select(row => row.Id).ToHashSet();
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var transport = await WaitForBoardAsync(board, wait: true, token);
                        await using var host = await PeerHost.StartAsync(transport, identity, peer.Fingerprint, token, PeerProtocol.Reliable);
                        Console.WriteLine($"Listening on {host.Address.Host} | fingerprint: {identity.Fingerprint}");
                        await using var connection = await host.AcceptAsync(token);
                        await new ReliablePeerSession(connection, delivery, snapshot =>
                        {
                            foreach (var message in snapshot.Inbox.Where(row => displayed.Add(row.Id)))
                                Console.WriteLine(message.Text);
                        }).RunAsync(token);
                    }
                    catch (Exception error) when (IsConnectionFailure(error) && !token.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), token);
                    }
                }
            }
            return 0;
        default:
            throw new ArgumentException("Unknown command. Use --help.");
    }
}
catch (OperationCanceledException) when (token.IsCancellationRequested) { return 130; }
catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static PeerIdentity OpenIdentity(PeerProfileStore contacts) =>
    contacts.OpenIdentity() ?? throw new InvalidOperationException("Pair the board or add a contact first.");

static TrustedPeer FindContact(PeerProfileStore contacts, PeerIdentity identity, string label)
{
    var matches = contacts.ReadContacts(identity).Where(peer => !peer.Revoked && peer.Label == label).ToArray();
    return matches.Length == 1 ? matches[0] : throw new ArgumentException("Use the label of exactly one trusted contact.");
}

static async Task<PicoOnionTransport> WaitForBoardAsync(PicoDevice board, bool wait, CancellationToken token)
{
    do
    {
        if (await board.FindAsync(token) is { Status.Bootstrap: 100 } connected)
            return new PicoOnionTransport(board, connected.Endpoint, token);
        if (!wait) break;
        await Task.Delay(TimeSpan.FromSeconds(1), token);
    } while (!token.IsCancellationRequested);
    throw new IOException("The paired board is disconnected or Tor is still bootstrapping.");
}

static bool IsConnectionFailure(Exception error) =>
    error is IOException or SocketException or AuthenticationException or OperationCanceledException;
