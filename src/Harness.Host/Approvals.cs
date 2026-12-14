// Harness.WinUI — Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Harness.Core.Tools;
using Microsoft.Extensions.AI;

namespace Harness.Host;

public static class Decisions
{
    public const string Pending = "pending";
    public const string Once = "once";
    public const string Job = "job";
    public const string Always = "always";
    public const string Deny = "deny";

    public static readonly IReadOnlyList<string> Answers = [Once, Job, Always, Deny];

    public static ToolApprovalDecision ToTool(string decision) => decision switch
    {
        Once => ToolApprovalDecision.AllowOnce,
        Job => ToolApprovalDecision.AllowForSession,
        Always => ToolApprovalDecision.AlwaysAllow,
        _ => ToolApprovalDecision.Deny,
    };
}

/// <summary>
/// Where a job's questions wait for a person. The waiting is in memory (a host that restarts runs the job again, and it asks
/// again); the questions and answers are in jobs.db, so an answer already given is used and not asked for twice.
/// </summary>
public sealed class ApprovalBroker(JobStore store)
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<string>> _waiting = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Raised when a new question is waiting (the host shows a notification).</summary>
    public event Action<long, string>? Asked;

    /// <summary>Completes at the next question, answer or job state change. Take it before reading the state it guards.</summary>
    public Task NextChange => Volatile.Read(ref _changed).Task;

    public void Changed() => Interlocked.Exchange(ref _changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public bool IsWaiting(long approvalId) => _waiting.ContainsKey(approvalId);

    /// <summary>Answers a waiting question; false when it isn't waiting any more.</summary>
    public bool Answer(long approvalId, string decision)
    {
        if (!_waiting.TryGetValue(approvalId, out var waiter) || !Decisions.Answers.Contains(decision)
            || !store.Decide(approvalId, decision, DateTimeOffset.UtcNow))
            return false;
        waiter.TrySetResult(decision);
        Changed();
        return true;
    }

    internal async Task<string> AskAsync(
        long jobId, int run, string tool, string arguments, string hash, string covers, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = store.AddApproval(jobId, run, tool, arguments, hash, covers, Decisions.Pending, DateTimeOffset.UtcNow);
        _waiting[id] = waiter;
        try
        {
            store.SetStatus(jobId, JobStatus.AwaitingInput);
            Changed();
            Asked?.Invoke(jobId, tool);
            try
            {
                return await waiter.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Nobody answered: no. Unless the answer arrived this very moment.
                return store.Decide(id, Decisions.Deny, DateTimeOffset.UtcNow) ? Decisions.Deny : await waiter.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            _waiting.TryRemove(id, out _);
            // While the host is closing the job stays "waiting", so it goes back to the queue without using a try.
            if (!cancellationToken.IsCancellationRequested && !store.Approvals(jobId).Any(a => _waiting.ContainsKey(a.Id)))
                store.SetStatus(jobId, JobStatus.Running);
            Changed();
        }
    }
}

/// <summary>One job's approver. It reuses what an earlier run of the job was told, and notes what was refused.</summary>
public sealed class PendingApprover(ApprovalBroker broker, JobStore store, Job job, TimeSpan timeout) : IToolApprover
{
    private readonly ConcurrentDictionary<string, byte> _denied = new();
    private readonly List<string> _refused = [];
    private readonly Lock _lock = new();
    private int _waiting;

    /// <summary>True when the first question starts waiting, false when the last one is answered: time spent waiting isn't the task's.</summary>
    public event Action<bool>? Waiting;

    public IReadOnlyList<string> Refused
    {
        get
        {
            lock (_lock)
                return [.. _refused];
        }
    }

    public bool WasDenied(string hash) => _denied.ContainsKey(hash);

    public static string Hash(string tool, IEnumerable<KeyValuePair<string, object?>> arguments)
    {
        var sorted = new SortedDictionary<string, object?>(arguments.ToDictionary(), StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tool + "\n" + JsonSerializer.Serialize(sorted, AIJsonUtilities.DefaultOptions))));
    }

    public async Task<ToolApprovalDecision> RequestApprovalAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
    {
        var hash = Hash(request.ToolName, request.Arguments);
        // Empty for a call that is asked every time (a command that chains, deletes, ...): "for this job" never covers those.
        var covers = request.CanAlwaysAllow ? request.ToolName + " " + request.AlwaysAllowScope : "";
        // What an earlier run was told: about this very call, or "for this job" about calls like it.
        var earlier = store.Approvals(job.Id).Where(a => a.Run < job.Runs && a.Decision != Decisions.Pending).ToList();
        var decision = earlier.LastOrDefault(a => a.Hash == hash)?.Decision
            ?? earlier.LastOrDefault(a => a.Decision == Decisions.Job && covers.Length > 0 && a.Covers == covers)?.Decision;
        if (decision is null)
        {
            Count(+1);
            try
            {
                var arguments = JsonSerializer.Serialize(request.Arguments, new JsonSerializerOptions(AIJsonUtilities.DefaultOptions)
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                });
                decision = await broker.AskAsync(job.Id, job.Runs, request.ToolName, arguments, hash, covers, timeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Count(-1);
            }
        }

        if (decision == Decisions.Deny)
        {
            _denied[hash] = 0;
            lock (_lock)
                _refused.Add(request.ToolName);
        }
        return Decisions.ToTool(decision);
    }

    private void Count(int change)
    {
        lock (_lock)
        {
            var before = _waiting;
            _waiting += change;
            if (before == 0 || _waiting == 0)
                Waiting?.Invoke(_waiting > 0);
        }
    }
}

/// <summary>
/// Makes a change only once per job: when a job runs again (the host restarted, or it is retried), a call identical to one
/// already made returns what that one returned.
/// </summary>
internal sealed class JournaledFunction(AIFunction inner, JobStore store, Job job, PendingApprover approver) : DelegatingAIFunction(inner)
{
    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var hash = PendingApprover.Hash(Name, arguments);
        if (store.Recall(job.Id, job.Runs, hash) is { } done)
            return "Already done earlier in this job, so it wasn't done again. It returned: " + done;
        var result = await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
        if (!approver.WasDenied(hash))
            store.Remember(job.Id, job.Runs, hash, result?.ToString() ?? "");
        return result;
    }
}
