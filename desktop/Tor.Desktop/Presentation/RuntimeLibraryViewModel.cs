using System.Text.Json;
using Tor.Application;

namespace TorManager.Desktop.Presentation;

internal sealed class RuntimeLibraryViewModel : ObservableModel, IAsyncDisposable
{
    private readonly PortableBuilds catalogue;
    private readonly OfflineTorService? tor;
    private readonly string bundled;
    private readonly CancellationTokenSource lifetime = new();
    private Task? active;
    private IReadOnlyList<PortableBuild> entries = [];
    private PortableBuild? selected, current;
    private string inputPath = "", expectedSha256 = "", status = "No verified builds found yet.";
    private bool closed;
    private bool useBundled;
    private readonly string initialRuntime;

    public RuntimeLibraryViewModel(PortableBuilds catalogue, OfflineTorService? tor, string bundled, bool initialBundled)
    {
        this.catalogue = catalogue;
        this.tor = tor;
        this.bundled = bundled;
        useBundled = initialBundled;
        initialRuntime = tor is null ? "Tor runtime unavailable" : "Custom verified Tor";
        RefreshCommand = new(RefreshAsync, () => Status = "Could not refresh the build catalogue.", () => Idle);
        ImportCommand = new(() => RunAsync(async token =>
        {
            Status = "Verifying the archive and running Tor offline…";
            var item = await Task.Run(() => catalogue.ImportAsync(InputPath, ExpectedSha256, token), token);
            await ReadAsync(token);
            Selected = Entries.FirstOrDefault(entry => entry.Path == item.Path);
            Status = $"Approved Tor {item.Version} on this computer.";
        }), () => Status = "Import failed.", () => Idle && Path.IsPathFullyQualified(InputPath) && ExpectedSha256.Trim().Length == 64);
        UseCommand = new(() => SelectAsync(Selected), () => Status = "Could not select this runtime.", () => CanSwitch && Selected?.CanRun == true);
        BundledCommand = new(() => SelectAsync(null), () => Status = "Could not select the bundled runtime.", () => CanSwitch && !useBundled);
    }

    public bool Idle => active is null && !closed;
    public bool CanSwitch => Idle && tor?.Snapshot is { CanStop: false, ProcessId: null };
    public bool CanSelectRuntime => tor is not null;
    public string DirectoryPath => catalogue.DirectoryPath;
    public string ActiveName => current?.Display ?? (useBundled ? "Bundled Tor" : initialRuntime);
    public string Status { get => status; private set => Set(ref status, value); }
    public IReadOnlyList<PortableBuild> Entries
    {
        get => entries;
        private set
        {
            if (Set(ref entries, value))
            {
                Changed(nameof(Runnable));
                Changed(nameof(HasBuildsFolder));
            }
        }
    }

    public IReadOnlyList<PortableBuild> Runnable => entries.Where(item => item.CanRun).ToArray();
    public PortableBuild? Selected
    {
        get => selected;
        set { if (Set(ref selected, value)) UseCommand.Invalidate(); }
    }
    public string InputPath { get => inputPath; set { if (Set(ref inputPath, value)) ImportCommand.Invalidate(); } }
    public string ExpectedSha256 { get => expectedSha256; set { if (Set(ref expectedSha256, value)) ImportCommand.Invalidate(); } }
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand ImportCommand { get; }
    public AsyncCommand UseCommand { get; }
    public AsyncCommand BundledCommand { get; }
    public bool HasBuildsFolder => Directory.Exists(DirectoryPath);

    public Task RefreshAsync() => RunAsync(async token =>
    {
        await ReadAsync(token);
        Status = Entries.Count == 0 ? "No published builds. Compile a target or import an archive." :
            $"{Entries.Count} published builds · {Runnable.Count} ready to run";
    });

    private async Task ReadAsync(CancellationToken token)
    {
        var prior = Selected?.Path;
        Entries = await Task.Run(() => catalogue.List(token), token);
        Selected = Entries.FirstOrDefault(entry => entry.Path == prior);
    }

    private Task SelectAsync(PortableBuild? build) => RunAsync(async token =>
    {
        Status = "Checking the selected runtime…";
        await tor!.SelectRuntimeAsync(catalogue, build, token, bundled);
        current = build;
        useBundled = build is null;
        Changed(nameof(ActiveName));
        Status = build is null ? "Bundled Tor selected." : $"Tor {build.Version} selected for the next Start.";
    });

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (!Idle) return;
        var running = RunCoreAsync(work);
        active = running;
        Invalidate();
        try { await running; }
        finally { active = null; Invalidate(); }
    }

    private async Task RunCoreAsync(Func<CancellationToken, Task> work)
    {
        try { await work(lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or BadImageFormatException
            or KeyNotFoundException or FormatException)
        { Status = error.Message; }
    }

    public void ReportFolderOpenFailure() => Status = "Could not open the builds directory.";

    public void Invalidate()
    {
        Changed(nameof(Idle));
        Changed(nameof(CanSwitch));
        RefreshCommand.Invalidate();
        ImportCommand.Invalidate();
        UseCommand.Invalidate();
        BundledCommand.Invalidate();
    }

    public async ValueTask DisposeAsync()
    {
        if (closed) return;
        closed = true;
        await lifetime.CancelAsync();
        if (active is not null) await active;
        lifetime.Dispose();
    }
}
