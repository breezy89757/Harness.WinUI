// Harness.WinUI — Licensed under the MIT License.

using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Harness.Host;

public static class JobStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string AwaitingInput = "awaiting_input";
    public const string Cancelled = "cancelled";

    public static bool IsFinal(string status) => status is Completed or Failed or Cancelled;
}

/// <param name="Definition">The task file's text for a job handed in without one (submit_task), else null.</param>
/// <param name="Runs">How many times the job has been started, retries and restarts included.</param>
public sealed record Job(long Id, string Task, string Status, int Attempts, string? Error, string? ReportPath, string? Definition, int Runs);

/// <param name="Covers">What "allow for this job" would allow: the tool, or a narrower part of it (commands that start the same way).</param>
public sealed record Approval(long Id, long JobId, string Tool, string Arguments, string Hash, string Decision, int Run, string Covers);

/// <summary>
/// The job queue and each task's next run time, in jobs.db (WAL). A worker takes a job with a lease it keeps renewing; a job
/// whose lease ran out (the host was closed or died) goes back to the queue, and fails after <see cref="MaxAttempts"/> tries.
/// </summary>
public sealed partial class JobStore
{
    /// <summary>The first try and one retry.</summary>
    public const int MaxAttempts = 2;

    private readonly string _connectionString;

