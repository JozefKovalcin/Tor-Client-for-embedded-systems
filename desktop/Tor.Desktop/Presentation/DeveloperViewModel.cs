using System.Runtime.Versioning;
using System.Text.Json;
using Tor.Adapters.Windows;
using Tor.Application;
using Tor.Core;
using TorManager.Desktop.Services;

namespace TorManager.Desktop.Presentation;

internal sealed record DeveloperDependency(string Name, string Status, string Requirement, string Observation,
    string Path, string Method);
internal sealed record DeveloperDependencyGroup(string Title, IReadOnlyList<DeveloperDependency> Rows);
internal enum BuildTarget { WindowsX64, LinuxX64, EmbeddedYocto }
internal sealed record BuildTargetOption(BuildTarget Target, string Name);
internal sealed record DeveloperBuild(string Id, string State, string Version, string Profile, string Smoke, JsonElement Details)
{
    public string Display => $"{Id} · {State} · {Version} · {Profile} · offline smoke {Smoke}";
}

internal sealed class DeveloperViewModel : ObservableModel
{
    public static readonly string DefaultWorkspace = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TorManagerDeveloper");
    private string _workspace = DefaultWorkspace;
    private string _sources = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TorNativeBuild", "downloads");
    private string _profile = "optimized-static";
    private string _sourceCheckout = "";
    private string _wslDistribution = "";
    private string _linuxWorkspace, _linuxSources;
    private BuildTargetOption? _target;
    private string _linuxRun = "";
    private string _status = "Preflight has not run.", _report = "", _planDetails = "", _log = "";
    private string _activityPhase = "";
    private string? _approval;
    private string? _installApproval;
    private bool _confirmed, _ready, _closed;
    private bool _installConfirmed;
    private DeveloperBuild? _selected, _compareWith;
    private CancellationTokenSource? _cancellation, _refresh;
    private Task? _active;
    private IReadOnlyList<DeveloperDependencyGroup> _dependencyGroups = [];
    private IReadOnlyList<DeveloperBuild> _builds = [];
    private readonly IReadOnlyList<AsyncCommand> _commands;
    private readonly IUiDispatcher _dispatcher;
    private readonly string? _bundledRuntime;
    private readonly Func<bool>? _windowsPythonAvailable;
    private readonly PortableBuilds? _catalogue;
    public event Action? BuildPublished;
    private bool _approveRuntime;
    private bool _installCommitted;

