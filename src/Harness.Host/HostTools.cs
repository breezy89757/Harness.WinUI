// Harness.WinUI — Licensed under the MIT License.

using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using YamlDotNet.Serialization;

namespace Harness.Host;

/// <summary>
/// The host's MCP tools. There is deliberately no tool that answers an approval: an answer only travels as the reply to an
/// elicitation on watch_job, which the client program shows to a person, so a model can't approve what it asked for.
/// </summary>
[McpServerToolType]
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class HostTools(JobStore store, Worker worker, ApprovalBroker broker)
{
    [McpServerTool(Name = "submit_task"), Description(
        "Queue a background job: either an existing task by its id, or one-off instructions. Returns the job id at once. "
        + "A job that wants to change a file or run a command waits until the user approves it in the app.")]
    public string Submit(
        [Description("Id of a task file (see list_jobs). Leave out when giving instructions.")] string? task = null,
        [Description("What a one-off job should do, complete in itself: it sees none of this conversation.")] string? instructions = null,
        [Description("Short title of a one-off job.")] string? name = null,
        [Description("Tools a one-off job may use, e.g. fetch_url, read_file, write_file, create_word_document. Default: reading only.")] string[]? tools = null)
    {
        long id;
        if (!string.IsNullOrWhiteSpace(task) && string.IsNullOrWhiteSpace(instructions))
        {
            if (!worker.LoadTasks().ContainsKey(task))
                throw new McpException($"There is no task '{task}'.");
            id = store.Enqueue(task, DateTimeOffset.UtcNow);
        }
        else if (string.IsNullOrWhiteSpace(task) && !string.IsNullOrWhiteSpace(instructions))
        {
            if (tools?.Except(TaskDefinition.OneOffTools).FirstOrDefault() is { } other)
                throw new McpException($"A one-off job can't use '{other}'. It can use: {string.Join(", ", TaskDefinition.OneOffTools)}. Other tools need a task file.");
            var file = new Dictionary<string, object> { ["instructions"] = instructions };
            if (!string.IsNullOrWhiteSpace(name))
                file["name"] = name;
            if (tools is { Length: > 0 })
                file["tools"] = new Dictionary<string, object> { ["allow"] = tools };
            var definition = new SerializerBuilder().Build().Serialize(file);
            try
            {
                TaskDefinition.Parse("adhoc", definition);
            }
            catch (FormatException ex)
            {
                throw new McpException(ex.Message);
            }
            id = store.Enqueue("adhoc", DateTimeOffset.UtcNow, definition);
        }
        else
        {
            throw new McpException("Give either 'task' or 'instructions'.");
        }
        broker.Changed();
        return JsonSerializer.Serialize(new { job_id = id, status = JobStatus.Queued });
    }

    [McpServerTool(Name = "propose_schedule"), Description(
        "Draft a task that runs in the background, on a schedule or by hand, when the user asks for something recurring or later. "
        + "To run a script, put the exact command in the instructions and have the user tick 'allow commands' on the draft. "
        + "Nothing is created until the user accepts the draft in the app's Background tasks window: tell them to look there.")]
    public string Propose(
        [Description("Short name of the task.")] string name,
        [Description("What every run should do, complete in itself: it sees none of this conversation.")] string instructions,
        [Description("When to run, five-field cron in the computer's local time, e.g. '0 9 * * 1-5'. Leave out for a task run by hand.")] string? cron = null,
        [Description("Tools it needs, e.g. fetch_url, list_directory, read_file, write_file, create_word_document. Default: reading only.")] string[]? tools = null,
        [Description("Full path of the folder the file tools work in, if it uses files.")] string? folder = null,
        [Description("What you assumed, for the user to check.")] string? reason = null,
        [Description("For something to do one time only: local 'yyyy-MM-dd HH:mm'. Never cron for that.")] string? at = null)
    {
        var answer = ProposalTools.Schedule(store, 0, name, instructions, reason, cron, tools, folder, at);
        broker.Changed();
        return answer;
    }

    [McpServerTool(Name = "describe_task"), Description(
        "Turn one sentence from the user into a drafted background task. Returns the id of the job doing the drafting; "
        + "the draft then waits in the app's Background tasks window for the user to accept it.")]
    public string Draft([Description("What the user wants done, in their words.")] string request)
    {
        if (string.IsNullOrWhiteSpace(request) || request.Length > 2000)
            throw new McpException("Say what to do, in at most 2000 characters.");
        var instructions = $"""
            The user wants a background task set up. Don't do the task now: draft it with suggest_schedule, once.
            - instructions: what each run does, complete in itself, in the user's language. Keep their web addresses and file names as given.
            - Something repeating: cron, from what they said; a time of day they left out is 09:00.
            - Something to do one time ("in 3 minutes", "tonight", "next Friday"): at, as yyyy-MM-dd HH:mm worked out from the
              time now; never cron. No time wanted at all: leave both out.
            - tools: the fewest that do the job. To look something up when they gave no address, web_search; to read pages they named, fetch_url; to read files list_directory and read_file; to write a
              file create_word_document, create_excel_workbook or write_file.
            - Running a script or program: you can't give the task run_command. Draft it anyway, with the exact command in
              instructions, and say in reason that the user has to tick "allow commands" on the draft.
            - folder: only for tasks using files. The user's home folder is {Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)};
              their documents are in {Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)}.
            - reason: say what you assumed. If something needed is missing (which pages, which folder), don't invent it: draft
              nothing and say what to add to the sentence.
            Then answer in one or two sentences.

            The user's sentence:
            {request.Trim()}
            """;
        var definition = new SerializerBuilder().Build().Serialize(new Dictionary<string, object>
        {
            ["name"] = "建立任務：" + (request.Trim().Length > 30 ? request.Trim()[..30] + "…" : request.Trim()).ReplaceLineEndings(" "),
            ["instructions"] = instructions,
            ["tools"] = new Dictionary<string, object> { ["allow"] = new[] { ProposalTools.SuggestSchedule } },
            ["budget"] = new Dictionary<string, object> { ["max_tokens"] = 40000, ["timeout_minutes"] = 3 },
            ["notify"] = "never",
        });
        var id = store.Enqueue("adhoc", DateTimeOffset.UtcNow, definition);
        broker.Changed();
        return JsonSerializer.Serialize(new { job_id = id, status = JobStatus.Queued });
    }

    [McpServerTool(Name = "list_jobs", ReadOnly = true), Description("The task files, the latest background jobs with their status, and suggestions waiting for the user.")]
    public string List([Description("How many jobs, newest first.")] int count = 20)
    {
        var tasks = worker.LoadTasks();
        var jobs = store.Recent(Math.Clamp(count, 1, 100)).Select(j => new
        {
            job_id = j.Id,
            task = j.Task,
            name = worker.Definition(j, tasks)?.Name ?? j.Task,
            status = j.Status,
            error = j.Error,
            report = j.ReportPath,
        });
        return JsonSerializer.Serialize(new
        {
            tasks = tasks.Values.OrderBy(t => t.Id, StringComparer.Ordinal).Select(t => new { id = t.Id, name = t.Name, cron = t.When }),
            jobs,
            proposals = store.Proposals(DateTimeOffset.UtcNow.AddDays(-14), pendingOnly: true)
                .Select(p => new { id = p.Id, kind = p.Kind, title = p.Title, body = p.Body, reason = p.Reason, extra = p.Extra }),
        });
    }

    [McpServerTool(Name = "get_job_result", ReadOnly = true), Description("A job's status and, once it has completed, its report.")]
    public string Result([Description("The job id.")] long job_id) =>
        Describe(store.Get(job_id) ?? throw new McpException($"There is no job {job_id}."));

    [McpServerTool(Name = "cancel_job"), Description("Stop a job that is queued, running or waiting for approval.")]
    public string Cancel([Description("The job id.")] long job_id) =>
        worker.Cancel(job_id) ? $"Job {job_id} is cancelled." : $"Job {job_id} doesn't exist or has ended already.";

    [McpServerTool(Name = "close_proposal"), Description(
        "Take a suggestion off the list once the user has dealt with it. This only marks it; it runs and saves nothing.")]
    public string Close([Description("The suggestion's id.")] long id, [Description("True if the user took it up.")] bool accepted) =>
        store.CloseProposal(id, accepted) ? "Closed." : "There is no such suggestion waiting.";

    [McpServerTool(Name = "watch_job", ReadOnly = true), Description(
        "For client programs, as an MCP task: waits for a job to end, and asks (elicitation) whenever the job needs an approval.")]
    public async Task<string> Watch(McpServer server, long job_id, CancellationToken cancellationToken)
    {
        while (true)
        {
            // Taken before looking, so a change right after the look isn't missed.
            var changed = broker.NextChange;
            var job = store.Get(job_id) ?? throw new McpException($"There is no job {job_id}.");
            if (JobStatus.IsFinal(job.Status))
                return Describe(job);

            var question = store.Approvals(job_id).FirstOrDefault(a => a.Decision == Decisions.Pending && broker.IsWaiting(a.Id));
            if (question is null)
            {
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            // Withdrawn when the question is answered somewhere else or the job ends.
            using var withdraw = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var asking = server.ElicitAsync(Question(job, question), withdraw.Token).AsTask();
            while (!asking.IsCompleted)
            {
                var next = broker.NextChange;
                if (!broker.IsWaiting(question.Id))
                    break;
                await Task.WhenAny(asking, next).ConfigureAwait(false);
            }
            if (!asking.IsCompleted)
            {
                await withdraw.CancelAsync().ConfigureAwait(false);
                await asking.ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
                continue;
            }

            var reply = await asking.ConfigureAwait(false);
            if (reply.IsAccepted && reply.Content?.TryGetValue("decision", out var decision) == true && decision.ValueKind == JsonValueKind.String
                && Decisions.Answers.Contains(decision.GetString()!))
            {
                broker.Answer(question.Id, decision.GetString()!);
            }
            else if (reply.Action == "decline")
            {
                broker.Answer(question.Id, Decisions.Deny);
            }
            else
            {
                // Dismissed without an answer: the question stays, and this watch ends rather than asking over and over.
                return Describe(store.Get(job_id)!);
            }
        }
    }

    private ElicitRequestParams Question(Job job, Approval approval)
    {
        var name = worker.Definition(job, worker.LoadTasks())?.Name ?? job.Task;
        return new ElicitRequestParams
        {
            Message = $"背景任務「{name}」(job {job.Id}) 要執行 {approval.Tool}：\n{approval.Arguments}",
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                {
                    ["decision"] = new ElicitRequestParams.UntitledSingleSelectEnumSchema
                    {
                        Description = "once: allow this call; job: for the rest of this job; always: for this task from now on; deny.",
                        Enum = [.. Decisions.Answers],
                    },
                },
                Required = ["decision"],
            },
            Meta = new JsonObject
            {
                ["harness/approval"] = new JsonObject
                {
                    ["job_id"] = job.Id, ["name"] = name, ["tool"] = approval.Tool, ["arguments"] = approval.Arguments,
                    ["can_remember"] = approval.Covers.Length > 0,
                },
            },
        };
    }

    private static string Describe(Job job)
    {
        string? report = null;
        if (job.ReportPath is { } path && File.Exists(path))
            report = File.ReadAllText(path);
        return JsonSerializer.Serialize(new { job_id = job.Id, status = job.Status, error = job.Error, report_path = job.ReportPath, report });
    }
}
