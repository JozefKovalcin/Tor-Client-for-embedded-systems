using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Text.Json;
using Tor.Control;

namespace Tor.Application;

public sealed class PicoTorService(PicoDevice device) : IPeerTorService
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource stopping = new();
    private CancellationTokenSource? attached;
    private PicoOnionTransport? transport;
    private IPEndPoint? endpoint;
    private volatile OfflineTorSnapshot snapshot = View(null, "Connect the PICO USB cable.");

    public OfflineTorSnapshot Snapshot => snapshot;
    public PicoDevice Device => device;

    public IOnionPeerTransport? GetPeerTransport() => Volatile.Read(ref transport);

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        await gate.WaitAsync(operation.Token).ConfigureAwait(false);
        try
        {
            var found = await device.FindAsync(operation.Token).ConfigureAwait(false);
            if (found is { } connected)
            {
                if (connected.Status is { Bootstrap: 100, Onion: not null } && connected.Status.Ethernet)
                {
                    if (endpoint is null || !endpoint.Equals(connected.Endpoint))
                    {
                        Disconnect();
                        endpoint = connected.Endpoint;
                        attached = new CancellationTokenSource();
                        Volatile.Write(ref transport, new PicoOnionTransport(device, endpoint, attached.Token));
                    }
                }
                else Disconnect();
                snapshot = View(connected.Status, connected.Status.Ethernet ? null : "The board is waiting for Ethernet.");
                return;
            }
            Disconnect();
            snapshot = View(null, device.IsPaired ? "Paired board disconnected." :
                PicoDevice.Discover().Count == 0 ? "Connect the PICO USB cable." : "USB detected. Enter the board pairing code.");
        }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or
            InvalidOperationException or UnauthorizedAccessException or JsonException or FormatException)
        {
            Disconnect();
            snapshot = View(null, "The board or its private credentials could not be verified.");
        }
        finally { gate.Release(); }
    }

    public async IAsyncEnumerable<OfflineTorSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            await RefreshAsync(operation.Token).ConfigureAwait(false);
            yield return Snapshot;
        } while (await timer.WaitForNextTickAsync(operation.Token).ConfigureAwait(false));
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => RefreshAsync(cancellationToken);
    public Task StopAsync(CancellationToken cancellationToken = default) => RefreshAsync(cancellationToken);
    public Task StartOnlineAsync(int socksPort, CancellationToken cancellationToken = default) => RefreshAsync(cancellationToken);
    public Task RestartOnlineAsync(int socksPort, CancellationToken cancellationToken = default) => RefreshAsync(cancellationToken);
    public Task<OnlineActionResult> RequestNewIdentityAsync(CancellationToken cancellationToken = default) => Unavailable();
    public Task<OnlineActionResult> CheckConnectivityAsync(CancellationToken cancellationToken = default) => Unavailable();

    private static Task<OnlineActionResult> Unavailable() =>
        Task.FromResult(new OnlineActionResult(OnlineActionStatus.Unavailable, "The board manages its Tor service."));

    private static OfflineTorSnapshot View(PicoStatus? status, string? message)
    {
        var ready = status is { Bootstrap: 100, Onion: not null, Ethernet: true };
        return new OfflineTorSnapshot(status is null ? RuntimePackageStatus.Unchecked : RuntimePackageStatus.Available,
            ready ? TorSessionStatus.RunningOnline : status is null ? TorSessionStatus.Stopped : TorSessionStatus.BootstrappingOnline,
            status is null ? TorControlStatus.Disconnected : TorControlStatus.Authenticated,
            null, status?.Bootstrap, null, message, null, [], [], false, false,
            new OnlineTorSnapshot(0, null, null, ready, ready));
    }

    private void Disconnect()
    {
        Volatile.Write(ref transport, null);
        endpoint = null;
        attached?.Cancel();
        attached?.Dispose();
        attached = null;
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        await gate.WaitAsync().ConfigureAwait(false);
        try { Disconnect(); }
        finally { gate.Release(); }
        stopping.Dispose();
    }
}
