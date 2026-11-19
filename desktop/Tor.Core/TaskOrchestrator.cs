using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Tor.Contracts;

namespace Tor.Core;

public sealed record TaskLog(DateTimeOffset TimestampUtc, string TaskId, long Sequence,
    TaskMessage Event, uint? RawExitCode, int? TerminationSignal);

/// <summary>Bounded, dependency-aware task lifecycle; adapters own process cancellation and exit collection.</summary>
public sealed class TaskOrchestrator : ITaskService, IAsyncDisposable
{
    private sealed class Entry(TaskSubmission? submission, TaskProgress progress)
    {
        public TaskSubmission? Submission { get; } = submission;
        public TaskProgress Progress { get; set; } = progress;
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Active { get; set; }
        public string CancellationReason { get; set; } = "deadline-exceeded";
    }
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<CommandKind, ITaskHandler> handlers;
    private readonly List<Channel<TaskProgress>> subscribers = [];
    private readonly Queue<TaskLog> logs = new();
    private readonly TaskJournal journal;
    private readonly VerifiedFileStore files;
    private readonly ResourceRequest capacity;
    private readonly int maximumTasks;
    private readonly TimeSpan maximumTaskDuration;
    private readonly SemaphoreSlim pump = new(1, 1);
    private bool journalNeedsRepair;
    private bool disposed;
    private bool stopping;

    public TaskOrchestrator(IEnumerable<ITaskHandler> handlers, VerifiedFileStore files,
        TaskJournal journal, ResourceRequest capacity, int maximumTasks = 256,
        string interruptionReason = "app-crash", TimeSpan? maximumTaskDuration = null)
    {
        capacity.Validate();
        if (maximumTasks is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(maximumTasks));
        if (interruptionReason is not ("app-crash" or "runner-crash" or "runner-lost"))
            throw new ArgumentException("Explicit crash/loss reason required", nameof(interruptionReason));
        this.handlers = handlers.ToDictionary(x => x.Kind);
        this.files = files; this.journal = journal; this.capacity = capacity; this.maximumTasks = maximumTasks;
        this.maximumTaskDuration = maximumTaskDuration ?? TimeSpan.FromMinutes(30);
        if (this.maximumTaskDuration <= TimeSpan.Zero || this.maximumTaskDuration > TimeSpan.FromHours(24))
            throw new ArgumentOutOfRangeException(nameof(maximumTaskDuration));
        var recovered = journal.Read();
        foreach (var log in journal.ReadLogs()) logs.Enqueue(log);
        if (recovered.Count > maximumTasks) throw new InvalidDataException("Recovered task capacity exceeded");
        foreach (var previous in recovered)
        {
            var row = previous;
            if (previous.State is "running" or "cancelling")
                row = previous with { Sequence = checked(previous.Sequence + 1), TimestampUtc = DateTimeOffset.UtcNow,
                    Phase = "recovery", State = "interrupted", Completed = null, Total = null, Unit = null,
                    CancellationSupported = false, ReasonCode = interruptionReason, RawExitCode = null,
                    TerminationSignal = null, Message = "Previous task outcome unknown after runner/application loss" };
            else if (previous.State == "queued")
                row = previous with { Sequence = checked(previous.Sequence + 1), TimestampUtc = DateTimeOffset.UtcNow,
                    State = "blocked", ReasonCode = "recovery-review-required", CancellationSupported = false,
                    Message = "Queued work requires explicit resubmission after recovery" };
            entries.Add(row.TaskId, new Entry(null, row));
        }
        Persist(); // Recovery never reconstructs executable commands or silently starts side effects.
    }

