using System.Runtime.Versioning;
using Tor.Control;
using Tor.Core;

namespace Tor.Adapters.Windows;

public interface ITorOnlineActions
{
    Task<NewIdentityResult?> RequestNewIdentityAsync(CancellationToken token);
    Task<Socks5ConnectivityResult?> CheckConnectivityAsync(CancellationToken token);
    IOnionPeerTransport? GetPeerTransport();
}

/// <summary>Serial typed session runner. Cancellation stops the owned Tor before returning its raw exit.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsTorTaskHandler(PinnedWindowsRuntime runtime, string privateParent,
    Action<TorRuntimeObservation>? observe = null) : ITaskHandler, ITorOnlineActions
{
    private TorOnlineSession? online;

    public CommandKind Kind => CommandKind.WindowsTorSession;
    public async Task<TaskExecutionResult> ExecuteAsync(TaskCommand command, TaskExecutionContext context, CancellationToken token)
    {
        if (command is not WindowsTorSessionCommand tor || tor.Executable != runtime.ExecutablePin ||
            !tor.RuntimeInputs.SequenceEqual(runtime.RuntimePins))
            return new(null, BlockedReason: "unreviewed-runtime");
        if (tor.OnlineSocksPort is < 1 or > 65535) return new(null, BlockedReason: "invalid-socks-port");
        ManagedTorSession session;
        try
        {
            session = tor.OnlineSocksPort is int port
                ? await ManagedTorSession.StartOnlineAsync(runtime, privateParent, port, token, observe).ConfigureAwait(false)
                : await ManagedTorSession.StartOfflineAsync(runtime, privateParent, token, observe).ConfigureAwait(false);
        }
        catch (TorProcessStartException startup)
        {
            return new(startup.RawExitCode, FailureReason: "tor-startup-failed", WindowsFailure: startup.WindowsFailure);
        }
        await using var ownedSession = session;
        using var onlineLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var onlineSession = tor.OnlineSocksPort is int socksPort
            ? new TorOnlineSession(session.Control, session.ProcessId, session.Completion, socksPort, onlineLifetime.Token,
                WindowsTcpOwner.OwnsListener, WindowsTcpOwner.OwnsPeer) : null;
        Interlocked.Exchange(ref online, onlineSession);
        var monitor = onlineSession is null ? MonitorAsync(session, context, token) : onlineSession.MonitorAsync(context, observe);
        try
        {
            await Task.WhenAny(session.Completion, monitor, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false);
            var expected = token.IsCancellationRequested;
            var onlineFailure = monitor.Exception?.InnerException as TorOnlineSession.Failure;
            if (monitor.IsCompleted && !expected && !session.Completion.IsCompleted)
                observe?.Invoke(new(session.ProcessId, false));
            Interlocked.Exchange(ref online, null);
            await onlineLifetime.CancelAsync().ConfigureAwait(false);
            if (onlineSession is not null)
            {
                // Before authenticated SHUTDOWN, finish any already-issued bounded command.
                // Cancelling it mid-reply would intentionally close the shared control transport.
                await JoinMonitorAsync(monitor, onlineLifetime.Token).ConfigureAwait(false);
                await onlineSession.DrainCommandsAsync().ConfigureAwait(false);
            }
            var outcome = await session.StopAsync().ConfigureAwait(false);
            observe?.Invoke(new(null, false, TerminationConfirmed: true));
            var failure = monitor.IsFaulted ? "tor-observation-failed" : "unexpected-tor-exit";
            var windowsFailure = onlineFailure?.Reason ?? (monitor.IsFaulted ? (WindowsTorFailure?)null : WindowsTorFailure.UnexpectedExit);
            return new(outcome.RawExitCode, FailureReason: expected ? null :
                failure, WindowsFailure: expected || onlineSession is null ? null : windowsFailure);
        }
        finally
        {
            // Closing control completes the event stream before the monitor is awaited.
            await session.Control.DisposeAsync().ConfigureAwait(false);
            await JoinMonitorAsync(monitor, onlineLifetime.Token).ConfigureAwait(false);
        }
    }

    private static async Task JoinMonitorAsync(Task monitor, CancellationToken stopped)
    {
        try { await monitor.ConfigureAwait(false); }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The observation fault prompted teardown. The caller reports its reason and the process exit.
        }
    }

    public Task<NewIdentityResult?> RequestNewIdentityAsync(CancellationToken token) =>
        Volatile.Read(ref online)?.RequestNewIdentityAsync(token) ?? Task.FromResult<NewIdentityResult?>(null);

    public Task<Socks5ConnectivityResult?> CheckConnectivityAsync(CancellationToken token) =>
        Volatile.Read(ref online)?.CheckConnectivityAsync(token) ?? Task.FromResult<Socks5ConnectivityResult?>(null);

    public IOnionPeerTransport? GetPeerTransport() => Volatile.Read(ref online)?.GetPeerTransport();

    internal static bool ShouldRefreshOnionDescriptor(IOException error) => TorOnlineSession.ShouldRefreshOnionDescriptor(error);

    private async Task MonitorAsync(ManagedTorSession session, TaskExecutionContext context, CancellationToken token)
    {
        var measured = session.Control.LatestBootstrap;
        observe?.Invoke(new(session.ProcessId, true, BootstrapPercent: measured?.Percent, BootstrapTag: measured?.Tag));
        if (session.Control.LatestBootstrap is { } current) context.Report(TaskPhase.Executing, current.Percent, 100, "%");
        else context.Report(TaskPhase.Executing);
        await foreach (var progress in session.Control.WatchBootstrapAsync(token).ConfigureAwait(false))
        {
            observe?.Invoke(new(session.ProcessId, true, BootstrapPercent: progress.Percent, BootstrapTag: progress.Tag));
            context.Report(TaskPhase.Executing, progress.Percent, 100, "%");
        }
    }
}
