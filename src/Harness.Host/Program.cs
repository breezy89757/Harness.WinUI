// Harness.WinUI — Licensed under the MIT License.
//
// The background host: runs tasks with the app closed, and serves MCP so a client can hand in work and approve changes.
//
// Harness.Host                     run the schedule until stopped
// Harness.Host --once <task>       run one task now and exit
// Harness.Host --list              show the tasks and the latest jobs
// Harness.Host --token             show the MCP address and token (--port <n> changes the port, 47821 by default)
//   --data-root <folder>           the app's data folder (the Store version keeps it in its package's LocalState)
//   --state <folder>               where jobs.db, sandboxes, reports and logs go (default: <data root>\host)
//   --tasks <folder>               where the task files are (default: <state>\tasks)

using Harness.Core.Background;
using Harness.Core.Config;
using Harness.Core.Observability;
using Harness.Core.Providers;
using Harness.Core.Usage;
using Harness.Host;

var argList = args.ToList();
string? Option(string name)
{
    var i = argList.IndexOf(name);
    if (i < 0)
        return null;
    if (i + 1 >= argList.Count)
        throw new ArgumentException($"{name} needs a value.");
    var value = argList[i + 1];
    argList.RemoveRange(i, 2);
    return value;
}

var dataRoot = Option("--data-root");
var stateArg = Option("--state");
var tasksArg = Option("--tasks");
var once = Option("--once");
var list = argList.Remove("--list");
var showToken = argList.Remove("--token");
var port = int.Parse(Option("--port") ?? "47821", System.Globalization.CultureInfo.InvariantCulture);
if (argList.Count > 0)
{
    Console.Error.WriteLine($"Unknown argument: {argList[0]}");
    return 2;
}

if (dataRoot is not null)
    AppPaths.UseDataRoot(Path.GetFullPath(dataRoot));

var paths = HostPaths.Default(stateArg, tasksArg);
var log = new HostLog(paths.Log);
var store = new JobStore(paths.Database);

// For another MCP client (Claude Code, ...): the address and the header it needs.
if (showToken)
{
    var saved = HostEndpoint.Load(Path.Combine(paths.State, "endpoint.json"));
    Console.WriteLine(saved is null ? "The host hasn't run yet." : $"{saved.Url}\nAuthorization: Bearer {saved.Token}");
    return saved is null ? 1 : 0;
}

if (list)
{
    var listing = new Worker(paths, store, null!, log).LoadTasks();
    Console.WriteLine($"Tasks in {paths.Tasks}:");
    foreach (var t in listing.Values)
        Console.WriteLine($"  {t.Id}  {t.Cron ?? "(by hand)"}  {t.Name}");
    Console.WriteLine("Latest jobs:");
    foreach (var j in store.Recent(20))
        Console.WriteLine($"  {j.Id}  {j.Task}  {j.Status}  {j.ReportPath ?? j.Error}");
    return 0;
}

// One host per state folder: two would take each other's running jobs for abandoned ones.
using var single = new Mutex(false, @"Local\Harness.Host-" + Convert.ToHexString(
    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(paths.State.ToUpperInvariant())))[..16]);
try
{
    if (!single.WaitOne(0))
    {
        Console.Error.WriteLine("Harness.Host is already running.");
        return 1;
    }
}
catch (AbandonedMutexException)
{
}

// Settings are read for each model client, so a changed key or model applies to the next job.
ResolvedProvider Provider() => ProviderResolver.TryResolve(null)
    ?? throw new JobRefusedException("No model connection is saved. Set one in Harness.WinUI's Settings.");

using var traces = new TraceRecorder(new TraceStore(stateArg is null ? null : Path.Combine(paths.State, "trace.db")));
using var exporter = new TraceExporter();

// Read again before each job: the user turns recording and export on and off while the host keeps running.
var observing = new object();
string? exporting = null;
void Observe()
{
    lock (observing)
    {
        var now = AppPreferences.Load();
        traces.Configure(now.TraceEnabled, now.TraceContent, now.TraceRetentionDays);
        try
        {
            var settings = now.OtlpSettings();
            var wanted = System.Text.Json.JsonSerializer.Serialize(settings);
            if (wanted == exporting)
                return;
            exporting = wanted;
            exporter.Configure(settings);
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            log.Write($"OTLP export is off: {ex.Message}");
        }
    }
}
var reasoning = ProviderResolver.TryResolve(null) is { } current && ChatClientFactory.SupportsReasoningSummaries(current);
var runner = new JobRunner(
    paths,
    model =>
    {
        Observe();
        var provider = Provider();
        return ChatClientFactory.Create(model is null ? provider : provider with { Model = model });
    },
    reasoning,
    new UsageLedger(stateArg is null ? null : Path.Combine(paths.State, "usage.db")),
    store: store);

if (once is not null)
{
    var worker = new Worker(paths, store, runner, log);
    if (!worker.LoadTasks().TryGetValue(once, out var task))
    {
        Console.Error.WriteLine($"No task '{once}' in {paths.Tasks}.");
        return 2;
    }
    store.Recover(DateTimeOffset.UtcNow);
    var id = store.Enqueue(task.Id, DateTimeOffset.UtcNow);
    while (store.Claim(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(2), id) is { } job)
        await worker.RunAsync(job, task, CancellationToken.None);
    // Let the trace writer catch up before the process ends.
    if (traces.IsRecording)
        await Task.Delay(500);
    return store.Get(id)?.Status == JobStatus.Completed ? 0 : 1;
}

// The token stays the same across restarts, so what has been set up with it keeps working.
var endpointPath = Path.Combine(paths.State, "endpoint.json");
var endpoint = new HostEndpoint($"http://127.0.0.1:{port}/mcp", HostEndpoint.Load(endpointPath)?.Token ?? HostEndpoint.NewToken());
endpoint.Save(endpointPath);

Observe();

await using var app = HostServer.Build(paths, store, runner, log, endpoint.Token, port);
log.Write($"MCP: {endpoint.Url}");
await app.RunAsync();
return 0;
