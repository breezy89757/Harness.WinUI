// Harness.WinUI — Licensed under the MIT License.

using System.Net;
using Harness.Core.Background;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

#pragma warning disable MCPEXP001, MCPEXP002

namespace Harness.Host.Tests;

/// <summary>The host as a client sees it: over HTTP, with a real MCP client and a scripted model.</summary>
public sealed partial class ServerTests : IDisposable
{
    private const string Token = "test-token";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-host-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly HostPaths _paths;
    private readonly string _folder;
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(20);

    public ServerTests()
    {
        _paths = new HostPaths(_root, Path.Combine(_root, "tasks"));
        _folder = Path.Combine(_root, "out");
        Directory.CreateDirectory(_paths.Tasks);
        File.WriteAllText(Path.Combine(_paths.Tasks, "weekly.yaml"),
            $"instructions: write the report\nfolder: '{_folder}'\ntools: {{ allow: [write_file] }}\nnotify: never\n");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Writes a file, then says so; the same every time the job is run.
    private static ScriptedClient WritingModel() => new(
        new FunctionCallContent("1", "write_file", new Dictionary<string, object?> { ["path"] = "weekly.txt", ["content"] = "週報" }),
        new TextContent("# 完成"));

    private async Task<(WebApplication App, Uri Url)> StartAsync(Func<ScriptedClient>? model = null)
    {
        var store = new JobStore(_paths.Database);
        var runner = new JobRunner(_paths, _ => (model ?? WritingModel)(), store: store);
        var app = HostServer.Build(_paths, store, runner, new HostLog(_paths.Log), Token, port: 0);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new Uri(address + "/mcp"));
    }

    private static Task<McpClient> ConnectAsync(Uri url) => McpClient.CreateAsync(
        new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = url,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Token },
        }),
        new McpClientOptions
        {
            Capabilities = new ClientCapabilities { Elicitation = new() },
            Handlers = new() { ElicitationHandler = (_, _) => throw new InvalidOperationException("Should arrive as task input.") },
        });

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        var text = result.Content.OfType<TextContentBlock>().First().Text;
        Assert.True(result.IsError != true, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<T> EventuallyAsync<T>(Func<Task<T?>> look) where T : class
    {
        var until = DateTime.UtcNow + s_patience;
        while (DateTime.UtcNow < until)
        {
            if (await look() is { } found)
                return found;
            await Task.Delay(100);
        }
        throw new TimeoutException();
    }

    private static Task<string> StatusAsync(McpClient client, long job, string wanted) => EventuallyAsync(async () =>
    {
        var status = (await CallAsync(client, "get_job_result", new() { ["job_id"] = job })).GetProperty("status").GetString()!;
        return status == wanted ? status : null;
    });

    private static async Task<(string TaskId, string Key, ElicitRequestParams Question)> WatchAsync(McpClient client, long job)
    {
        var call = await client.CallToolAsTaskAsync(new CallToolRequestParams
        {
            Name = "watch_job",
            Arguments = new Dictionary<string, JsonElement> { ["job_id"] = JsonSerializer.SerializeToElement(job) },
        });
        Assert.True(call.IsTask);
        var id = call.TaskCreated!.TaskId;
        var waiting = await EventuallyAsync(async () => await client.GetTaskAsync(id) as InputRequiredTaskResult);
        var (key, request) = waiting.InputRequests!.Single();
        return (id, key, request.ElicitationParams!);
    }

    private static async Task AnswerAsync(McpClient client, string taskId, string key, string decision)
    {
        await client.UpdateTaskAsync(new UpdateTaskRequestParams
        {
            TaskId = taskId,
            InputResponses = new Dictionary<string, InputResponse>
            {
                [key] = InputResponse.FromElicitResult(new ElicitResult
                {
                    Action = "accept",
                    Content = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement(decision) },
                }),
            },
        });
    }

    [Fact]
    public async Task WithoutTheToken_OrFromAWebPage_NothingIsServed()
    {
        var (app, url) = await StartAsync();
        await using var _ = app;
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync(url, new StringContent("{}"))).StatusCode);
        http.DefaultRequestHeaders.Add("Authorization", "Bearer " + Token);
        http.DefaultRequestHeaders.Add("Origin", "https://example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(url, new StringContent("{}"))).StatusCode);
    }

    [Fact]
    public async Task Job_StopsForApproval_SurvivesARestart_AndWritesOnceAllowed()
    {
        var file = Path.Combine(_folder, "weekly.txt");
        var (first, firstUrl) = await StartAsync();
        long job;
        await using (var client = await ConnectAsync(firstUrl))
        {
            job = (await CallAsync(client, "submit_task", new() { ["task"] = "weekly" })).GetProperty("job_id").GetInt64();
            await StatusAsync(client, job, JobStatus.AwaitingInput);
            Assert.False(File.Exists(file));
        }
        await first.StopAsync();
        await first.DisposeAsync();

        var (second, secondUrl) = await StartAsync();
        await using var app = second;
        await using var again = await ConnectAsync(secondUrl);
        await StatusAsync(again, job, JobStatus.AwaitingInput);

        var (taskId, key, question) = await WatchAsync(again, job);
        Assert.Contains("write_file", question.Message);
        await AnswerAsync(again, taskId, key, Decisions.Once);

        await StatusAsync(again, job, JobStatus.Completed);
        Assert.Equal("週報", File.ReadAllText(file));
        var done = await EventuallyAsync(async () => await again.GetTaskAsync(taskId) as CompletedTaskResult);
        Assert.Contains("completed", done.Result.ToString());
    }

    [Fact]
    public async Task Job_Denied_WritesNothing_AndCanBeCancelledWhileWaiting()
    {
        var (app, url) = await StartAsync();
        await using var _ = app;
        await using var client = await ConnectAsync(url);

        var denied = (await CallAsync(client, "submit_task", new() { ["task"] = "weekly" })).GetProperty("job_id").GetInt64();
        await StatusAsync(client, denied, JobStatus.AwaitingInput);
        var (taskId, key, _) = await WatchAsync(client, denied);
        await AnswerAsync(client, taskId, key, Decisions.Deny);
        await StatusAsync(client, denied, JobStatus.Completed);
        Assert.False(File.Exists(Path.Combine(_folder, "weekly.txt")));

        var cancelled = (await CallAsync(client, "submit_task",
            new() { ["instructions"] = "write", ["tools"] = new[] { "write_file" } })).GetProperty("job_id").GetInt64();
        await StatusAsync(client, cancelled, JobStatus.AwaitingInput);
        await client.CallToolAsync("cancel_job", new Dictionary<string, object?> { ["job_id"] = cancelled });
        await StatusAsync(client, cancelled, JobStatus.Cancelled);
    }
}

