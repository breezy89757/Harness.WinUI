// Harness.WinUI — Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

#pragma warning disable MCPEXP001, MCPEXP002

namespace Harness.Host;

/// <summary>
/// MCP tasks in jobs.db, so a client that asks about one after the host restarted gets an answer. What a task stands for here is
/// one watch_job call, and that call ends with the host: an unfinished one is marked failed at startup, and the client watches
/// the job (which did survive) again.
/// </summary>
public sealed class SqliteTaskStore : IMcpTaskStore
{
    private static readonly TimeSpan s_timeToLive = TimeSpan.FromDays(7);
    private readonly string _connectionString;
    private readonly Lock _lock = new();

    public event Action<InputResponseReceivedEventArgs>? InputResponseReceived;

    public SqliteTaskStore(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        Execute("CREATE TABLE IF NOT EXISTS mcp_tasks (id TEXT PRIMARY KEY, created_at TEXT NOT NULL, data TEXT NOT NULL)");
        Execute("DELETE FROM mcp_tasks WHERE created_at < $before", ("$before", Time(DateTimeOffset.UtcNow - s_timeToLive)));

        var error = JsonSerializer.SerializeToElement(new { code = -32603, message = "The host restarted. Call watch_job again." });
        foreach (var id in Ids())
        {
            Change(id, s => Final(s.Status) ? null : s with { Status = McpTaskStatus.Failed, Error = error, InputRequests = [] });
        }
    }

    public Task<McpTaskInfo> CreateTaskAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var state = new State(McpTaskStatus.Working, now, now, null, null, []);
        var id = Guid.NewGuid().ToString("N");
        Execute("INSERT INTO mcp_tasks (id, created_at, data) VALUES ($id, $created, $data)", ("$id", id), ("$created", Time(now)), ("$data", Write(state)));
        return Task.FromResult(Info(id, state));
    }

    public Task<McpTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Read(taskId) is { } state ? Info(taskId, state) : null);

    public Task SetCompletedAsync(string taskId, JsonElement result, CancellationToken cancellationToken = default)
    {
        Change(taskId, s => Final(s.Status) ? null : s with { Status = McpTaskStatus.Completed, Result = result.Clone(), InputRequests = [] });
        return Task.CompletedTask;
    }

    public Task SetFailedAsync(string taskId, JsonElement error, CancellationToken cancellationToken = default)
    {
        Change(taskId, s => Final(s.Status) ? null : s with { Status = McpTaskStatus.Failed, Error = error.Clone(), InputRequests = [] });
        return Task.CompletedTask;
    }

    public Task<bool> SetCancelledAsync(string taskId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Change(taskId, s => Final(s.Status) ? null : s with { Status = McpTaskStatus.Cancelled, InputRequests = [] }));

    public Task SetInputRequestsAsync(string taskId, IDictionary<string, InputRequest> inputRequests, CancellationToken cancellationToken = default)
    {
        Change(taskId, s =>
        {
            if (Final(s.Status))
                return null;
            var pending = new Dictionary<string, InputRequest>(s.InputRequests);
            foreach (var (key, request) in inputRequests)
                pending[key] = request;
            return s with { Status = McpTaskStatus.InputRequired, InputRequests = pending };
        });
        return Task.CompletedTask;
    }

    public Task ResolveInputRequestsAsync(string taskId, IDictionary<string, InputResponse> inputResponses, CancellationToken cancellationToken = default)
    {
        var resolved = new List<(string Key, InputResponse Response)>();
        Change(taskId, s =>
        {
            var pending = new Dictionary<string, InputRequest>(s.InputRequests);
            foreach (var (key, response) in inputResponses)
            {
                if (pending.Remove(key))
                    resolved.Add((key, response));
            }
            if (resolved.Count == 0)
                return null;
            return s with { Status = pending.Count == 0 ? McpTaskStatus.Working : McpTaskStatus.InputRequired, InputRequests = pending };
        });
        foreach (var (key, response) in resolved)
            InputResponseReceived?.Invoke(new InputResponseReceivedEventArgs { TaskId = taskId, RequestId = key, Response = response });
        return Task.CompletedTask;
    }

    private static bool Final(McpTaskStatus status) => status is McpTaskStatus.Completed or McpTaskStatus.Failed or McpTaskStatus.Cancelled;

    private static McpTaskInfo Info(string id, State s) =>
        new(id, s.Status, s.CreatedAt, s.UpdatedAt, s_timeToLive, 1000, null, s.Result, s.Error, s.InputRequests);

    private bool Change(string id, Func<State, State?> change)
    {
        lock (_lock)
        {
            if (Read(id) is not { } state || change(state) is not { } next)
                return false;
            Execute("UPDATE mcp_tasks SET data = $data WHERE id = $id", ("$data", Write(next with { UpdatedAt = DateTimeOffset.UtcNow })), ("$id", id));
            return true;
        }
    }

    private static string Write(State state) => JsonSerializer.Serialize(state, McpJsonUtilities.DefaultOptions);

    private State? Read(string id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT data FROM mcp_tasks WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is string data ? JsonSerializer.Deserialize<State>(data, McpJsonUtilities.DefaultOptions) : null;
    }

    private List<string> Ids()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM mcp_tasks";
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    private static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private void Execute(string sql, params (string Name, string Value)[] parameters)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private sealed record State(
        McpTaskStatus Status, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, JsonElement? Result, JsonElement? Error,
        Dictionary<string, InputRequest> InputRequests);
}
