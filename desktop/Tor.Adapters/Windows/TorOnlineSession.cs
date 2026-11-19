using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Tor.Control;
using Tor.Core;

namespace Tor.Adapters.Windows;

/// <summary>Authenticated online lifecycle shared by the native process adapters.</summary>
public sealed class TorOnlineSession(TorControlClient control, int processId, Task completion,
    int socksPort, CancellationToken token, Func<int, int, bool> ownsListener,
    Func<int, int, IPEndPoint, bool> ownsPeer) : ITorOnlineActions
{
    private static readonly TimeSpan BootstrapDeadline = TimeSpan.FromMinutes(3);
    private readonly TorControlClient control = control;
    private readonly int processId = processId;
    private readonly Task completion = completion;
    private readonly Func<int, int, bool> ownsListener = ownsListener;
    private readonly Func<int, int, IPEndPoint, bool> ownsPeer = ownsPeer;
    private readonly int SocksPort = socksPort;
    private readonly CancellationToken Token = token;
    private readonly SemaphoreSlim IdentityGate = new(1, 1);
    private volatile bool Ready;
    private int ProbeRunning;

    public async Task<NewIdentityResult?> RequestNewIdentityAsync(CancellationToken token)
    {
        var current = this;
        if (!current.Ready || current.completion.IsCompleted) return null;
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(token, current.Token);
        if (combined.IsCancellationRequested || !await current.IdentityGate.WaitAsync(0, combined.Token).ConfigureAwait(false))
            return null;
        try
        {
            if (combined.IsCancellationRequested) return null;
            return await current.control.RequestNewIdentityAsync(combined.Token).ConfigureAwait(false);
        }
        finally { current.IdentityGate.Release(); }
    }

    public async Task<Socks5ConnectivityResult?> CheckConnectivityAsync(CancellationToken token)
    {
        var current = this;
        if (!current.Ready || current.completion.IsCompleted ||
            Interlocked.Exchange(ref current.ProbeRunning, 1) != 0) return null;
        try
        {
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(token, current.Token);
            if (combined.IsCancellationRequested) return null;
            var pid = current.processId;
            return await Socks5ConnectivityProbe.CheckAsync(new(IPAddress.Loopback, current.SocksPort), combined.Token,
                client => !current.completion.IsCompleted && !combined.IsCancellationRequested &&
                          current.ownsPeer(pid, current.SocksPort, client)).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref current.ProbeRunning, 0); }
    }

    public IOnionPeerTransport? GetPeerTransport()
    {
        var current = this;
        return current.Ready && !current.Token.IsCancellationRequested &&
               !current.completion.IsCompleted ? new PeerTransport(current) : null;
    }

    private sealed class PeerTransport(TorOnlineSession current) :
        IPersistentOnionPeerTransport, IOwnedOnionPeerListener, IOnionDescriptorDiagnostics
    {
        public CancellationToken Lifetime => current.Token;

        public Task<OnionAddress> HostAsync(int loopbackPort, CancellationToken token) =>
            RegisterAsync(ct => current.control.AddOnionAsync(loopbackPort, ct), token);

        public Task<(OnionAddress Address, OnionServiceKey Key)> GenerateHostAsync(int loopbackPort, CancellationToken token) =>
            RegisterAsync(ct => current.control.GenerateOnionAsync(loopbackPort, ct), token);

        public Task<OnionAddress> RestoreHostAsync(int loopbackPort, OnionAddress address, OnionServiceKey key, CancellationToken token) =>
            RegisterAsync(ct => current.control.RestoreOnionAsync(loopbackPort, address, key, ct), token);

        private async Task<T> RegisterAsync<T>(Func<CancellationToken, Task<T>> register, CancellationToken token)
        {
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime);
            await current.IdentityGate.WaitAsync(combined.Token).ConfigureAwait(false);
            try
            {
                await current.control.SubscribeOnionPublicationAsync(combined.Token).ConfigureAwait(false);
                return await register(combined.Token).ConfigureAwait(false);
            }
            finally { current.IdentityGate.Release(); }
        }

        public async Task RemoveAsync(OnionAddress address)
        {
            if (Lifetime.IsCancellationRequested) return;
            await current.IdentityGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!Lifetime.IsCancellationRequested) await current.control.DeleteOnionAsync(address).ConfigureAwait(false);
            }
            finally { current.IdentityGate.Release(); }
        }

        public Task WaitForPublicationAsync(OnionAddress address, CancellationToken token) =>
            current.control.WaitForOnionPublicationAsync(address, token);

        public Task<OnionDescriptorObservation> ObserveDescriptorAsync(OnionAddress address, CancellationToken token) =>
            current.control.ObserveDescriptorAsync(address, token);

        public bool OwnsIncomingConnection(IPEndPoint listener, IPEndPoint peer) =>
            peer.Address.Equals(IPAddress.Loopback) &&
            !Lifetime.IsCancellationRequested && !current.completion.IsCompleted &&
            current.ownsPeer(current.processId, peer.Port, listener);

        public async Task<Stream> ConnectAsync(OnionAddress address, CancellationToken token)
        {
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime);
            combined.CancelAfter(TimeSpan.FromSeconds(175));
            var pid = current.processId;
            Task<Stream> Connect(bool isolate = false) =>
                OnionSocksConnection.ConnectAsync(new(IPAddress.Loopback, current.SocksPort), address,
                    peer => !combined.IsCancellationRequested && current.Ready && !current.completion.IsCompleted &&
                            current.ownsPeer(pid, current.SocksPort, peer), combined.Token, isolate);
            try
            {
                try { return await Connect().ConfigureAwait(false); }
                catch (IOException error) when (!combined.IsCancellationRequested && ShouldRefreshOnionDescriptor(error))
                {
                    if (!await current.control.RefreshOnionDescriptorAsync(address, combined.Token).ConfigureAwait(false))
                        throw;
                    return await Connect(isolate: true).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (combined.IsCancellationRequested &&
                !token.IsCancellationRequested && !Lifetime.IsCancellationRequested)
            {
                throw new OnionSocksTimeoutException(OnionSocksPhase.RecoveryBudget);
            }
        }
    }

    // Tor maps its native stream timeout to the standard SOCKS TTL-expired reply.
    internal static bool ShouldRefreshOnionDescriptor(IOException error) =>
        error is OnionSocksTimeoutException { Phase: OnionSocksPhase.OnionConnect } or
            Socks5ConnectException { ReplyCode: 0x06 or 0xF0 or 0xF2 or 0xF3 or 0xF7 };

    public async Task MonitorAsync(TaskExecutionContext context, Action<TorRuntimeObservation>? observe)
    {
        var current = this;
        var control = current.control;
        var pid = current.processId;
        var clock = Stopwatch.StartNew();
        int? lastPercent = null;
        TorRuntimeObservation? previous = null;
        try
        {
            while (true)
            {
                current.Token.ThrowIfCancellationRequested();
                var status = await control.GetOnlineStatusAsync().ConfigureAwait(false);
                current.Token.ThrowIfCancellationRequested();
                var listener = new IPEndPoint(IPAddress.Loopback, current.SocksPort);
                if (status.SocksListeners.Count != 1 || !status.SocksListeners[0].Equals(listener) ||
                    !current.ownsListener(pid, current.SocksPort))
                    throw new Failure(WindowsTorFailure.UnverifiedSocksListener);

                var bootstrap = control.LatestBootstrap;
                bool wasReady = current.Ready;
                current.Ready = bootstrap?.Percent == 100 && status.CircuitEstablished == true;
                var warning = WarningText(bootstrap?.Warning) ?? (bootstrap?.Percent == 100 && status.CircuitEstablished == false
                    ? "No usable Tor circuit is currently established." : null);
                var measurement = new TorRuntimeObservation(pid, true, BootstrapPercent: bootstrap?.Percent, BootstrapTag: bootstrap?.Tag,
                    Online: new(current.SocksPort, status.TorVersion, status.CircuitEstablished, warning));
                if (measurement != previous) observe?.Invoke(measurement);
                if (previous is null || lastPercent != bootstrap?.Percent)
                {
                    if (bootstrap is not null) context.Report(TaskPhase.Executing, bootstrap.Percent, 100, "%");
                    else context.Report(TaskPhase.Executing);
                    lastPercent = bootstrap?.Percent;
                }
                previous = measurement;
                if (current.Ready) clock.Stop();
                else if (wasReady) clock.Restart();
                if (clock.Elapsed >= BootstrapDeadline) throw new Failure(WindowsTorFailure.BootstrapTimeout);
                await Task.Delay(current.Ready ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1), current.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException and not Failure or SocketException or InvalidOperationException ||
            error is OperationCanceledException && !current.Token.IsCancellationRequested)
        {
            throw new Failure(WindowsTorFailure.ControlLost);
        }
        finally { current.Ready = false; }
    }

    private static string? WarningText(BootstrapWarning? warning) => warning switch
    {
        BootstrapWarning.ConnectionRefused => "Tor reported a refused bootstrap connection and can retry.",
        BootstrapWarning.ConnectionTimeout => "Tor reported a bootstrap connection timeout and can retry.",
        BootstrapWarning.NoRoute => "Tor reported no route for a bootstrap connection.",
        BootstrapWarning.IoError => "Tor reported an I/O error during bootstrap.",
        BootstrapWarning.Other => "Tor reported a bootstrap warning.",
        _ => null
    };

    public sealed class Failure(WindowsTorFailure reason) : IOException("Online session monitor stopped")
    {
        public WindowsTorFailure Reason { get; } = reason;
    }

    public async Task DrainCommandsAsync()
    {
        await IdentityGate.WaitAsync().ConfigureAwait(false);
        IdentityGate.Release();
    }
}
