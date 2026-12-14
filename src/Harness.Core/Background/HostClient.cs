// Harness.WinUI — Licensed under the MIT License.

using System.Runtime.Versioning;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

#pragma warning disable MCPEXP001, MCPEXP002

namespace Harness.Core.Background;

public sealed record HostTask(string Id, string Name, string? Cron);

public sealed record HostJob(long Id, string Task, string Name, string Status, string? Error, string? Report)
{
    public bool IsOpen => Status is "queued" or "running" or "awaiting_input";
}

/// <param name="Kind">"task" (Body is its instructions, Extra its tools), "memory" (Body is the note, Extra its type) or "schedule"
/// (a task to create: Body its instructions, Extra JSON with the file's yaml, cron, tools and folder).</param>
public sealed record HostProposal(long Id, string Kind, string Title, string Body, string Reason, string Extra);

public sealed record HostOverview(IReadOnlyList<HostTask> Tasks, IReadOnlyList<HostJob> Jobs, IReadOnlyList<HostProposal> Proposals);

/// <summary>A question a background job is waiting on, and how to answer it.</summary>
/// <param name="Arguments">What the tool would be called with, as JSON.</param>
/// <param name="CanRemember">False for a call that is asked every time: only once or deny can be answered.</param>
public sealed record HostQuestion(long JobId, string Name, string Tool, string Arguments, string WatchId, string Key, bool CanRemember);

/// <summary>
/// The app's side of the background host, for a person at the screen: hand in work, see how it goes, answer what it asks. A
/// question arrives as input on an MCP task (watch_job) and the answer goes back the same way; no model is involved.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HostClient : IAsyncDisposable
{
    public const string Once = "once";
    public const string ForJob = "job";
    public const string Always = "always";
    public const string Deny = "deny";

    private static readonly JsonSerializerOptions s_json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private readonly McpClient _client;
    private readonly Dictionary<long, string> _watches = [];

    private HostClient(McpClient client) => _client = client;

    public static async Task<HostClient> ConnectAsync(HostEndpoint endpoint, CancellationToken cancellationToken = default) =>
        new(await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(endpoint.Url),
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + endpoint.Token },
            }),
            new McpClientOptions
            {
                Capabilities = new ClientCapabilities { Elicitation = new() },
                // Questions come as task input; one sent any other way isn't answered.
                Handlers = new() { ElicitationHandler = (_, _) => ValueTask.FromResult(new ElicitResult { Action = "cancel" }) },
            },
            cancellationToken: cancellationToken).ConfigureAwait(false));

    public async Task<HostOverview> ListAsync(CancellationToken cancellationToken = default)
    {
        var root = await CallAsync("list_jobs", [], cancellationToken).ConfigureAwait(false);
        return new HostOverview(
            root.GetProperty("tasks").Deserialize<List<HostTask>>(s_json)!,
            [.. root.GetProperty("jobs").EnumerateArray().Select(j => new HostJob(
                j.GetProperty("job_id").GetInt64(), j.GetProperty("task").GetString()!, j.GetProperty("name").GetString()!,
                j.GetProperty("status").GetString()!, j.GetProperty("error").GetString(), j.GetProperty("report").GetString()))],
            root.GetProperty("proposals").Deserialize<List<HostProposal>>(s_json)!);
    }

    /// <summary>Hands in a suggested task as a one-off job.</summary>
    public async Task<long> SubmitAsync(HostProposal task, CancellationToken cancellationToken = default)
    {
        var arguments = new Dictionary<string, object?> { ["instructions"] = task.Body, ["name"] = task.Title };
        if (task.Extra.Length > 0)
            arguments["tools"] = task.Extra.Split(',');
        return (await CallAsync("submit_task", arguments, cancellationToken).ConfigureAwait(false)).GetProperty("job_id").GetInt64();
    }

    /// <summary>Has the host draft a task from one sentence; the draft arrives among the suggestions.</summary>
    public async Task<long> DescribeTaskAsync(string request, CancellationToken cancellationToken = default) =>
        (await CallAsync("describe_task", new Dictionary<string, object?> { ["request"] = request }, cancellationToken).ConfigureAwait(false))
            .GetProperty("job_id").GetInt64();

    public async Task CloseProposalAsync(long id, bool accepted, CancellationToken cancellationToken = default) =>
        await _client.CallToolAsync("close_proposal", new Dictionary<string, object?> { ["id"] = id, ["accepted"] = accepted },
            cancellationToken: cancellationToken).ConfigureAwait(false);

    public async Task<long> SubmitAsync(string task, CancellationToken cancellationToken = default) =>
        (await CallAsync("submit_task", new() { ["task"] = task }, cancellationToken).ConfigureAwait(false)).GetProperty("job_id").GetInt64();

    public async Task CancelAsync(long jobId, CancellationToken cancellationToken = default) =>
        await _client.CallToolAsync("cancel_job", new Dictionary<string, object?> { ["job_id"] = jobId }, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

    /// <summary>What a waiting job is asking, or null when it asks nothing (or the question isn't here yet: look again shortly).</summary>
    public async Task<HostQuestion?> QuestionAsync(long jobId, CancellationToken cancellationToken = default)
    {
        if (!_watches.TryGetValue(jobId, out var watch))
        {
            var call = await _client.CallToolAsTaskAsync(new CallToolRequestParams
            {
                Name = "watch_job",
                Arguments = new Dictionary<string, JsonElement> { ["job_id"] = JsonSerializer.SerializeToElement(jobId) },
            }, cancellationToken).ConfigureAwait(false);
            if (!call.IsTask)
                return null;
            _watches[jobId] = watch = call.TaskCreated!.TaskId;
        }

        var state = await _client.GetTaskAsync(watch, cancellationToken).ConfigureAwait(false);
        if (state is CompletedTaskResult or FailedTaskResult or CancelledTaskResult)
        {
            _watches.Remove(jobId);
            return null;
        }
        if (state is not InputRequiredTaskResult waiting)
            return null;

        foreach (var (key, request) in waiting.InputRequests ?? new Dictionary<string, InputRequest>())
        {
            if (request.ElicitationParams?.Meta?["harness/approval"] is { } about)
                return new HostQuestion(jobId, (string)about["name"]!, (string)about["tool"]!, (string)about["arguments"]!, watch, key, (bool?)about["can_remember"] ?? false);
        }
        return null;
    }

    /// <param name="decision"><see cref="Once"/>, <see cref="ForJob"/>, <see cref="Always"/> or <see cref="Deny"/>.</param>
    public async Task AnswerAsync(HostQuestion question, string decision, CancellationToken cancellationToken = default) =>
        await _client.UpdateTaskAsync(new UpdateTaskRequestParams
        {
            TaskId = question.WatchId,
            InputResponses = new Dictionary<string, InputResponse>
            {
                [question.Key] = InputResponse.FromElicitResult(new ElicitResult
                {
                    Action = "accept",
                    Content = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement(decision) },
                }),
            },
        }, cancellationToken).ConfigureAwait(false);

    private async Task<JsonElement> CallAsync(string tool, Dictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        var result = await _client.CallToolAsync(tool, arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "";
        if (result.IsError == true)
            throw new InvalidOperationException(text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