/// <summary>The same flow through <see cref="HostClient"/>, which is what the app's panel uses.</summary>
public sealed partial class ServerTests
{
    [Fact]
    public async Task HostClient_SeesTheQuestion_AndAnswersIt()
    {
        var (app, url) = await StartAsync();
        await using var _ = app;
        await using var client = await HostClient.ConnectAsync(new HostEndpoint(url.ToString(), Token));

        Assert.Equal("weekly", Assert.Single((await client.ListAsync()).Tasks).Id);
        var job = await client.SubmitAsync("weekly");
        var question = await EventuallyAsync(() => client.QuestionAsync(job));
        Assert.Equal("write_file", question.Tool);
        Assert.Contains("週報", question.Arguments);

        await client.AnswerAsync(question, HostClient.Once);
        var done = await EventuallyAsync(async () => (await client.ListAsync()).Jobs.FirstOrDefault(j => j.Id == job && !j.IsOpen));
        Assert.Equal("completed", done.Status);
        Assert.True(File.Exists(done.Report));
    }

    [Fact]
    public async Task OneOffJobs_DontShareAlwaysAllow_AndCantNameOtherTools()
    {
        var (app, url) = await StartAsync();
        await using var _ = app;
        await using var client = await HostClient.ConnectAsync(new HostEndpoint(url.ToString(), Token));
        await using var mcp = await ConnectAsync(url);
        var arguments = new Dictionary<string, object?> { ["instructions"] = "write", ["tools"] = new[] { "write_file" } };

        var first = (await CallAsync(mcp, "submit_task", arguments)).GetProperty("job_id").GetInt64();
        await client.AnswerAsync(await EventuallyAsync(() => client.QuestionAsync(first)), HostClient.Always);
        await StatusAsync(mcp, first, JobStatus.Completed);

        var second = (await CallAsync(mcp, "submit_task", arguments)).GetProperty("job_id").GetInt64();
        await StatusAsync(mcp, second, JobStatus.AwaitingInput);

        var refused = await mcp.CallToolAsync("submit_task", new Dictionary<string, object?> { ["instructions"] = "x", ["tools"] = new[] { "read_mail" } });
        Assert.True(refused.IsError);
    }