    public IReadOnlyList<TaskProgress> Snapshot()
    {
        lock (gate) return entries.Values.Select(x => x.Progress).ToArray();
    }
    public IReadOnlyList<TaskLog> Logs()
    {
        lock (gate) return logs.ToArray();
    }
    public void Submit(IReadOnlyList<TaskSubmission> graph)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed || stopping, this);
            if (graph.Count == 0 || graph.Count > maximumTasks)
                throw new InvalidOperationException("Bounded task queue capacity exceeded");
            // Freeze/recognize every command before mutating queue state. A public
            // unsupported subtype must reject the complete graph, not only its tail.
            var prepared = graph.Select(task =>
            {
                if (task.DependsOn.Count > maximumTasks || task.Command.Inputs.Count > 64 || task.Command.OutputRefs.Count > 32)
                    throw new InvalidDataException("Task edge/input/output capacity exceeded");
                return task with { DependsOn = task.DependsOn.ToArray(), Command = Freeze(task.Command) };
            }).ToArray();
            var incoming = prepared.ToDictionary(x => x.Id, StringComparer.Ordinal);
            foreach (var task in prepared)
            {
                ContractReference.Require(task.Id);
                if (entries.ContainsKey(task.Id) || journal.IsArchived(task.Id))
                    throw new InvalidDataException("Task ID already used");
                task.Resources.Validate();
                if (task.DependsOn.Count > maximumTasks || task.Command.Inputs.Count > 64 || task.Command.OutputRefs.Count > 32)
                    throw new InvalidDataException("Task edge/input/output capacity exceeded");
                if (!handlers.ContainsKey(task.Command.Kind)) throw new InvalidDataException("No typed command handler registered");
                foreach (var dep in task.DependsOn)
                {
                    ContractReference.Require(dep);
                    if (!incoming.ContainsKey(dep) && !entries.ContainsKey(dep)) throw new InvalidDataException("Unknown dependency");
                }
                if (task.DependsOn.Distinct(StringComparer.Ordinal).Count() != task.DependsOn.Count)
                    throw new InvalidDataException("Duplicate dependency");
                foreach (var output in task.Command.OutputRefs) files.Resolve(output);
                if (task.Command.OutputRefs.Distinct(StringComparer.Ordinal).Count() != task.Command.OutputRefs.Count)
                    throw new InvalidDataException("Duplicate mutable output claim");
                if (task.Command.OutputRefs.Where((value, index) => task.Command.OutputRefs.Skip(index + 1).Any(other => Overlaps(value, other))).Any())
                    throw new InvalidDataException("Overlapping mutable output claims");
                if (task.RetryOfTaskId is { } retry)
                {
                    ContractReference.Require(retry);
                    if (!entries.TryGetValue(retry, out var original) || !Terminal(original.Progress.State) || original.Progress.State == "succeeded")
                        throw new InvalidDataException("Retry lineage must identify an existing unsuccessful terminal task");
                }
            }
            var visiting = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            void Visit(string id)
            {
                if (!incoming.ContainsKey(id) || visited.Contains(id)) return;
                if (!visiting.Add(id)) throw new InvalidDataException("Task dependency cycle");
                foreach (var dep in incoming[id].DependsOn) Visit(dep);
                visiting.Remove(id); visited.Add(id);
            }
            foreach (var id in incoming.Keys) Visit(id);
            var archived = new HashSet<string>(StringComparer.Ordinal);
            int needed = entries.Count + prepared.Length - maximumTasks;
            if (needed > 0)
            {
                var protectedIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var task in prepared.Concat(entries.Values
                    .Where(x => !Terminal(x.Progress.State)).Select(x => x.Submission!)))
                {
                    protectedIds.UnionWith(task.DependsOn);
                    if (task.RetryOfTaskId is { } retry) protectedIds.Add(retry);
                }
                archived.UnionWith(entries.Values.Where(x => !x.Active && Terminal(x.Progress.State) &&
                        !protectedIds.Contains(x.Progress.TaskId)).OrderBy(x => x.Progress.TimestampUtc)
                    .Take(needed).Select(x => x.Progress.TaskId));
                if (archived.Count < needed) throw new InvalidOperationException("Bounded task queue capacity exceeded");
            }
            var staged = prepared.Select(task =>
            {
                var progress = new TaskProgress(1, task.Id, null, 0, DateTimeOffset.UtcNow, "queued", "queued",
                    null, null, null, "Task queued", true, task.RetryOfTaskId, null, null, null, "task-logs.json");
                return new Entry(task, progress);
            }).ToArray();
            var previousRows = entries.Values.Select(x => x.Progress).ToArray();
            var proposedLogs = logs.Concat(staged.Select(item => new TaskLog(item.Progress.TimestampUtc,
                item.Progress.TaskId, item.Progress.Sequence, TaskMessage.Queued, null, null))).TakeLast(256).ToArray();
            try
            {
                // Both durable writes must succeed before admission is acknowledged,
                // mutable queue/log state changes, or subscribers see a queued event.
                foreach (var id in archived) journal.Archive(entries[id].Progress);
                journal.Write(previousRows.Where(x => !archived.Contains(x.TaskId)).Concat(staged.Select(x => x.Progress)).ToArray());
                journal.WriteLogs(proposedLogs);
            }
            catch (Exception admissionError) when (admissionError is not OutOfMemoryException and not StackOverflowException)
            {
                foreach (var item in staged) item.Cancellation.Dispose();
                try { journal.Write(previousRows); }
                catch (Exception rollbackError) when (rollbackError is not OutOfMemoryException and not StackOverflowException)
                { throw new AggregateException("Admission rejected; durable journal rollback also failed", admissionError, rollbackError); }
                throw;
            }
            foreach (var id in archived)
            {
                entries[id].Cancellation.Dispose();
                entries.Remove(id);
            }
            foreach (var item in staged) entries.Add(item.Progress.TaskId, item);
            ReplaceLogs(proposedLogs);
            journalNeedsRepair = false;
            foreach (var item in staged)
                foreach (var subscriber in subscribers) subscriber.Writer.TryWrite(item.Progress);
        }
    }

    private static TaskCommand Freeze(TaskCommand command) => command switch
    {
        DependencyProbeCommand p => new DependencyProbeCommand(p.Inputs.ToArray()),
        NativeLinuxBuildCommand p => new NativeLinuxBuildCommand(p.Request, p.BuildInputs.ToArray(), p.OutputRefs.ToArray()),
        WindowsTorSessionCommand p => new WindowsTorSessionCommand(p.Executable, p.RuntimeInputs.ToArray(), p.OnlineSocksPort),
        LinuxTorSessionCommand p => p with { },
        WindowsDeveloperCommand p => p with { },
        _ => throw new InvalidDataException("Unrecognized typed command")
    };

    public void Cancel(string taskId)
    {
        lock (gate)
        {
            var item = entries[taskId];
            if (item.Progress.State == "queued")
                Set(item, "cancelled", TaskPhase.Complete, TaskMessage.Cancelled, reason: "user-cancelled");
            else if (item.Progress.State == "running")
            {
                item.CancellationReason = "user-cancelled";
                try { Set(item, "cancelling", TaskPhase.Stopping, TaskMessage.Cancelling, reason: "user-cancelled"); }
                finally { item.Cancellation.Cancel(); } // Disk/log failure must never prevent process cancellation.
            }
            else if (item.Progress.State == "cancelling") item.Cancellation.Cancel();
        }
    }

    public void Retry(string originalId, string newId)
    {
        lock (gate)
        {
            var old = entries[originalId];
            if (!Terminal(old.Progress.State) || old.Progress.State == "succeeded" || old.Submission is null)
                throw new InvalidOperationException("Retry requires an explicit resubmittable unsuccessful task");
            Submit([old.Submission with { Id = newId, RetryOfTaskId = originalId }]);
        }
    }

    public async Task RunUntilIdleAsync(CancellationToken cancellationToken = default)
    {
        await pump.WaitAsync(cancellationToken).ConfigureAwait(false);
        var failures = new List<Exception>();
        void CancelPending()
        {
            lock (gate)
                foreach (var row in entries.Values.Where(x => x.Progress.State is "running" or "queued").ToArray())
                {
                    try { Cancel(row.Progress.TaskId); }
                    catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException) { failures.Add(error); }
                }
        }
        using var cancellation = cancellationToken.Register(CancelPending);
        try
        {
            while (true)
            {
                List<Task> running;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed || stopping, this);
                    var cancelling = cancellationToken.IsCancellationRequested;
                    if (cancelling) CancelPending();
                    // A fault is reported once. A later run can reconcile storage and continue.
                    var completed = active.Where(t => t.IsCompleted).ToArray();
                    foreach (var task in completed) active.Remove(task);
                    failures.AddRange(completed.Where(t => t.IsFaulted).SelectMany(t => t.Exception!.InnerExceptions));
                    if ((!cancelling || active.Count == 0) && failures.Count > 0)
                    {
                        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
                        throw new AggregateException("Task execution failed", failures);
                    }
                    if (!cancelling) StartReadyWork(cancellationToken);
                    running = active.ToList();
                    if (running.Count == 0) break;
                }
                // Cancellation enters the task state machine; wait for adapter cleanup, never abandon its task.
                await Task.WhenAny(running).ConfigureAwait(false);
            }
        }
        finally { pump.Release(); }
    }

    private void StartReadyWork(CancellationToken cancellationToken)
    {
        if (journalNeedsRepair)
        {
            journal.WriteLogs(logs.ToArray());
            Persist();
            journalNeedsRepair = false;
        }
        foreach (var row in entries.Values.Where(x => x.Progress.State == "queued").ToArray())
        {
            var task = row.Submission!;
            if (task.DependsOn.Any(id => Terminal(entries[id].Progress.State) && entries[id].Progress.State != "succeeded"))
                Set(row, "blocked", TaskPhase.Complete, TaskMessage.Blocked, reason: "dependency-unsuccessful");
            else if (Exceeds(task.Resources, capacity))
                Set(row, "blocked", TaskPhase.Complete, TaskMessage.Blocked, reason: "resource-budget-exceeded");
            else if (!cancellationToken.IsCancellationRequested && task.DependsOn.All(id => entries[id].Progress.State == "succeeded") && CanAdmit(task))
            {
                Set(row, "running", TaskPhase.Preparing, TaskMessage.Started);
                row.Active = true;
                active.Add(ExecuteAsync(row));
            }
        }
    }
    private readonly List<Task> active = [];
    private static bool Exceeds(ResourceRequest request, ResourceRequest available) =>
        request.Slots > available.Slots || request.MemoryBytes > available.MemoryBytes || request.DiskBytes > available.DiskBytes;
    private bool CanAdmit(TaskSubmission task)
    {
        var running = entries.Values.Where(x => x.Active).Select(x => x.Submission!).ToArray();
        if (task.Resources.Slots > capacity.Slots - running.Sum(x => (long)x.Resources.Slots) ||
            task.Resources.MemoryBytes > capacity.MemoryBytes - running.Sum(x => x.Resources.MemoryBytes) ||
            task.Resources.DiskBytes > capacity.DiskBytes - running.Sum(x => x.Resources.DiskBytes) ||
            (task.Resources.Heavy && running.Any(x => x.Resources.Heavy))) return false;
        var outputs = running.SelectMany(x => x.Command.OutputRefs).ToArray();
        return !task.Command.OutputRefs.Any(value => outputs.Any(other => Overlaps(value, other)));
    }
    private static bool Overlaps(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
        first.StartsWith(second + "/", StringComparison.OrdinalIgnoreCase) || second.StartsWith(first + "/", StringComparison.OrdinalIgnoreCase);
    private async Task ExecuteAsync(Entry item)
    {
        // Ensure adapter work cannot run synchronously while the admission lock is held.
        await Task.Yield();
        try
        {
            TaskExecutionResult? result = null;
            try
            {
                foreach (var input in item.Submission!.Command.Inputs) files.Verify(input);
                if (item.Submission.Command is not (WindowsTorSessionCommand or LinuxTorSessionCommand))
                    item.Cancellation.CancelAfter(maximumTaskDuration);
                item.Cancellation.Token.ThrowIfCancellationRequested();
                var context = new TaskExecutionContext((phase, done, total, unit) =>
                {
                    lock (gate)
                    {
                        if (item.Progress.State == "running") Set(item, "running", phase, TaskMessage.Progress, done: done, total: total, unit: unit);
                    }
                });
                var observed = await handlers[item.Submission.Command.Kind].ExecuteAsync(item.Submission.Command, context, item.Cancellation.Token).ConfigureAwait(false);
                if (observed.Signal is < 1 or > 127 || (observed.Signal is not null && observed.ExitCode is not null))
                    throw new InvalidDataException("Invalid adapter process result");
                if (!item.Cancellation.IsCancellationRequested && observed.BlockedReason is null &&
                    observed.FailureReason is null && observed.WindowsFailure is null && observed.ExitCode == 0 && observed.Signal is null)
                {
                    var outputs = observed.Outputs ?? Array.Empty<VerifiedFile>();
                    if (outputs.Select(x => x.Ref).Distinct(StringComparer.Ordinal).Count() != outputs.Count ||
                        !outputs.Select(x => x.Ref).Order().SequenceEqual(item.Submission.Command.OutputRefs.Order()))
                        throw new InvalidDataException("Produced outputs differ from verified claims");
                    foreach (var output in outputs) files.Verify(output);
                }
                result = observed;
            }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            {
                // Handler/verification details may contain credentials. Classify without logging them.
            }

            // Journal faults here must surface to the pump instead of being mistaken for a handler failure.
            lock (gate)
            {
                if (item.Cancellation.IsCancellationRequested)
                    CompleteCancellation(item, result?.ExitCode, result?.Signal);
                else if (result is null)
                    Set(item, "failed", TaskPhase.Complete, TaskMessage.Failed, reason: "adapter-or-verification-failed");
                else if (result.BlockedReason is not null)
                    Set(item, "blocked", TaskPhase.Complete, TaskMessage.Blocked, result.ExitCode, result.Signal, "adapter-blocked");
                else if (result.FailureReason is not null || result.WindowsFailure is not null)
                    Set(item, "failed", TaskPhase.Complete, TaskMessage.Failed, result.ExitCode, result.Signal,
                        SafeFailureReason(item.Submission?.Command, result.WindowsFailure));
                else if (result.ExitCode != 0 || result.Signal is not null)
                    Set(item, "failed", TaskPhase.Complete, TaskMessage.Failed, result.ExitCode, result.Signal, "process-failed");
                else
                    Set(item, "succeeded", TaskPhase.Complete, TaskMessage.Succeeded, result.ExitCode);
            }
        }
        finally { lock (gate) item.Active = false; }
    }

    private static string SafeFailureReason(TaskCommand? command, WindowsTorFailure? failure)
    {
        if (command is not (WindowsTorSessionCommand { OnlineSocksPort: not null } or LinuxTorSessionCommand { OnlineSocksPort: not null }))
            return "adapter-failed";
        return failure switch
        {
            WindowsTorFailure.SocksPortInUse => "socks-port-in-use",
            WindowsTorFailure.SocksPortUnavailable => "socks-port-unavailable",
            WindowsTorFailure.UnverifiedSocksListener => "unverified-socks-listener",
            WindowsTorFailure.BootstrapTimeout => "tor-bootstrap-timeout",
            WindowsTorFailure.ControlLost => "tor-control-lost",
            WindowsTorFailure.UnexpectedExit => "unexpected-tor-exit",
            _ => "adapter-failed"
        };
    }

    private void CompleteCancellation(Entry item, uint? exit = null, int? signal = null)
    {
        try
        {
            if (item.Progress.State == "running") Set(item, "cancelling", TaskPhase.Stopping, TaskMessage.Cancelling, reason: item.CancellationReason);
        }
        finally { Set(item, "cancelled", TaskPhase.Complete, TaskMessage.Cancelled, exit, signal, item.CancellationReason); }
    }

    private void Set(Entry item, string state, TaskPhase phase, TaskMessage message, uint? exit = null,
        int? signal = null, string? reason = null, double? done = null, double? total = null, string? unit = null)
    {
        if (!Allowed(item.Progress.State, state)) throw new InvalidOperationException("Illegal task transition");
        var row = item.Progress with { Sequence = checked(item.Progress.Sequence + 1), TimestampUtc = DateTimeOffset.UtcNow,
            State = state, Phase = phase.ToString().ToLowerInvariant(), Message = message.ToString(), Completed = done,
            Total = total, Unit = unit, ReasonCode = reason, RawExitCode = exit, TerminationSignal = signal,
            CancellationSupported = state is "running" or "queued" };
        row.Validate();
        var proposedLogs = WithLog(row, message);
        bool logWritten = false;
        try
        {
            journal.WriteLogs(proposedLogs);
            logWritten = true;
            journal.Write(entries.Values.Select(x => x == item ? row : x.Progress).ToArray());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            RecordPublicationFailure(item, row, message, logWritten);
            throw;
        }
        item.Progress = row;
        ReplaceLogs(proposedLogs);
        journalNeedsRepair = false;
        foreach (var subscriber in subscribers) subscriber.Writer.TryWrite(row);
    }

    private void RecordPublicationFailure(Entry item, TaskProgress row, TaskMessage message, bool logWritten)
    {
        if (message is TaskMessage.Started or TaskMessage.Succeeded)
        {
            // Running/success was never committed. If a proposed log reached disk, leave its sequence unused.
            var starting = message == TaskMessage.Started;
            message = starting ? TaskMessage.Blocked : TaskMessage.Failed;
            row = row with { State = starting ? "blocked" : "failed", Phase = "complete", Message = message.ToString(),
                ReasonCode = starting ? "journal-start-failed" : "journal-result-failed", CancellationSupported = false,
                Sequence = logWritten ? checked(row.Sequence + 1) : row.Sequence };
        }
        ReplaceLogs(WithLog(row, message));
        item.Progress = row;
        journalNeedsRepair = true;
        // Preserve the authoritative task state even if a log cannot be written. Reconcile both files
        // before a later run can schedule work. The original exception is still reported to the caller.
        try { Persist(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        if (logWritten)
        {
            try { journal.WriteLogs(logs.ToArray()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
    }

    private void Persist() => journal.Write(entries.Values.Select(x => x.Progress).ToArray());
    private TaskLog[] WithLog(TaskProgress row, TaskMessage message) => logs.Append(
        new TaskLog(row.TimestampUtc, row.TaskId, row.Sequence, message, row.RawExitCode, row.TerminationSignal)).TakeLast(256).ToArray();
    private void ReplaceLogs(TaskLog[] rows)
    {
        logs.Clear();
        foreach (var row in rows) logs.Enqueue(row);
    }
    private static bool Terminal(string state) => state is "succeeded" or "failed" or "blocked" or "cancelled" or "interrupted";
    public static bool Allowed(string from, string to) => from switch
    {
        "queued" => to is "running" or "cancelled" or "blocked",
        "running" => to is "running" or "cancelling" or "succeeded" or "failed" or "blocked" or "interrupted",
        "cancelling" => to is "cancelled" or "failed" or "interrupted",
        _ => false
    };
    public async IAsyncEnumerable<TaskProgress> WatchProgressAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<TaskProgress>(new BoundedChannelOptions(64)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed || stopping, this);
            if (subscribers.Count >= 16) throw new InvalidOperationException("Subscriber capacity exceeded");
            subscribers.Add(channel);
        }
        try { await foreach (var row in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return row; }
        finally { lock (gate) subscribers.Remove(channel); }
        // A sequence gap means resynchronize with Snapshot(); durable latest states never depend on the stream.
    }
    public async ValueTask DisposeAsync()
    {
        var failures = new List<Exception>();
        lock (gate)
        {
            if (disposed || stopping) return;
            stopping = true;
            foreach (var item in entries.Values.Where(x => x.Progress.State is "queued" or "running" or "cancelling").ToArray())
            {
                try { Cancel(item.Progress.TaskId); }
                catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException) { failures.Add(error); }
            }
            foreach (var item in entries.Values.Where(x => x.Active && !x.Cancellation.IsCancellationRequested))
            {
                try { item.Cancellation.Cancel(); }
                catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException) { failures.Add(error); }
            }
        }
        await pump.WaitAsync().ConfigureAwait(false);
        try
        {
            try { await Task.WhenAll(active).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException) { failures.Add(error); }
        }
        finally
        {
            lock (gate)
            {
                foreach (var channel in subscribers) channel.Writer.TryComplete();
                foreach (var item in entries.Values) item.Cancellation.Dispose();
                disposed = true;
                journal.Dispose();
            }
            pump.Release();
        }
        if (failures.Count > 0) throw new AggregateException("Task cleanup completed with journal/adapter failures", failures);
    }
}
