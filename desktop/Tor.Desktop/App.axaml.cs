using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Tor.Adapters.Windows;
using Tor.Application;
using TorManager.Desktop.Presentation;
using TorManager.Desktop.Services;

namespace TorManager.Desktop;

public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = SettingsStore.ForCurrentUser();
            var bundled = Path.Combine(AppContext.BaseDirectory, "tor-runtime");
            var args = desktop.Args ?? [];
            bool board = args.Contains("--board") || (!args.Contains("--local") &&
                args.Length == 0 && (File.Exists(Path.Combine(AppContext.BaseDirectory, "pico-board.mode")) ||
                    PicoDevice.Discover().Count != 0));
            var runtimeArgs = args.Where(arg => arg != "--board" && arg != "--local").ToArray();
            var (offline, unavailable, peerProfile, hostingIdentity, activeRuntime, canSelectRuntime) =
                CreateOfflineService(runtimeArgs, settings.Load(out _).PreferredRuntime, board);
            var model = new ShellViewModel(new SimulationTaskFeed(), new UiDispatcher(), settings,
                offline, unavailable, showRealWhenUnavailable: OperatingSystem.IsWindows() || OperatingSystem.IsLinux(),
                bundledRuntime: bundled, peerProfile: peerProfile, hostingIdentity: hostingIdentity,
                activeRuntime: activeRuntime, hasVerifiedCustomRuntime: canSelectRuntime
                    ? () => WindowsRuntimeSelection.ForCurrentUser().ReadRuntime(bundled).IsCustom : null,
                catalogue: !board && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                    ? PortableBuilds.ForApplication(AppContext.BaseDirectory) : null);
            model.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(model.Theme))
                    ApplyTheme(model.Theme);
            };
            ApplyTheme(model.Theme);
            var window = new MainWindow { DataContext = model };
            desktop.MainWindow = window;
            window.Opened += async (_, _) => await model.OpenAsync();
            var closing = false;
            var closeReady = false;
            window.Closing += async (_, args) =>
            {
                if (closeReady) return;
                args.Cancel = true;
                if (closing) return;
                closing = true;
                await Task.Yield();
                try { await model.DisposeAsync(); }
                catch (Exception)
                {
                    model.ReportCloseFailure();
                    closeReady = true;
                    return;
                }
                closeReady = true;
                window.Close();
            };
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static (IOfflineTorService? Service, string? Error, PeerProfileStore? PeerProfile, HostedOnionStore? HostingIdentity,
        RuntimeSource? ActiveRuntime, bool CanSelectRuntime) CreateOfflineService(string[] args, RuntimeSource? preference, bool board)
    {
        bool canSelectRuntime = false;
        try
        {
            var options = OfflineLaunchOptions.Read(args);
            if (board)
            {
                var profile = new PeerProfileStore(options.PrivateDirectory);
                return (new PicoTorService(new PicoDevice(options.PrivateDirectory, profile)), null, profile, null, null, false);
            }
            if (OperatingSystem.IsLinux() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture ==
                    System.Runtime.InteropServices.Architecture.X64)
                return (OfflineTorService.CreateLinux(options.PackageDirectory, options.PrivateDirectory), null,
                    new PeerProfileStore(options.PrivateDirectory), new HostedOnionStore(options.PrivateDirectory), RuntimeSource.Bundled, false);
            if (!OperatingSystem.IsWindows())
                return (null, "Real Offline requires Windows or Linux x86_64. Demo uses simulated data.", null, null, null, false);
            canSelectRuntime = !options.ExplicitPackage;
            var runtime = WindowsRuntimeSelection.ForCurrentUser().ReadRuntime(options.PackageDirectory,
                canSelectRuntime && preference != RuntimeSource.Bundled);
            return (OfflineTorService.CreateWindows(runtime, options.PrivateDirectory), null,
                new PeerProfileStore(options.PrivateDirectory), new HostedOnionStore(options.PrivateDirectory),
                runtime.IsCustom ? RuntimeSource.CustomVerified : RuntimeSource.Bundled, canSelectRuntime);
        }
        catch (ArgumentException)
        {
            return (null, "Use absolute folders with --tor-package and --state-dir. Keep private state separate from the installation and runtime.",
                null, null, null, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.Text.Json.JsonException
            or System.Security.SecurityException)
        {
            return (null, "Runtime or private workspace verification failed. For a changed approved build, use Builds to roll back and restart.",
                null, null, null, canSelectRuntime);
        }
    }

    private void ApplyTheme(string theme) => RequestedThemeVariant = theme switch
    {
        "Light" => ThemeVariant.Light,
        "Dark" => ThemeVariant.Dark,
        _ => ThemeVariant.Default
    };

    private sealed class UiDispatcher : IUiDispatcher
    {
        public void Post(Action update) => Dispatcher.UIThread.Post(update, DispatcherPriority.Background);
    }
}