    public JobStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        Execute("""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS jobs (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                task          TEXT    NOT NULL,
                status        TEXT    NOT NULL,
                created_at    TEXT    NOT NULL,
                finished_at   TEXT,
                lease_until   TEXT,
                attempts      INTEGER NOT NULL DEFAULT 0,
                error         TEXT,
                report_path   TEXT,
                input_tokens  INTEGER NOT NULL DEFAULT 0,
                output_tokens INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS schedule (
                task    TEXT PRIMARY KEY,
                cron    TEXT NOT NULL,
                next_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS approvals (
                id       INTEGER PRIMARY KEY AUTOINCREMENT,
                job_id   INTEGER NOT NULL,
                run      INTEGER NOT NULL,
                tool     TEXT    NOT NULL,
                arguments TEXT   NOT NULL,
                hash     TEXT    NOT NULL,
                covers   TEXT    NOT NULL,
                decision TEXT    NOT NULL,
                created_at TEXT  NOT NULL,
                resolved_at TEXT
            );
            CREATE TABLE IF NOT EXISTS proposals (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                job_id     INTEGER NOT NULL,
                kind       TEXT    NOT NULL,
                title      TEXT    NOT NULL,
                body       TEXT    NOT NULL,
                reason     TEXT    NOT NULL,
                extra      TEXT    NOT NULL,
                status     TEXT    NOT NULL,
                created_at TEXT    NOT NULL
            );
            CREATE TABLE IF NOT EXISTS journal (
                job_id INTEGER NOT NULL,
                run    INTEGER NOT NULL,
                hash   TEXT    NOT NULL,
                result TEXT    NOT NULL
            );
            """);
        AddColumn("definition", "TEXT");
        AddColumn("runs", "INTEGER NOT NULL DEFAULT 0");
    }

    // jobs.db from the first version has neither column.
    private void AddColumn(string name, string type)
    {
        using var connection = Open();
        if (Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('jobs') WHERE name = $name", ("$name", name)) == 0)
            Execute($"ALTER TABLE jobs ADD COLUMN {name} {type}");
    }

    /// <summary>
    /// Queues the task when its time has come and works out the next one. Times missed while the host wasn't running make one
    /// job, not one each. A new task, or one whose cron line changed, waits for its next time.
    /// </summary>
    public bool EnqueueDue(TaskDefinition task, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (task.Schedule is not { } schedule)
        {
            Execute("DELETE FROM schedule WHERE task = $task", ("$task", task.Id));
            return false;
        }

        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);

        string? cron = null, nextAt = null;
        using (var read = Command(connection, "SELECT cron, next_at FROM schedule WHERE task = $task", ("$task", task.Id)))
        using (var reader = read.ExecuteReader())
        {
            if (reader.Read())
                (cron, nextAt) = (reader.GetString(0), reader.GetString(1));
        }

        var due = cron == task.Cron && nextAt is not null && ParseTime(nextAt) <= now;
        if (cron == task.Cron && !due)
            return false;

        var queued = false;
        // One waiting job per task is enough: a second report on the same news helps nobody.
        if (due && Scalar(connection, "SELECT COUNT(*) FROM jobs WHERE task = $task AND status IN ('queued', 'running', 'awaiting_input')", ("$task", task.Id)) == 0)
        {
            Insert(connection, task.Id, now);
            queued = true;
        }

        var next = schedule.GetNextOccurrence(now, zone);
        using (var write = next is null
            ? Command(connection, "DELETE FROM schedule WHERE task = $task", ("$task", task.Id))
            : Command(connection, "INSERT OR REPLACE INTO schedule (task, cron, next_at) VALUES ($task, $cron, $next)",
                ("$task", task.Id), ("$cron", task.Cron!), ("$next", Time(next.Value))))
        {
            write.ExecuteNonQuery();
        }

        transaction.Commit();
        return queued;
    }

    public long Enqueue(string task, DateTimeOffset now, string? definition = null)
    {
        using var connection = Open();
        return Insert(connection, task, now, definition);
    }

    /// <summary>Takes the oldest queued job (or the one asked for), or null when there is none.</summary>
    public Job? Claim(DateTimeOffset now, TimeSpan lease, long? id = null)
    {
        using var connection = Open();
        using var command = Command(connection, """
            UPDATE jobs SET status = 'running', attempts = attempts + 1, runs = runs + 1, lease_until = $lease
            WHERE id = (SELECT id FROM jobs WHERE status = 'queued' AND ($id IS NULL OR id = $id) ORDER BY id LIMIT 1)
            RETURNING id, task, status, attempts, error, report_path, definition, runs
            """, ("$lease", Time(now + lease)), ("$id", (object?)id ?? DBNull.Value));
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    public void Renew(long id, DateTimeOffset now, TimeSpan lease) =>
        Execute("UPDATE jobs SET lease_until = $lease WHERE id = $id AND status IN ('running', 'awaiting_input')", ("$lease", Time(now + lease)), ("$id", id));

    public void Complete(long id, string reportPath, long inputTokens, long outputTokens, DateTimeOffset now) =>
        Execute("""
            UPDATE jobs SET status = 'completed', finished_at = $now, lease_until = NULL, error = NULL, report_path = $report,
                input_tokens = $input, output_tokens = $output
            WHERE id = $id
            """, ("$now", Time(now)), ("$report", reportPath), ("$input", inputTokens), ("$output", outputTokens), ("$id", id));

    /// <summary>Records a failed try: back to the queue if it may be tried again, otherwise failed. True when it was queued again.</summary>
    public bool Fail(long id, string error, bool retry, DateTimeOffset now)
    {
        Execute("""
            UPDATE jobs SET lease_until = NULL, error = $error,
                status = CASE WHEN $retry AND attempts < $max THEN 'queued' ELSE 'failed' END,
                finished_at = CASE WHEN $retry AND attempts < $max THEN NULL ELSE $now END
            WHERE id = $id
            """, ("$error", error), ("$retry", retry), ("$max", MaxAttempts), ("$now", Time(now)), ("$id", id));
        return Get(id)?.Status == JobStatus.Queued;
    }

    /// <summary>Puts a job that was stopped by the host closing back, without using up a try.</summary>
    public void Release(long id) =>
        Execute("UPDATE jobs SET status = 'queued', lease_until = NULL, attempts = attempts - 1 WHERE id = $id AND status IN ('running', 'awaiting_input')", ("$id", id));

    /// <summary>
    /// Jobs whose worker is gone: queued again, or failed once out of tries. A job that was only waiting to be approved goes back
    /// without using a try. <paramref name="all"/>: whatever its lease says (the host has just started, so nobody is running it).
    /// </summary>
    public int Recover(DateTimeOffset now, bool all = false)
    {
        var waiting = Execute("""
            UPDATE jobs SET status = 'queued', lease_until = NULL, attempts = attempts - 1
            WHERE status = 'awaiting_input' AND ($all OR lease_until < $now)
            """, ("$all", all), ("$now", Time(now)));
        return waiting + Execute("""
            UPDATE jobs SET lease_until = NULL, error = 'The host stopped while this job was running.',
                status = CASE WHEN attempts < $max THEN 'queued' ELSE 'failed' END,
                finished_at = CASE WHEN attempts < $max THEN NULL ELSE $now END
            WHERE status = 'running' AND ($all OR lease_until < $now)
            """, ("$max", MaxAttempts), ("$all", all), ("$now", Time(now)));
    }

    public void SetStatus(long id, string status) =>
        Execute("UPDATE jobs SET status = $status WHERE id = $id AND status IN ('running', 'awaiting_input')", ("$status", status), ("$id", id));

    public void Cancel(long id, DateTimeOffset now) =>
        Execute("""
            UPDATE jobs SET status = 'cancelled', lease_until = NULL, finished_at = $now
            WHERE id = $id AND status IN ('queued', 'running', 'awaiting_input')
            """, ("$now", Time(now)), ("$id", id));

    public long AddApproval(long jobId, int run, string tool, string arguments, string hash, string covers, string decision, DateTimeOffset now)
    {
        using var connection = Open();
        return Scalar(connection, """
            INSERT INTO approvals (job_id, run, tool, arguments, hash, covers, decision, created_at)
            VALUES ($job, $run, $tool, $arguments, $hash, $covers, $decision, $now) RETURNING id
            """, ("$job", jobId), ("$run", run), ("$tool", tool), ("$arguments", arguments), ("$hash", hash), ("$covers", covers), ("$decision", decision), ("$now", Time(now)));
    }

    /// <summary>Records the answer to a question still waiting; false when it was already answered.</summary>
    public bool Decide(long approvalId, string decision, DateTimeOffset now) =>
        Execute("UPDATE approvals SET decision = $decision, resolved_at = $now WHERE id = $id AND decision = 'pending'",
            ("$decision", decision), ("$now", Time(now)), ("$id", approvalId)) > 0;

    public IReadOnlyList<Approval> Approvals(long jobId)
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT id, job_id, tool, arguments, hash, decision, run, covers FROM approvals WHERE job_id = $job ORDER BY id", ("$job", jobId));
        using var reader = command.ExecuteReader();
        var list = new List<Approval>();
        while (reader.Read())
            list.Add(new Approval(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetString(7)));
        return list;
    }

    /// <summary>Questions of an earlier run that were never answered: the job asks again if it still wants to.</summary>
    public void DropPending(long jobId) =>
        Execute("DELETE FROM approvals WHERE job_id = $job AND decision = 'pending'", ("$job", jobId));

    public void Remember(long jobId, int run, string hash, string result) =>
        Execute("INSERT INTO journal (job_id, run, hash, result) VALUES ($job, $run, $hash, $result)",
            ("$job", jobId), ("$run", run), ("$hash", hash), ("$result", result));

    /// <summary>What a change made by an earlier run of this job returned, or null when it wasn't made.</summary>
    public string? Recall(long jobId, int run, string hash)
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT result FROM journal WHERE job_id = $job AND run < $run AND hash = $hash LIMIT 1",
            ("$job", jobId), ("$run", run), ("$hash", hash));
        return command.ExecuteScalar() as string;
    }

    /// <summary>Puts a suggestion on the list; false when the same one was made in the last two weeks, whatever became of it.</summary>
    public bool AddProposal(long jobId, string kind, string title, string body, string reason, string extra, DateTimeOffset now) =>
        Execute("""
            INSERT INTO proposals (job_id, kind, title, body, reason, extra, status, created_at)
            SELECT $job, $kind, $title, $body, $reason, $extra, 'pending', $now
            WHERE NOT EXISTS (SELECT 1 FROM proposals WHERE kind = $kind AND (title = $title OR body = $body) AND created_at > $recent
                AND (status = 'pending' OR $kind <> 'schedule'))
            """, ("$job", jobId), ("$kind", kind), ("$title", title), ("$body", body), ("$reason", reason), ("$extra", extra),
            ("$now", Time(now)), ("$recent", Time(now.AddDays(-14)))) > 0;

    /// <summary>Suggestions made since a time, newest first.</summary>
    public IReadOnlyList<Proposal> Proposals(DateTimeOffset since, bool pendingOnly = false)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT id, job_id, kind, title, body, reason, extra, status FROM proposals
            WHERE created_at >= $since AND ($all OR status = 'pending') ORDER BY id DESC
            """, ("$since", Time(since)), ("$all", !pendingOnly));
        using var reader = command.ExecuteReader();
        var list = new List<Proposal>();
        while (reader.Read())
            list.Add(new Proposal(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)));
        return list;
    }

    /// <summary>Takes a suggestion off the list; false when it wasn't waiting.</summary>
    public bool CloseProposal(long id, bool accepted) =>
        Execute("UPDATE proposals SET status = $status WHERE id = $id AND status = 'pending'",
            ("$status", accepted ? "accepted" : "dismissed"), ("$id", id)) > 0;

    public Job? LastCompleted(string task, long except) =>
        Query("WHERE task = $task AND status = 'completed' AND id <> $except ORDER BY id DESC LIMIT 1", ("$task", task), ("$except", except))
            .FirstOrDefault();

    public IReadOnlyList<Job> Since(DateTimeOffset since) => Query("WHERE created_at >= $since ORDER BY id DESC", ("$since", Time(since)));

    public Job? Get(long id) => Query("WHERE id = $id", ("$id", id)).FirstOrDefault();

    public IReadOnlyList<Job> Recent(int count) => Query("ORDER BY id DESC LIMIT $count", ("$count", count));

    private List<Job> Query(string tail, params (string, object)[] parameters)
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT id, task, status, attempts, error, report_path, definition, runs FROM jobs " + tail, parameters);
        using var reader = command.ExecuteReader();
        var jobs = new List<Job>();
        while (reader.Read())
            jobs.Add(Read(reader));
        return jobs;
    }

    private static Job Read(SqliteDataReader r) =>
        new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
            r.IsDBNull(6) ? null : r.GetString(6), r.GetInt32(7));

    private static long Insert(SqliteConnection connection, string task, DateTimeOffset now, string? definition = null) =>
        Scalar(connection, "INSERT INTO jobs (task, status, created_at, definition) VALUES ($task, 'queued', $now, $definition) RETURNING id",
            ("$task", task), ("$now", Time(now)), ("$definition", (object?)definition ?? DBNull.Value));

    // UTC round-trip text: compares correctly as text too.
    private static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static long Scalar(SqliteConnection connection, string sql, params (string, object)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private int Execute(string sql, params (string, object)[] parameters)
    {
        using var connection = Open();
        using var command = Command(connection, sql, parameters);
        return command.ExecuteNonQuery();
    }
}
