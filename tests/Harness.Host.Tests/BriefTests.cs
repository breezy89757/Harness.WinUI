// Harness.WinUI — Licensed under the MIT License.

using Harness.Core.Memory;
using Microsoft.Extensions.AI;

namespace Harness.Host.Tests;

public sealed class BriefTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-brief-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Brief_ReadsMemoryOnlyWhenItIsOn_AndSuggestsWithoutRunningAnything(bool memoryOn)
    {
        var paths = new HostPaths(_root, Path.Combine(_root, "tasks"));
        Directory.CreateDirectory(_root);
        var store = new JobStore(paths.Database);
        var notes = new MemoryStore(Path.Combine(_root, "memory"));
        notes.Add("週報固定寄給阿哲", MemoryType.Preference, MemoryItem.GlobalScope, "user");

        var suggestion = new Dictionary<string, object?> { ["title"] = "寫週報", ["instructions"] = "整理本週筆記", ["reason"] = "今天是週五" };
        var model = new ScriptedClient(
            new FunctionCallContent("1", ProposalTools.SuggestTask, suggestion),
            new FunctionCallContent("2", ProposalTools.SuggestTask, suggestion),
            new FunctionCallContent("3", ProposalTools.SuggestTask, new Dictionary<string, object?>
            {
                ["title"] = "讀信", ["instructions"] = "讀信", ["reason"] = "x", ["tools"] = new[] { "read_mail" },
            }),
            new TextContent("# 簡報"));
        var runner = new JobRunner(paths, _ => model, store: store, memory: () => (memoryOn, notes));
        var task = new TaskDefinition
        {
            Id = "brief", Name = "每日簡報", Instructions = "簡報", Tools = [ProposalTools.SuggestTask], ReadMemory = true, RecentJobs = true,
        };

        // Unattended and read-only: suggesting still works, since nothing is changed by it.
        await runner.RunAsync(task, 1, CancellationToken.None);

        var proposal = Assert.Single(store.Proposals(DateTimeOffset.MinValue, pendingOnly: true));
        Assert.Equal("寫週報", proposal.Title);
        Assert.Empty(store.Since(DateTimeOffset.MinValue));
        Assert.Equal(memoryOn, model.Instructions.Contains("阿哲"));
        Assert.True(store.CloseProposal(proposal.Id, accepted: false));
        Assert.False(store.CloseProposal(proposal.Id, accepted: true));
    }

    [Fact]
    public async Task ATask_IsToldWhatItReportedLastTime()
    {
        var paths = new HostPaths(_root, Path.Combine(_root, "tasks"));
        Directory.CreateDirectory(_root);
        var store = new JobStore(paths.Database);
        var task = new TaskDefinition { Id = "watch", Name = "看版本", Instructions = "看版本", Tools = [] };

        var first = store.Enqueue(task.Id, DateTimeOffset.UtcNow);
        var report = await new JobRunner(paths, _ => new ScriptedClient(new TextContent("最新版本 v1.2.3")), store: store)
            .RunAsync(task, first, CancellationToken.None);
        store.Complete(first, report.ReportPath, 1, 1, DateTimeOffset.UtcNow);

        var model = new ScriptedClient(new TextContent("沒有新版本"));
        await new JobRunner(paths, _ => model, store: store).RunAsync(task, store.Enqueue(task.Id, DateTimeOffset.UtcNow), CancellationToken.None);

        Assert.Contains("v1.2.3", model.Instructions);
    }

    [Fact]
    public void AOneTimeTask_IsQueuedOnce_AndTurnedOff()
    {
        var paths = new HostPaths(_root, Path.Combine(_root, "tasks"));
        Directory.CreateDirectory(paths.Tasks);
        var file = Path.Combine(paths.Tasks, "soon.yaml");
        File.WriteAllText(file, "instructions: x\ntrigger:\n  at: 2026-12-14 09:00\n");
        var store = new JobStore(paths.Database);
        var worker = new Worker(paths, store, null!, new HostLog(paths.Log));

        worker.QueueOneTime(new DateTime(2026, 12, 14, 8, 59, 0));
        Assert.Empty(store.Since(DateTimeOffset.MinValue));

        // The moment passed (the host was off): still once, and never again.
        worker.QueueOneTime(new DateTime(2027, 1, 1));
        worker.QueueOneTime(new DateTime(2027, 12, 14, 9, 0, 0));

        var job = Assert.Single(store.Since(DateTimeOffset.MinValue));
        Assert.NotNull(worker.Definition(job, worker.LoadTasks()));
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(file + ".off"));
    }
}
