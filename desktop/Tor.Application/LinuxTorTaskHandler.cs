using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Tor.Adapters.Windows;
using Tor.Control;
using Tor.Core;

namespace Tor.Application;

[SupportedOSPlatform("linux")]
internal sealed class LinuxTorTaskHandler(string package, string state, VerifiedFile executablePin,
    Action<TorRuntimeObservation> observe) : ITaskHandler, ITorOnlineActions
{
    // Reviewed native Linux archive in reports/windows-task14-2026-11-19/README.md.
    internal static readonly VerifiedFile Executable = new("bin/tor", "6c4c0f0d85e3b8802c97c79f3ee55a0332802ceb8890103f07cd2035e771a886");
    public CommandKind Kind => CommandKind.LinuxTorSession;
    private TorOnlineSession? online;

    public Task<NewIdentityResult?> RequestNewIdentityAsync(CancellationToken token) =>
        Volatile.Read(ref online)?.RequestNewIdentityAsync(token) ?? Task.FromResult<NewIdentityResult?>(null);

    public Task<Socks5ConnectivityResult?> CheckConnectivityAsync(CancellationToken token) =>
        Volatile.Read(ref online)?.CheckConnectivityAsync(token) ?? Task.FromResult<Socks5ConnectivityResult?>(null);

    public IOnionPeerTransport? GetPeerTransport() => Volatile.Read(ref online)?.GetPeerTransport();

    public async Task<TaskExecutionResult> ExecuteAsync(TaskCommand command, TaskExecutionContext context, CancellationToken token)
    {
        if (command is not LinuxTorSessionCommand tor || tor.Executable != executablePin)
            return new(null, BlockedReason: "unreviewed-runtime");
        if (tor.OnlineSocksPort is < 1 or > 65535) return new(null, BlockedReason: "invalid-socks-port");

        PrivateStorage.RequireOwnerOnly(state);
        var run = Path.Combine(state, "session-" + Guid.NewGuid().ToString("N"));
        PrivateStorage.CreateNewDirectory(run);
        var staged = Path.Combine(run, "bin");
        PrivateStorage.CreateNewDirectory(staged);
        var executable = Path.Combine(staged, "tor");
        await using (var source = File.OpenRead(new VerifiedFileStore(package).Resolve(executablePin.Ref)))
        await using (var output = PrivateStorage.OpenPrivateFile(executable, FileMode.CreateNew))
            await source.CopyToAsync(output, token).ConfigureAwait(false);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        new VerifiedFileStore(run).Verify(executablePin);

        var data = Path.Combine(state, "tor-state");
        if (!Directory.Exists(data)) PrivateStorage.CreateNewDirectory(data);
        PrivateStorage.RequireOwnerOnly(data);
        var defaults = Path.Combine(run, "defaults-torrc");
        var config = Path.Combine(run, "torrc");
        var cookiePath = Path.Combine(run, "control-cookie");
        var portPath = Path.Combine(run, "control-port");
        var network = tor.OnlineSocksPort is int socksPort ? WindowsOnlineTorSettings.Configuration(socksPort) : "SocksPort 0\nDisableNetwork 1\n";
        await File.WriteAllTextAsync(defaults, "# Managed defaults\n", token).ConfigureAwait(false);
        await File.WriteAllTextAsync(config, $"DataDirectory {Quote(data)}\nCookieAuthFile {Quote(cookiePath)}\n" +
            $"ControlPortWriteToFile {Quote(portPath)}\nControlPort 127.0.0.1:auto\n" +
            "CookieAuthentication 1\nCookieAuthFileGroupReadable 0\nClientOnly 1\nRunAsDaemon 0\n" +
            network + "SafeLogging 1\nLog warn stdout\n" +
            $"__OwningControllerProcess {Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}\n", token).ConfigureAwait(false);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, WorkingDirectory = run, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "--defaults-torrc", defaults, "-f", config }) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        start.Environment["HOME"] = run;
        start.Environment["TMPDIR"] = run;
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["LC_ALL"] = "C";

        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Managed Tor did not start");
        var exit = process.WaitForExitAsync();
        var drains = Task.WhenAll(DiscardAsync(process.StandardOutput), DiscardAsync(process.StandardError));
        TorControlClient? control = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        TorOnlineSession? onlineSession = null;
        Task? monitor = null;
        WindowsTorFailure? onlineFailure = null;
        bool authenticated = false;
        observe(new(process.Id, false, Authenticating: true));
        try
        {
            OwnedTorRecovery.Record(process, run, executablePin.Sha256);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(15));
            int port = await WaitForControlAsync(process, portPath, cookiePath, startup.Token).ConfigureAwait(false);
            control = await TorControlClient.ConnectAsync(IPAddress.Loopback, port, startup.Token).ConfigureAwait(false);
            var cookie = await File.ReadAllBytesAsync(cookiePath, startup.Token).ConfigureAwait(false);
            try { await control.AuthenticateAsync(cookie, startup.Token).ConfigureAwait(false); }
            finally { CryptographicOperations.ZeroMemory(cookie); }
            await control.TakeOwnershipAsync(startup.Token).ConfigureAwait(false);
            if (tor.OnlineSocksPort is int onlinePort)
            {
                await control.SubscribeOnlineAsync(startup.Token).ConfigureAwait(false);
                await control.EnableNetworkAsync(startup.Token).ConfigureAwait(false);
                onlineSession = new(control, process.Id, exit, onlinePort, lifetime.Token,
                    LinuxTcpOwner.OwnsListener, LinuxTcpOwner.OwnsPeer);
            }
            else await control.SubscribeBootstrapAsync(startup.Token).ConfigureAwait(false);
            var bootstrap = await control.GetBootstrapAsync(startup.Token).ConfigureAwait(false);
            authenticated = true;
            observe(new(process.Id, true, BootstrapPercent: bootstrap?.Percent, BootstrapTag: bootstrap?.Tag));
            context.Report(TaskPhase.Executing);
            Interlocked.Exchange(ref online, onlineSession);
            monitor = onlineSession?.MonitorAsync(context, observe) ?? Task.Delay(Timeout.Infinite, token);
            await Task.WhenAny(exit, monitor, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false);
            onlineFailure = (monitor.Exception?.InnerException as TorOnlineSession.Failure)?.Reason;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SocketException or
            OperationCanceledException or InvalidOperationException or ChannelClosedException) { }
        finally
        {
            try
            {
                Interlocked.Exchange(ref online, null);
                await lifetime.CancelAsync().ConfigureAwait(false);
                if (onlineSession is not null)
                {
                    if (monitor is not null)
                    {
                        try { await monitor.ConfigureAwait(false); }
                        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException) { }
                    }
                    await onlineSession.DrainCommandsAsync().ConfigureAwait(false);
                }
                if (!exit.IsCompleted && authenticated)
                {
                    using var graceful = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await control!.ShutdownAsync(graceful.Token).ConfigureAwait(false); }
                    catch (Exception error) when (error is IOException or OperationCanceledException or
                        InvalidOperationException or ChannelClosedException) { }
                    await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
                }
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await exit.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                observe(new(null, false, TerminationConfirmed: true));
                if (control is not null) await control.DisposeAsync().ConfigureAwait(false);
                await drains.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                PrivateStorage.RequireOwnerOnlyFile(executable);
                File.Delete(executable);
                Directory.Delete(staged);
            }
        }
        return new(unchecked((uint)process.ExitCode), FailureReason: token.IsCancellationRequested ? null :
            authenticated ? "unexpected-tor-exit" : "tor-startup-failed", WindowsFailure: onlineFailure);
    }

    private static async Task<int> WaitForControlAsync(Process process, string portPath, string cookiePath, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (process.HasExited) throw new IOException("Tor exited before control was ready");
            if (File.Exists(portPath) && File.Exists(cookiePath))
            {
                PrivateStorage.RequireOwnerOnlyFile(cookiePath);
                var portFile = new FileInfo(portPath);
                if ((portFile.Attributes & FileAttributes.ReparsePoint) != 0 || portFile.Length > 32)
                    throw new InvalidDataException("Unsafe control endpoint file");
                var text = (await File.ReadAllTextAsync(portPath, token).ConfigureAwait(false)).Trim();
                var match = Regex.Match(text, @"\APORT=127\.0\.0\.1:([0-9]{1,5})\z", RegexOptions.CultureInvariant);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int port) && port is >= 1 and <= 65535 &&
                    new FileInfo(cookiePath).Length == 32) return port;
            }
            await Task.Delay(40, token).ConfigureAwait(false);
        }
    }

    private static string Quote(string value)
    {
        if (value.Any(char.IsControl)) throw new InvalidDataException("Unsafe Tor path");
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static async Task DiscardAsync(StreamReader stream)
    {
        // Raw Tor logs can contain private paths. Drain without retaining them.
        var buffer = new char[4096];
        try { while (await stream.ReadAsync(buffer).ConfigureAwait(false) > 0) { } }
        catch (IOException) { }
    }
}
