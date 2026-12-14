// Harness.WinUI — Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Harness.Host.Tests;

public sealed class HostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-host-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly HostPaths _paths;
    private static readonly DateTimeOffset s_day = new(2026, 1, 5, 7, 0, 0, TimeSpan.Zero);

    public HostTests()
    {
        _paths = new HostPaths(_root, Path.Combine(_root, "tasks"));
        Directory.CreateDirectory(_paths.Tasks);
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

    private static TaskDefinition Task_(string extra = "") => TaskDefinition.Parse("digest", "instructions: read\n" + extra);

    [Fact]
    public void TaskFile_Defaults_AreReadOnly()
    {
        var task = Task_();
        Assert.Equal(TaskDefinition.DefaultTools, task.Tools);
        Assert.Equal("digest", task.Name);
        Assert.Null(task.Schedule);
    }

    [Theory]
    [InlineData("tool: { allow: [] }")]
    [InlineData("trigger: { cron: 'every day' }")]
    [InlineData("permissions: { read_private_data: true }")]
    [InlineData("budget: { max_tokens: 0 }")]
    public void TaskFile_WhatItCannotDo_IsAnError(string line) => Assert.Throws<FormatException>(() => Task_(line));

    [Fact]
    public void Sample_TaskFile_Loads()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Harness.WinUI.sln")))
            folder = folder.Parent!;
        var task = TaskDefinition.Load(Path.Combine(folder.FullName, "samples", "tasks", "daily-digest.yaml"));
        Assert.Equal(["fetch_url"], task.Tools);
        Assert.Equal("0 8 * * *", task.Cron);
        Assert.Equal(1, TaskDefinition.Load(Path.Combine(folder.FullName, "samples", "tasks", "weekly-report.yaml")).Tools.Count(t => t == "create_word_document"));
        var brief = TaskDefinition.Load(Path.Combine(folder.FullName, "samples", "tasks", "daily-brief.yaml"));
        Assert.True(brief is { ReadMemory: true, RecentJobs: true });
    }

    [Fact]
    public void Schedule_QueuesOnce_HoweverManyTimesWereMissed()
    {
        var store = new JobStore(_paths.Database);
        var task = Task_("trigger: { cron: '0 8 * * *' }");

        Assert.False(store.EnqueueDue(task, s_day, TimeZoneInfo.Utc)); // new: waits for 08:00
        Assert.False(store.EnqueueDue(task, s_day.AddMinutes(30), TimeZoneInfo.Utc));
        Assert.True(store.EnqueueDue(task, s_day.AddDays(3).AddHours(5), TimeZoneInfo.Utc));
        Assert.False(store.EnqueueDue(task, s_day.AddDays(3).AddHours(6), TimeZoneInfo.Utc));
        Assert.Single(store.Recent(10));
    }

    [Fact]
    public void Queue_SurvivesReopening_AndRetriesOnce()
    {
        var id = new JobStore(_paths.Database).Enqueue("digest", s_day);
        var store = new JobStore(_paths.Database);
        var lease = TimeSpan.FromMinutes(2);

        Assert.Equal(id, store.Claim(s_day, lease)!.Id);
        Assert.Null(store.Claim(s_day, lease));
        Assert.Equal(0, store.Recover(s_day.AddMinutes(1)));
        Assert.Equal(1, store.Recover(s_day.AddMinutes(3))); // the host died: back in the queue
        Assert.Equal(2, store.Claim(s_day, lease)!.Attempts);
        Assert.False(store.Fail(id, "boom", retry: true, s_day));
        Assert.Equal(JobStatus.Failed, store.Get(id)!.Status);
    }

    [Fact]
    public async Task Run_WritesTheReport_AndRefusesToWriteFiles()
    {
        // The model asks to write a file (which the task even lists), then answers.
        var model = new ScriptedClient(
            new FunctionCallContent("1", "write_file", new Dictionary<string, object?> { ["path"] = "a.txt", ["content"] = "x" }),
            new TextContent("# 摘要"));
        var runner = new JobRunner(_paths, _ => model);
        var task = Task_("tools: { allow: [write_file] }\nnotify: never");

        var result = await runner.RunAsync(task, 1, CancellationToken.None);

        Assert.StartsWith("# 摘要", File.ReadAllText(result.ReportPath));
        Assert.False(File.Exists(Path.Combine(_paths.Sandbox(1), "a.txt")));
        Assert.Contains("Read-only mode is on", model.LastToolResult);
        Assert.Equal(["write_file"], model.Offered);
    }

    [Fact]
    public async Task Run_OverBudget_IsNotRetried()
    {
        var model = new ScriptedClient(new TextContent("long")) { TokensPerCall = 500 };
        var runner = new JobRunner(_paths, _ => model);
        await Assert.ThrowsAsync<JobRefusedException>(() => runner.RunAsync(Task_("budget: { max_tokens: 100 }"), 1, CancellationToken.None));
    }

    [Fact]
    public async Task Run_UnknownTool_IsRefused()
    {
        var runner = new JobRunner(_paths, _ => new ScriptedClient(), mcpConfigPath: () => Path.Combine(_root, "none.json"));
        await Assert.ThrowsAsync<JobRefusedException>(() => runner.RunAsync(Task_("tools: { allow: [send_mail] }"), 1, CancellationToken.None));
    }

}

/// <summary>Answers each model call with the next piece of content.</summary>
internal sealed class ScriptedClient(params AIContent[] replies) : IChatClient
{
    private int _next;

    public int TokensPerCall { get; init; } = 10;
    public string LastToolResult { get; private set; } = "";
    /// <summary>The system messages and instructions of the last call.</summary>
    public string Instructions { get; private set; } = "";
    public IReadOnlyList<string> Offered { get; private set; } = [];

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        Offered = options?.Tools?.Select(t => t.Name).ToList() ?? [];
        Instructions = options?.Instructions + string.Join('\n', messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text));
        if (messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault() is { } result)
            LastToolResult = result.Result?.ToString() ?? "";
        yield return new ChatResponseUpdate(ChatRole.Assistant,
            [replies[_next++], new UsageContent(new UsageDetails { InputTokenCount = TokensPerCall, OutputTokenCount = 1 })]);
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
