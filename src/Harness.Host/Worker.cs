// Harness.WinUI — Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Microsoft.Extensions.Hosting;

namespace Harness.Host;

/// <summary>
/// The loop: queue what is due and start jobs. One job works at a time; a job that is waiting to be approved doesn't count,
/// so a question nobody has answered doesn't hold up the rest.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class Worker(HostPaths paths, JobStore store, JobRunner runner, HostLog log, ApprovalBroker? broker = null) : BackgroundService
{
    private const int MaxOpen = 8;
    private static readonly TimeSpan s_tick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_lease = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, string> _problems = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, (CancellationTokenSource Stop, Task Running)> _open = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.Write($"Started. Tasks: {paths.Tasks}");
        // There is one host per state folder, so whatever is marked as running was abandoned.
        store.Recover(DateTimeOffset.UtcNow, all: true);
        while (!stoppingToken.IsCancellationRequested)
        {
            // Taken before looking, so a job handed in meanwhile isn't slept through.
            var changed = broker?.NextChange;
            try
            {
                QueueOneTime(DateTime.Now);
                var tasks = LoadTasks();
                foreach (var task in tasks.Values)
                {
                    if (store.EnqueueDue(task, DateTimeOffset.UtcNow, TimeZoneInfo.Local))
                        log.Write($"Queued {task.Id}.");
                }

                while (!stoppingToken.IsCancellationRequested && CanStart() && store.Claim(DateTimeOffset.UtcNow, s_lease) is { } job)
                {
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _open[job.Id] = (stop, StartAsync(job, tasks, registered.Task, stop, stoppingToken));
                    registered.SetResult();
                }
            }
            catch (Exception ex)
            {
                // Whatever went wrong (a locked database, a full disk), the host stays up and tries again.
                log.Write($"Loop error: {ex.Message}");
            }

            var tick = Task.Delay(s_tick, stoppingToken);
            await Task.WhenAny(changed is null ? tick : Task.WhenAny(tick, changed)).ConfigureAwait(false);
        }

        await Task.WhenAll(_open.Values.Select(o => o.Running)).ConfigureAwait(false);
        log.Write("Stopped.");
    }

    /// <summary>
    /// Queues the one-time tasks whose moment has come (also one that passed while the host was off). The job keeps its own
    /// copy of the file, and the file is turned off first, so it can't be queued twice.
    /// </summary>
    public void QueueOneTime(DateTime now)
    {
        foreach (var task in LoadTasks().Values.Where(t => t.At <= now))
        {
            var file = Path.Combine(paths.Tasks, task.Id + ".yaml");
            try
            {
                var definition = File.ReadAllText(file);
                File.Move(file, file + ".off", overwrite: true);
                store.Enqueue(task.Id, DateTimeOffset.UtcNow, definition);
                log.Write($"Queued {task.Id} (once).");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Write($"{task.Id}: {ex.Message}");
            }
        }
    }

    private bool CanStart() => _open.Count < MaxOpen && !_open.Keys.Any(id => store.Get(id)?.Status == JobStatus.Running);

    private async Task StartAsync(
        Job job, Dictionary<string, TaskDefinition> tasks, Task registered, CancellationTokenSource stop, CancellationToken stoppingToken)
    {
        await registered.ConfigureAwait(false);
        try
        {
            await RunAsync(job, Definition(job, tasks), stoppingToken, stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.Write($"Job {job.Id}: {ex.Message}");
        }
        finally
        {
            _open.TryRemove(job.Id, out _);
            stop.Dispose();
            broker?.Changed();
        }
    }

    /// <summary>The job's own task text (submit_task), or the task file.</summary>
    public TaskDefinition? Definition(Job job, IReadOnlyDictionary<string, TaskDefinition> tasks)
    {
        if (job.Definition is null)
            return tasks.GetValueOrDefault(job.Task);
        try
        {
            return TaskDefinition.Parse(job.Task, job.Definition);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Ends a job that is queued, running or waiting; false when it had ended already.</summary>
    public bool Cancel(long id)
    {
        if (store.Get(id) is not { } job || JobStatus.IsFinal(job.Status))
            return false;
        store.Cancel(id, DateTimeOffset.UtcNow);
        if (_open.TryGetValue(id, out var open))
        {
            try
            {
                open.Stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It ended just now.
            }
        }
        log.Write($"Job {id}: cancelled.");
        broker?.Changed();
        return true;
    }

    /// <summary>The task files as they are now; one that can't be read is reported once and left out.</summary>
    public Dictionary<string, TaskDefinition> LoadTasks()
    {
        Directory.CreateDirectory(paths.Tasks);
        var tasks = new Dictionary<string, TaskDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(paths.Tasks, "*.yaml"))
        {
            try
            {
                var task = TaskDefinition.Load(file);
                tasks[task.Id] = task;
                _problems.TryRemove(file, out _);
            }
            catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
            {
                if (_problems.GetValueOrDefault(file) != ex.Message)
                {
                    _problems[file] = ex.Message;
                    log.Write($"{Path.GetFileName(file)}: {ex.Message}");
                    Notifier.Show("任務設定檔有問題", $"{Path.GetFileName(file)}: {ex.Message}");
                }
            }
        }
        return tasks;
    }

    /// <param name="stoppingToken">The host is closing: the job goes back to the queue.</param>
    /// <param name="jobToken">This job is to stop (cancelled, or the host is closing).</param>
    public async Task RunAsync(Job job, TaskDefinition? task, CancellationToken stoppingToken, CancellationToken jobToken = default)
    {
        if (task is null)
        {
            store.Fail(job.Id, "The task file is gone or can't be read.", retry: false, DateTimeOffset.UtcNow);
            log.Write($"Job {job.Id} ({job.Task}): the task file is gone or can't be read.");
            return;
        }

        log.Write($"Job {job.Id} ({task.Id}): started, try {job.Attempts}.");
        store.DropPending(job.Id);
        if (!jobToken.CanBeCanceled)
            jobToken = stoppingToken;
        using var finished = new CancellationTokenSource();
        var heartbeat = RenewAsync(job.Id, finished.Token);
        try
        {
            var result = await runner.RunAsync(task, job.Id, jobToken, broker is null ? null : (job, broker, store)).ConfigureAwait(false);
            jobToken.ThrowIfCancellationRequested();
            store.Complete(job.Id, result.ReportPath, result.InputTokens, result.OutputTokens, DateTimeOffset.UtcNow);
            log.Write($"Job {job.Id} ({task.Id}): done, {result.ReportPath}");
            if (task.Notify)
                Notifier.Show($"{task.Name}：完成", "點一下看結果", job.Id);
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            store.Release(job.Id);
            log.Write($"Job {job.Id} ({task.Id}): put back, the host is closing.");
        }
        catch (Exception) when (jobToken.IsCancellationRequested)
        {
            // Cancel() has recorded it already.
        }
        catch (Exception ex)
        {
            var again = store.Fail(job.Id, ex.Message, retry: ex is not JobRefusedException, DateTimeOffset.UtcNow);
            log.Write($"Job {job.Id} ({task.Id}): {(again ? "will retry" : "failed")}: {ex.Message}");
            if (!again && task.Notify)
                Notifier.Show($"{task.Name}：失敗", ex.Message, job.Id);
        }
        finally
        {
            await finished.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }
    }

    private async Task RenewAsync(long id, CancellationToken finished)
    {
        while (!finished.IsCancellationRequested)
        {
            await Task.Delay(s_lease / 4, finished).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!finished.IsCancellationRequested)
                store.Renew(id, DateTimeOffset.UtcNow, s_lease);
        }
    }
}