    [Fact]
    public async Task ASentenceBecomesADraft_AndOnlyTheAppCreatesTheTask()
    {
        var (app, url) = await StartAsync(() => new ScriptedClient(
            new FunctionCallContent("1", ProposalTools.SuggestSchedule, new Dictionary<string, object?>
            {
                ["name"] = "壞的", ["instructions"] = "x", ["reason"] = "x", ["cron"] = "每天",
            }),
            new FunctionCallContent("2", ProposalTools.SuggestSchedule, new Dictionary<string, object?>
            {
                ["name"] = "看新文章", ["instructions"] = "看看有沒有新文章", ["reason"] = "時間沒說，用 09:00",
                ["cron"] = "0 9 * * 1-5", ["tools"] = new[] { "fetch_url" },
            }),
            new TextContent("擬好了")));
        await using var _ = app;
        await using var client = await HostClient.ConnectAsync(new HostEndpoint(url.ToString(), Token));

        var job = await client.DescribeTaskAsync("每個平日幫我看新文章");
        await using var mcp = await ConnectAsync(url);
        await StatusAsync(mcp, job, JobStatus.Completed);
        var overview = await client.ListAsync();

        var draft = Assert.Single(overview.Proposals);
        Assert.Equal(("schedule", "看新文章"), (draft.Kind, draft.Title));
        Assert.DoesNotContain(overview.Tasks, t => t.Name == "看新文章");

        var yaml = System.Text.Json.JsonDocument.Parse(draft.Extra).RootElement.GetProperty("yaml").GetString()!;
        var id = TaskFiles.Add(_paths.Tasks, yaml);
        var created = Assert.Single((await client.ListAsync()).Tasks, t => t.Id == id);
        Assert.Equal("0 9 * * 1-5", created.Cron);

        // What a chat client calls: the same kind of draft, still nothing created.
        await mcp.CallToolAsync("propose_schedule", new Dictionary<string, object?> { ["name"] = "週報", ["instructions"] = "寫週報", ["cron"] = "0 17 * * 5" });
        Assert.Contains((await client.ListAsync()).Proposals, p => p is { Kind: "schedule", Title: "週報" });
        Assert.DoesNotContain((await client.ListAsync()).Tasks, t => t.Name == "週報");

        // Ticking "allow commands" takes the other file: the same task, with run_command added.
        var allowed = System.Text.Json.JsonDocument.Parse(draft.Extra).RootElement.GetProperty("yaml_commands").GetString()!;
        Assert.Equal(["fetch_url", "run_command"], TaskDefinition.Parse("x", allowed).Tools);
        Assert.DoesNotContain("run_command", TaskDefinition.Parse("x", yaml).Tools);

        TaskFiles.Disable(_paths.Tasks, id);
        Assert.DoesNotContain((await client.ListAsync()).Tasks, t => t.Id == id);
    }

    [Fact]
    public async Task ACommandThatChains_CannotBeRemembered()
    {
        var (app, url) = await StartAsync(() => new ScriptedClient(
            new FunctionCallContent("1", "run_command", new Dictionary<string, object?> { ["command"] = "echo a; echo b" }),
            new TextContent("ok")));
        await using var _ = app;
        await using var client = await HostClient.ConnectAsync(new HostEndpoint(url.ToString(), Token));
        await using var mcp = await ConnectAsync(url);
        var refused = await mcp.CallToolAsync("submit_task", new Dictionary<string, object?> { ["instructions"] = "x", ["tools"] = new[] { "run_command" } });
        Assert.True(refused.IsError);
        File.WriteAllText(Path.Combine(_paths.Tasks, "script.yaml"), "instructions: x\ntools: { allow: [run_command] }\nnotify: never\n");
        var job = (await CallAsync(mcp, "submit_task", new() { ["task"] = "script" })).GetProperty("job_id").GetInt64();

        var question = await EventuallyAsync(() => client.QuestionAsync(job));

        Assert.False(question.CanRemember);
        await client.AnswerAsync(question, HostClient.Deny);
        await StatusAsync(mcp, job, JobStatus.Completed);
    }
}