    public IReadOnlyList<BuildTargetOption> Targets { get; } =
    [
        new(BuildTarget.WindowsX64, "Windows x64"),
        new(BuildTarget.LinuxX64, "Linux x64"),
        new(BuildTarget.EmbeddedYocto, "Embedded · Yocto (planned)")
    ];
    public BuildTargetOption? Target
    {
        get => _target;
        set
        {
            if (!Idle || !Set(ref _target, value)) return;
            _profile = Profiles[0];
            foreach (var property in new[] { nameof(Profiles), nameof(Profile), nameof(IsWindows), nameof(IsLinux),
                nameof(UsesWsl), nameof(Workspace), nameof(Sources), nameof(TargetNotice) }) Changed(property);
            InputsChanged();
        }
    }
    public IReadOnlyList<string> Profiles => IsLinux ? ["native-linux"] : ["optimized-static", "optimized-shared"];
    public bool IsLinux => Target?.Target == BuildTarget.LinuxX64;
    public bool IsWindows => OperatingSystem.IsWindows() && Target?.Target == BuildTarget.WindowsX64;
    public bool UsesWsl => OperatingSystem.IsWindows() && IsLinux;
    public string WslDistribution
    {
        get => _wslDistribution;
        set { if (Idle && Set(ref _wslDistribution, value)) { Changed(nameof(TargetNotice)); InputsChanged(); } }
    }
    private string _wslUser;
    public string WslUser
    {
        get => _wslUser;
        set { if (Idle && Set(ref _wslUser, value)) InputsChanged(); }
    }
    public string TargetNotice => Target?.Target switch
    {
        null => "Choose the operating system for this build.",
        BuildTarget.EmbeddedYocto => "Embedded · Yocto is planned.",
        BuildTarget.WindowsX64 when !IsWindows => "This target requires running Tor Manager directly on Windows.",
        BuildTarget.WindowsX64 => "Builds with MSYS2 UCRT64 on this computer.",
        _ when UsesWsl && string.IsNullOrWhiteSpace(WslDistribution) => "Enter an installed Ubuntu 24.04 WSL2 distribution to scan this target.",
        _ when UsesWsl => "Builds in the selected Ubuntu WSL2 distribution.",
        _ => "Builds natively on Ubuntu 24.04 x64."
    };
    private bool CanScanTarget => IsWindows || IsLinux && (!UsesWsl || !string.IsNullOrWhiteSpace(WslDistribution));
    public UiSettings Remember(UiSettings settings) => settings with
    {
        PreferredBuildTarget = Target?.Target, WslDistribution = WslDistribution, WslUser = WslUser,
        LinuxCheckout = SourceCheckout, LinuxWorkspace = _linuxWorkspace, LinuxSources = _linuxSources,
        WindowsWorkspace = _workspace, WindowsSources = _sources
    };
    public string SourceCheckout { get => _sourceCheckout; set { if (Set(ref _sourceCheckout, value)) InputsChanged(); } }
    public string Workspace
    {
        get => IsLinux ? _linuxWorkspace : _workspace;
        set { if (Set(ref (IsLinux ? ref _linuxWorkspace : ref _workspace), value)) InputsChanged(); }
    }
    public string Sources
    {
        get => IsLinux ? _linuxSources : _sources;
        set { if (Set(ref (IsLinux ? ref _linuxSources : ref _sources), value)) InputsChanged(); }
    }
    public string Profile { get => _profile; set { if (Profiles.Contains(value) && Set(ref _profile, value)) InputsChanged(); } }
    public bool Idle => !_closed && _active is null && _cancellation is null;
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string ActivityPhase { get => _activityPhase; private set => Set(ref _activityPhase, value); }
    public string Report { get => _report; private set => Set(ref _report, value); }
    public string PlanDetails { get => _planDetails; private set => Set(ref _planDetails, value); }
    public string Log { get => _log; private set => Set(ref _log, value); }
    public IReadOnlyList<DeveloperDependencyGroup> DependencyGroups
    {
        get => _dependencyGroups;
        private set { if (Set(ref _dependencyGroups, value)) { Changed(nameof(Blockers)); Changed(nameof(ScanSummary)); } }
    }
    public IReadOnlyList<DeveloperDependency> Blockers => DependencyGroups.SelectMany(group => group.Rows)
        .Where(row => row.Requirement.EndsWith(" · required", StringComparison.Ordinal) && row.Status != "AVAILABLE").ToArray();
    public string ScanSummary => _ready ? "Ready to build" : Blockers.Count != 0
        ? $"{Blockers.Count} required checks need attention" : "Target readiness has not been confirmed.";
    public bool CanApproveCompilation => Idle && _ready;
    public IReadOnlyList<DeveloperBuild> Builds { get => _builds; private set => Set(ref _builds, value); }
    public DeveloperBuild? Selected { get => _selected; set { if (Set(ref _selected, value)) RefreshSelection(); } }
    public DeveloperBuild? CompareWith { get => _compareWith; set { if (Set(ref _compareWith, value)) RefreshSelection(); } }
    public bool Confirmed
    {
        get => _confirmed;
        set { if (Set(ref _confirmed, value)) BuildCommand.Invalidate(); }
    }
    public bool InstallConfirmed
    {
        get => _installConfirmed;
        set { if (Set(ref _installConfirmed, value)) InstallCommand.Invalidate(); }
    }
    public bool ApproveRuntime { get => _approveRuntime; set { if (Set(ref _approveRuntime, value)) ActivateCommand.Invalidate(); } }
    public AsyncCommand ScanCommand { get; }
    public AsyncCommand PlanCommand { get; }
    public AsyncCommand InstallCommand { get; }
    public AsyncCommand BuildCommand { get; }
    public AsyncCommand ListCommand { get; }
    public AsyncCommand SmokeCommand { get; }
    public ActionCommand CancelCommand { get; }
    public AsyncCommand ActivateCommand { get; }
    public AsyncCommand ExportCommand { get; }
    public AsyncCommand RollbackCommand { get; }

