using System.Net;
using System.Net.Sockets;
using Tor.Control;

namespace Tor.Application;

public sealed class PicoOnionTransport(PicoDevice device, IPEndPoint endpoint, CancellationToken lifetime) : IOnionPeerTransport
{
    public CancellationToken Lifetime => lifetime;
    private CancellationTokenSource? hosting;
    private Task? accept;
    private OnionAddress? hosted;
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<Stream> ConnectAsync(OnionAddress address, CancellationToken token)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        operation.CancelAfter(TimeSpan.FromSeconds(140));
        return await device.OpenTunnelAsync(endpoint, "CONNECT " + address.Host, operation.Token).ConfigureAwait(false)
            ?? throw new IOException("The board did not open a Tor stream.");
    }

    public async Task<OnionAddress> HostAsync(int loopbackPort, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lifetime.ThrowIfCancellationRequested();
            if (hosting is not null) throw new InvalidOperationException("This application is already hosting on the board.");
            var status = await device.ReadStatusAsync(endpoint, token).ConfigureAwait(false);
            if (status is not { Bootstrap: 100, Onion: { } onion }) throw new IOException("The board onion service is not ready.");
            hosted = OnionAddress.Parse(onion);
            hosting = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            accept = Task.WhenAll(AcceptAsync(loopbackPort, hosting.Token), AcceptAsync(loopbackPort, hosting.Token));
            return hosted;
        }
        finally { gate.Release(); }
    }

    public async Task RemoveAsync(OnionAddress address)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (hosting is null || address != hosted) return;
            await hosting.CancelAsync().ConfigureAwait(false);
            try { await accept!.ConfigureAwait(false); }
            catch (OperationCanceledException) when (hosting.IsCancellationRequested) { }
            finally
            {
                hosting.Dispose();
                hosting = null;
                accept = null;
                hosted = null;
            }
        }
        finally { gate.Release(); }
    }

    public async Task WaitForPublicationAsync(OnionAddress address, CancellationToken token)
    {
        await using var probe = await ConnectAsync(address, token).ConfigureAwait(false);
    }

    private async Task AcceptAsync(int loopbackPort, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(TimeSpan.FromSeconds(12));
                await using var inbound = await device.OpenTunnelAsync(endpoint, "ACCEPT", wait.Token).ConfigureAwait(false);
                if (inbound is null) continue;
                using var local = new TcpClient(AddressFamily.InterNetwork);
                await local.ConnectAsync(IPAddress.Loopback, loopbackPort, token).ConfigureAwait(false);
                await using var stream = local.GetStream();
                using var copy = CancellationTokenSource.CreateLinkedTokenSource(token);
                async Task CopyAsync(Stream from, Stream to, Func<Task> halfClose)
                {
                    try
                    {
                        await from.CopyToAsync(to, copy.Token).ConfigureAwait(false);
                        await halfClose().ConfigureAwait(false);
                        copy.CancelAfter(TimeSpan.FromMinutes(1));
                    }
                    catch { await copy.CancelAsync().ConfigureAwait(false); throw; }
                }
                await Task.WhenAll(CopyAsync(inbound, stream, () =>
                    {
                        local.Client.Shutdown(SocketShutdown.Send);
                        return Task.CompletedTask;
                    }),
                    CopyAsync(stream, inbound, inbound.ShutdownAsync)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                if (!token.IsCancellationRequested) await Task.Delay(250, token).ConfigureAwait(false);
            }
        }
    }
}