    public DeveloperViewModel(IUiDispatcher dispatcher, string? bundledRuntime, Func<bool>? windowsPythonAvailable = null,
        UiSettings? settings = null, PortableBuilds? catalogue = null)
    {
        _dispatcher = dispatcher;
        _bundledRuntime = bundledRuntime;
        _windowsPythonAvailable = windowsPythonAvailable;
        _catalogue = catalogue;
        var initial = settings is null ? (OperatingSystem.IsLinux() ? BuildTarget.LinuxX64 : BuildTarget.WindowsX64)
            : settings.PreferredBuildTarget;
        _target = Targets.FirstOrDefault(option => option.Target == initial);
        _profile = Profiles[0];
        _wslDistribution = settings?.WslDistribution ?? "";
        _wslUser = settings?.WslUser ?? "";
        _linuxWorkspace = settings?.LinuxWorkspace ?? "";
        _linuxSources = settings?.LinuxSources ?? "";
        _sourceCheckout = settings?.LinuxCheckout ?? "";
        _workspace = settings?.WindowsWorkspace ?? _workspace;
        _sources = settings?.WindowsSources ?? _sources;
        if (OperatingSystem.IsLinux())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (_linuxWorkspace.Length == 0) _linuxWorkspace = Path.Combine(home, "tor-manager-builds");
            if (_linuxSources.Length == 0) _linuxSources = Path.Combine(home, "tor-sources");
        }
        ScanCommand = RunCommand(WindowsDeveloperAction.Scan, () => CanScanTarget);
        PlanCommand = RunCommand(WindowsDeveloperAction.PlanInstall, () => CanScanTarget && !UsesWsl);
        InstallCommand = RunCommand(WindowsDeveloperAction.Install, () => CanScanTarget && !UsesWsl && InstallConfirmed && _installApproval is not null);
        BuildCommand = RunCommand(WindowsDeveloperAction.Build, () => CanScanTarget && _ready && Confirmed);
        ListCommand = RunCommand(WindowsDeveloperAction.List, () => CanScanTarget);
        SmokeCommand = RunCommand(WindowsDeveloperAction.Smoke, () => Selected?.State == "BUILT");
        ExportCommand = RunCommand(WindowsDeveloperAction.Export, () => Selected is { State: "BUILT", Smoke: "PASS" });
        ActivateCommand = new(() => TrackAsync(WindowsDeveloperAction.Candidate), () => Status = "Activation failed.",
            () => IsWindows && Idle && ApproveRuntime && Selected is { State: "BUILT", Smoke: "PASS" });
        RollbackCommand = new(RollbackAsync, () => Status = "Rollback failed.", () => IsWindows && Idle && _bundledRuntime is not null);
        _commands = [ScanCommand, PlanCommand, InstallCommand, BuildCommand, ListCommand, SmokeCommand, ActivateCommand, ExportCommand, RollbackCommand];
        CancelCommand = new(() =>
        {
            _cancellation?.Cancel();
            _refresh?.Cancel();
        }, () => _cancellation is not null && !_installCommitted);
    }

    private AsyncCommand RunCommand(WindowsDeveloperAction action, Func<bool>? condition = null) =>
        new(() => TrackAsync(action), () => Status = "Developer operation failed.", () => Idle && (condition?.Invoke() ?? true));

    private async Task TrackAsync(WindowsDeveloperAction action)
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        ActivityPhase = action switch
        {
            WindowsDeveloperAction.Scan => "Checking dependencies and source inputs",
            WindowsDeveloperAction.PlanInstall => "Checking the package plan",
            WindowsDeveloperAction.Install => "Rechecking the approved plan",
            WindowsDeveloperAction.Build => "Preparing verified build inputs",
            WindowsDeveloperAction.Smoke => "Checking the offline runtime",
            WindowsDeveloperAction.Export => "Verifying and packaging the runtime",
            WindowsDeveloperAction.Candidate => "Checking the selected runtime",
            _ => "Reading build records"
        };
        Invalidate();
        try
        {
            _active = IsWindows && OperatingSystem.IsWindows() ? RunWindowsAsync(action, cancellation.Token)
                : RunLinuxAsync(action, cancellation.Token);
            await _active;
        }
        catch (OperationCanceledException) { Status = "Cancelled. Completed system transactions and saved evidence are retained."; }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { Status = "BLOCKED · " + error.Message; }
        finally { _active = null; _cancellation = null; _installCommitted = false; ActivityPhase = ""; Invalidate(); }
    }

    private Task<JsonElement> RunLinuxWorkerAsync(string action, string run, string approval, CancellationToken token) =>
        LinuxDeveloperRunner.RunAsync(action, SourceCheckout, Workspace, Sources, run, approval, AppendLog, token,
            UsesWsl ? WslDistribution.Trim() : null, UsesWsl ? WslUser.Trim() : null);

    private async Task RunLinuxAsync(WindowsDeveloperAction action, CancellationToken token)
    {
        Status = $"Running {action}…";
        Log = "";
        if (action == WindowsDeveloperAction.Scan)
        {
            ResetInstallApproval();
            await ScanLinuxAsync(token);
            return;
        }
        if (action == WindowsDeveloperAction.PlanInstall)
        {
            ResetInstallApproval();
            ReadInstallPlan(await RunLinuxWorkerAsync("plan-install", "", "", token));
            return;
        }
        if (action == WindowsDeveloperAction.Install)
        {
            var approval = _installApproval ?? throw new InvalidOperationException("Review a current installation plan first.");
            ResetInstallApproval();
            await InstallLinuxAsync(approval, token);
            return;
        }
        if (action == WindowsDeveloperAction.Export)
        {
            var result = await RunLinuxWorkerAsync("export", Selected!.Id, "", token);
            Status = "Verified Linux runtime exported.";
            Report = Format(result);
            return;
        }
        string? headline = null;
        string? buildId = Selected?.Id;
        if (action == WindowsDeveloperAction.Build)
        {
            var approval = _approval ?? throw new InvalidOperationException("Run preflight before compiling.");
            _ready = false;
            _approval = null;
            Confirmed = false;
            buildId = _linuxRun;
            var result = await RunLinuxWorkerAsync("build", buildId, approval, token);
            headline = $"Build {Text(result, "status")} · {Text(result, "path")}";
            if (_catalogue is not null && Text(result, "status") == "PASS")
            {
                ActivityPhase = "Running offline verification";
                var smoke = await RunLinuxWorkerAsync("smoke", buildId, "", token);
                if (Text(smoke, "status") != "PASS") throw new IOException("Offline verification did not pass.");
                var export = await RunLinuxWorkerAsync("export", buildId, "", token);
                string path = Text(export, "path");
                if (UsesWsl)
                {
                    if (!path.StartsWith('/') || path.Split('/').Any(part => part is "." or "..") || path.Contains('\\') ||
                        WslDistribution.IndexOfAny(['/', '\\', ':']) >= 0)
                        throw new InvalidDataException("Unsafe WSL export path.");
                    path = @"\\wsl.localhost\" + WslDistribution.Trim() + path.Replace('/', '\\');
                }
                var version = System.Text.RegularExpressions.Regex.Match(Text(smoke, "version"),
                    @"Tor version ([0-9]+(?:\.[0-9]+){2,3})").Groups[1].Value;
                headline = await PublishAsync(path, Text(export, "sha256"), version, "native-linux", token);
            }
        }
        if (action == WindowsDeveloperAction.Smoke)
        {
            var result = await RunLinuxWorkerAsync("smoke", Selected!.Id, "", token);
            headline = $"Offline start and stop {Text(result, "status")} · {Text(result, "version")}";
        }
        var list = await RunLinuxWorkerAsync("list", "", "", token);
        ReadBuilds(list, buildId);
        if (headline is not null) Status = headline;
    }

    private async Task ScanLinuxAsync(CancellationToken token)
    {
        _ready = false;
        _approval = null;
        Confirmed = false;
        DependencyGroups = [];
        Report = "";
        _linuxRun = "run-" + Guid.NewGuid().ToString("N");
        var result = await RunLinuxWorkerAsync("scan", _linuxRun, "", token);
        ReadDependencies(result.GetProperty("preflight").GetProperty("checks"), windows: false, result.GetProperty("remedies"));
        _ready = result.GetProperty("readyForExecution").GetBoolean();
        _approval = _ready ? result.GetProperty("executionInputSha256").GetString() : null;
        Status = _ready ? "Preflight AVAILABLE · approve the input digest to compile." : "Preflight BLOCKED.";
        Report = Format(result);
    }

    private async Task InstallLinuxAsync(string approval, CancellationToken token)
    {
        _ready = false;
        Confirmed = false;
        var result = await RunLinuxWorkerAsync("install", "", approval, token);
        var outcome = $"Install · {Text(result, "status")} · {Text(result, "reason")}";
        if (result.GetProperty("exitCode") is { ValueKind: JsonValueKind.Number } exit && exit.TryGetInt32(out var code))
            outcome += $" · exit {code}";
        Status = outcome;
        if (_closed) return;
        ActivityPhase = "Rescanning dependencies";
        using var refresh = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _refresh = refresh;
        try
        {
            await ScanLinuxAsync(refresh.Token);
            Status = outcome + " · dependencies rescanned";
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or JsonException or System.ComponentModel.Win32Exception)
        {
            Status = outcome + " · refresh failed";
            Report = error.Message;
        }
        finally { _refresh = null; }
    }

    [SupportedOSPlatform("windows")]
    private async Task RunWindowsAsync(WindowsDeveloperAction action, CancellationToken token)
    {
        var spec = new WindowsDeveloperCommand(action, Profile, Sources, Workspace, _installApproval, Selected?.Id);
        Status = $"Running {action}…";
        Log = "";
        if (action is WindowsDeveloperAction.Scan or WindowsDeveloperAction.PlanInstall or WindowsDeveloperAction.Install)
            ResetInstallApproval();
        if (action == WindowsDeveloperAction.Scan) _ready = false;
        if (action == WindowsDeveloperAction.Build) { _ready = false; Confirmed = false; }
        if (action == WindowsDeveloperAction.Export)
        {
            PrivateStorage.RequireOwnerOnly(Workspace);
            var result = await WindowsDeveloperRunner.RunAsync(spec, null, token);
            if (result.ExitCode != 0) { Status = "Runtime export blocked."; Report = result.Errors; return; }
            using var document = JsonDocument.Parse(result.Output);
            var export = document.RootElement;
            Status = "Verified runtime exported.";
            Report = $"ZIP  {Text(export, "path")}{Environment.NewLine}SHA-256  {Text(export, "sha256")}";
            return;
        }
        if (action == WindowsDeveloperAction.Candidate)
        {
            ApproveRuntime = false;
            PrivateStorage.RequireOwnerOnly(Workspace);
            var result = await WindowsDeveloperRunner.RunAsync(spec, null, token);
            if (result.ExitCode != 0) { Status = "Activation BLOCKED."; Report = result.Errors; return; }
            var candidate = JsonSerializer.Deserialize<RuntimeCandidate>(result.Output, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidDataException("Missing verified runtime candidate.");
            token.ThrowIfCancellationRequested();
            WindowsRuntimeSelection.ForCurrentUser().Activate(candidate);
            Status = "Build approved. Use the approved runtime preference in Settings and restart Tor Manager.";
            return;
        }
        if (action is WindowsDeveloperAction.Install or WindowsDeveloperAction.Build or WindowsDeveloperAction.Smoke)
        {
            WindowsDeveloperRunner.RequireLocal(Workspace);
            if (Workspace.Any(char.IsWhiteSpace)) throw new ArgumentException("Choose a workspace path without spaces.");
            if (!Directory.Exists(Workspace))
            {
                var parent = Path.GetDirectoryName(Workspace)!;
                for (string? current = parent; current is not null; current = Path.GetDirectoryName(current))
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("The workspace parent cannot contain links.");
                PrivateStorage.CreateNewDirectory(Workspace);
            }
            var taskId = "developer-" + Guid.NewGuid().ToString("N");
            PrivateStorage.RequireOwnerOnly(Workspace);
            var journalPath = Path.Combine(Workspace, "task-journal");
            if (!Directory.Exists(journalPath)) PrivateStorage.CreateNewDirectory(journalPath);
            PrivateStorage.RequireOwnerOnly(journalPath);
            using var journal = new TaskJournal(journalPath);
            var listener = new WindowsDeveloperRunner(AppendLog);
            var capacity = new ResourceRequest(1, 0, 0, true);
            await using var core = new TaskOrchestrator([listener], new VerifiedFileStore(Workspace), journal, capacity,
                maximumTasks: 1024, maximumTaskDuration: TimeSpan.FromHours(8));
            core.Submit([new(taskId, spec, [], capacity)]);
            using var watcher = CancellationTokenSource.CreateLinkedTokenSource(token);
            var updates = ObserveAsync(core, taskId, watcher.Token);
            try { await core.RunUntilIdleAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !_closed) { }
            finally { await watcher.CancelAsync(); await updates; }
            if (_closed) return;
            var outcome = core.Snapshot().Single(row => row.TaskId == taskId);
            var headline = listener.CommittedInstallExitCode is uint committed
                ? $"Approved installer exited · code {committed}"
                : $"{action} · {outcome.State.ToUpperInvariant()} · exit {outcome.RawExitCode?.ToString() ?? "unavailable"}";
            if (action == WindowsDeveloperAction.Build && outcome.State == "succeeded" && _catalogue is not null)
            {
                var id = listener.BuiltId ?? throw new IOException("The build worker did not report its build ID.");
                ActivityPhase = "Running offline verification";
                var smoke = await WindowsDeveloperRunner.RunAsync(spec with { Action = WindowsDeveloperAction.Smoke, BuildId = id }, AppendLog, token);
                if (smoke.ExitCode != 0) throw new IOException("Offline verification did not pass. See technical details.");
                var exported = await WindowsDeveloperRunner.RunAsync(spec with { Action = WindowsDeveloperAction.Export, BuildId = id }, null, token);
                if (exported.ExitCode != 0) throw new IOException("Runtime export failed. " + exported.Errors);
                using var json = JsonDocument.Parse(exported.Output);
                headline = await PublishAsync(Text(json.RootElement, "path"), Text(json.RootElement, "sha256"), null, Profile, token);
            }
            bool installing = action == WindowsDeveloperAction.Install;
            using var refresh = token.IsCancellationRequested
                ? new CancellationTokenSource()
                : CancellationTokenSource.CreateLinkedTokenSource(token);
            refresh.CancelAfter(TimeSpan.FromSeconds(45));
            _refresh = refresh;
            bool refreshed;
            try
            {
                refreshed = await ReadAsync(spec with { Action = installing ? WindowsDeveloperAction.Scan : WindowsDeveloperAction.List },
                    refresh.Token, selectNewestBuild: action == WindowsDeveloperAction.Build);
            }
            catch (OperationCanceledException) when (refresh.IsCancellationRequested) { refreshed = false; }
            finally { _refresh = null; }
            Status = headline + (refreshed ? installing ? " · dependencies rescanned" : "" : " · refresh failed");
            return;
        }
        await ReadAsync(spec, token);
    }

    private async Task<string> PublishAsync(string path, string sha, string? version, string profile, CancellationToken token)
    {
        ActivityPhase = "Publishing the verified runtime";
        var entry = await Task.Run(() => _catalogue!.PublishAsync(path, sha, version, profile, token), token);
        BuildPublished?.Invoke();
        return $"Verified Tor {entry.Version} · {entry.Status}";
    }

    private async Task ObserveAsync(TaskOrchestrator core, string taskId, CancellationToken token)
    {
        try
        {
            await foreach (var row in core.WatchProgressAsync(token))
            {
                if (row.TaskId != taskId) continue;
                Status = $"{row.State} · {row.Phase}";
                if (row.State is not ("queued" or "running" or "cancelling")) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    [SupportedOSPlatform("windows")]
    private async Task<bool> ReadAsync(WindowsDeveloperCommand spec, CancellationToken token, bool selectNewestBuild = false)
    {
        if (spec.Action == WindowsDeveloperAction.Scan)
        {
            _ready = false;
            DependencyGroups = [];
            Report = "";
            if (!(_windowsPythonAvailable?.Invoke() ?? WindowsDeveloperRunner.HasPython))
            {
                SetDependencyGroups([new("host-python", "MISSING", "Windows x64 Python 3.12 or later for Developer · required",
                    "No Python executable was found in the supported locations.", "",
                    @"Install Python x64 into C:\Program Files\Python314 from https://www.python.org/downloads/windows/, then scan again.")]);
                Status = "Preflight BLOCKED · Windows Python is missing.";
                return false;
            }
        }
        var result = await WindowsDeveloperRunner.RunAsync(spec, null, token);
        if (result.ExitCode != 0)
        {
            Status = $"BLOCKED · exit {result.ExitCode}";
            Report = result.Errors;
            return false;
        }
        using var document = JsonDocument.Parse(result.Output);
        var data = document.RootElement;
        if (spec.Action == WindowsDeveloperAction.Scan)
        {
            ReadDependencies(data.GetProperty("dependencies"), windows: true);
            _ready = Text(data, "status") == "AVAILABLE";
            Status = _ready ? "Preflight AVAILABLE · compile is ready to start." : "Preflight BLOCKED · review required dependencies.";
            Report = JsonSerializer.Serialize(new { host = data.GetProperty("host"), resources = data.GetProperty("resources") },
                new JsonSerializerOptions { WriteIndented = true });
        }
        else if (spec.Action == WindowsDeveloperAction.PlanInstall)
        {
            ReadInstallPlan(data);
        }
        else
        {
            ReadBuilds(data, selectNewestBuild ? null : Selected?.Id);
        }
        return true;
    }

    internal void ReadInstallPlan(JsonElement data)
    {
        ResetInstallApproval();
        if (Text(data, "status") == "AVAILABLE") _installApproval = Text(data, "approvalSha256");
        Status = "Installation plan · " + Text(data, "status");
        PlanDetails = Format(data);
        InstallCommand.Invalidate();
    }

    private void ResetInstallApproval()
    {
        _installApproval = null;
        InstallConfirmed = false;
        PlanDetails = "";
    }

    internal void ReadDependencies(JsonElement items, bool windows, JsonElement remedies = default)
    {
        SetDependencyGroups(items.EnumerateArray().Select(item =>
        {
            var id = Text(item, "id");
            var method = windows ? $"{Text(item, "installationMethod")} {Text(item, "sourceUrl")}".Trim()
                : remedies.ValueKind == JsonValueKind.Object ? Text(remedies, id) : Text(item, "owner");
            return new DeveloperDependency(id, Text(item, "status"), Text(item, "requirement") +
                (item.GetProperty("optional").GetBoolean() ? " · optional" : " · required"),
                $"{Text(item, "detectedVersion")} {Text(item, "reason")}".Trim(), Text(item, "path"), method);
        }).ToArray());
    }

    private void SetDependencyGroups(IReadOnlyList<DeveloperDependency> rows)
    {
        static bool IsSource(DeveloperDependency row) => row.Name.StartsWith("source-", StringComparison.Ordinal)
            || row.Name == "windows-source-patch";
        DependencyGroups =
        [
            new("Build requirements", rows.Where(row => !IsSource(row)).ToArray()),
            new("Source inputs", rows.Where(IsSource).ToArray())
        ];
    }

    private void ReadBuilds(JsonElement data, string? previous)
    {
        Builds = data.GetProperty("builds").EnumerateArray().Select(item => new DeveloperBuild(Text(item, "id"),
            Text(item, "state"), Text(item, "version"), Text(item, "profile"), Text(item, "smokeState"), item.Clone())).ToArray();
        CompareWith = null;
        Selected = Builds.FirstOrDefault(item => item.Id == previous) ?? Builds.FirstOrDefault();
        RefreshSelection();
        Status = $"{Builds.Count} recorded builds.";
    }

    private static string Format(JsonElement data) => JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
    private static string Text(JsonElement value, string name) => value.TryGetProperty(name, out var item) ? item.ToString() : "";

    private void AppendLog(string line)
    {
        const string marker = "[phase] ";
        const string running = " · running";
        var phase = line.StartsWith(marker, StringComparison.Ordinal) ? line[marker.Length..] :
            IsLinux && line.EndsWith(running, StringComparison.Ordinal) ? line[..^running.Length] : null;
        if (phase is { Length: > 0 and <= 96 })
            _dispatcher.Post(() =>
            {
                if (_active is null) return;
                ActivityPhase = phase;
                if (!phase.StartsWith("installing", StringComparison.Ordinal)) return;
                ActivityPhase = "System authentication and package installation";
                _installCommitted = true;
                CancelCommand.Invalidate();
            });
        lock (_pendingLog)
        {
            bool schedule = _pendingLog.Length == 0;
            if (_pendingLog.Length < 64_000) _pendingLog.AppendLine(line);
            if (schedule) _dispatcher.Post(FlushLog);
        }
    }
    private readonly System.Text.StringBuilder _pendingLog = new();
    private void FlushLog()
    {
        lock (_pendingLog)
        {
            var combined = Log + _pendingLog;
            Log = combined.Length <= 64_000 ? combined : combined[^64_000..];
            _pendingLog.Clear();
        }
    }
    private void RefreshSelection()
    {
        ApproveRuntime = false;
        Report = Selected is null ? "" : CompareWith is null ? Format(Selected.Details)
            : Format(Selected.Details) + Environment.NewLine + Format(CompareWith.Details);
        SmokeCommand.Invalidate();
        ActivateCommand.Invalidate();
        ExportCommand.Invalidate();
    }

    private Task RollbackAsync()
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        try
        {
            WindowsRuntimeSelection.ForCurrentUser().Rollback(_bundledRuntime!);
            Status = "Previous runtime restored. Restart Tor Manager to select it.";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        { Status = "Rollback BLOCKED · " + error.Message; }
        return Task.CompletedTask;
    }
    private void InputsChanged()
    {
        _ready = false;
        _approval = null;
        Confirmed = false;
        ResetInstallApproval();
        Selected = CompareWith = null;
        Builds = [];
        DependencyGroups = [];
        Report = "";
        Status = "Inputs changed. Run preflight again.";
        Invalidate();
    }
    private void Invalidate()
    {
        Changed(nameof(Idle));
        Changed(nameof(ScanSummary));
        Changed(nameof(CanApproveCompilation));
        foreach (var command in _commands) command.Invalidate();
        CancelCommand.Invalidate();
    }

    public async Task CloseAsync()
    {
        _closed = true;
        _refresh?.Cancel();
        if (!_installCommitted) _cancellation?.Cancel();
        if (_active is not null)
        {
            try { await _active; }
            catch (OperationCanceledException) { }
        }
    }
}
