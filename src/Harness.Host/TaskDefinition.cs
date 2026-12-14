// Harness.WinUI — Licensed under the MIT License.

using System.Text.RegularExpressions;
using Cronos;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Harness.Host;

/// <summary>
/// One task file (YAML) in the tasks folder. The file name (without .yaml) is the task's id. A key that isn't known is an
/// error rather than ignored: a mistyped "tools" or "budget" must not silently run with the defaults.
/// </summary>
public sealed partial record TaskDefinition
{
    /// <summary>What a task with no tools list may use: reading only.</summary>
    public static readonly IReadOnlyList<string> DefaultTools = ["read_file", "list_directory", "find_files", "search_text", "fetch_url"];

    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Cron { get; init; }
    public string? Model { get; init; }
    public string? Skill { get; init; }
    public string? Instructions { get; init; }
    public IReadOnlyList<string> Tools { get; init; } = DefaultTools;
    public long MaxTokens { get; init; } = 200_000;
    public int TimeoutMinutes { get; init; } = 15;
    public bool Notify { get; init; } = true;
    /// <summary>Where the file tools work instead of a sandbox of the job's own (an absolute path).</summary>
    public string? Folder { get; init; }
    public int ApprovalTimeoutHours { get; init; } = 24;
    /// <summary>For a task that runs one time (local time); its file is turned off when it has been queued.</summary>
    public DateTime? At { get; init; }
    public const string AtFormat = "yyyy-MM-dd HH:mm";
    /// <summary>The cron line, "at yyyy-MM-dd HH:mm", or null for a task run by hand.</summary>
    public string? When => At is { } at ? "at " + at.ToString(AtFormat, System.Globalization.CultureInfo.InvariantCulture) : Cron;
    /// <summary>The user's saved memories are put in front of the model (when memory is on in the app).</summary>
    public bool ReadMemory { get; init; }
    /// <summary>The model is told what recent background jobs found and what was already suggested.</summary>
    public bool RecentJobs { get; init; }

    /// <summary>What a job handed in without a task file, or suggested by another job, may use. Tools of MCP servers can read things like mail, and run_command isn't confined to any folder; only a task file, written by the user, may name those.</summary>
    public static readonly IReadOnlyList<string> OneOffTools =
    [
        "read_file", "list_directory", "find_files", "search_text", "fetch_url", "web_search",
        "write_file", "edit_file", "create_word_document", "create_excel_workbook",
    ];

    /// <summary>Tools that change the app's own configuration: never offered to a background task.</summary>
    private static readonly string[] s_never = ["add_mcp_server", "remove_mcp_server", "change_appearance"];

    public CronExpression? Schedule => Cron is null ? null : CronExpression.Parse(Cron);

    /// <summary>Reads one task file. Throws <see cref="FormatException"/> with what is wrong.</summary>
    public static TaskDefinition Load(string path) => Parse(Path.GetFileNameWithoutExtension(path), File.ReadAllText(path));

    public static TaskDefinition Parse(string id, string yaml)
    {
        if (!ValidId().IsMatch(id))
            throw new FormatException($"The file name '{id}' may only hold letters, digits, '-' and '_'.");

        TaskFile file;
        try
        {
            file = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).Build()
                .Deserialize<TaskFile?>(yaml) ?? new TaskFile();
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new FormatException($"Line {ex.Start.Line}: {ex.InnerException?.Message ?? ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(file.Instructions) && string.IsNullOrWhiteSpace(file.Skill))
            throw new FormatException("Give the task 'instructions' or a 'skill'.");
        if (file.Permissions?.ReadPrivateData == true)
            throw new FormatException("'read_private_data' isn't supported yet: background tasks can't read past conversations; for memory use 'read_memory', and for mail name the MCP tools under 'tools'.");

        var cron = string.IsNullOrWhiteSpace(file.Trigger?.Cron) ? null : file.Trigger!.Cron!.Trim();
        if (cron is not null)
        {
            try
            {
                CronExpression.Parse(cron);
            }
            catch (CronFormatException ex)
            {
                throw new FormatException($"cron '{cron}': {ex.Message}");
            }
        }

        DateTime? at = null;
        if (!string.IsNullOrWhiteSpace(file.Trigger?.At))
        {
            if (cron is not null)
                throw new FormatException("Give the trigger 'cron' or 'at', not both.");
            if (!DateTime.TryParseExact(file.Trigger.At.Trim(), AtFormat, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var moment))
                throw new FormatException($"at '{file.Trigger.At}': write it as {AtFormat}.");
            at = moment;
        }

        if (file.Tools is { WriteNeedsApproval: false })
            throw new FormatException("'write_needs_approval: false' isn't supported: a background task always asks before it writes.");
        if (file.Tools?.Allow?.Intersect(s_never).FirstOrDefault() is { } never)
            throw new FormatException($"A background task can't use '{never}'.");
        if (file.Folder is { } folder && !Path.IsPathFullyQualified(folder))
            throw new FormatException("'folder' must be a full path.");
        if (file.ApprovalTimeoutHours is <= 0)
            throw new FormatException("'approval_timeout_hours' must be above zero.");

        var maxTokens = file.Budget?.MaxTokens ?? 200_000;
        var timeout = file.Budget?.TimeoutMinutes ?? 15;
        if (maxTokens <= 0 || timeout <= 0)
            throw new FormatException("'max_tokens' and 'timeout_minutes' must be above zero.");

        return new TaskDefinition
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(file.Name) ? id : file.Name.Trim(),
            Cron = cron,
            At = at,
            Model = string.IsNullOrWhiteSpace(file.Model) ? null : file.Model.Trim(),
            Skill = string.IsNullOrWhiteSpace(file.Skill) ? null : file.Skill.Trim(),
            Instructions = file.Instructions?.Trim(),
            Tools = file.Tools?.Allow ?? [.. DefaultTools],
            MaxTokens = maxTokens,
            TimeoutMinutes = timeout,
            Folder = file.Folder,
            ReadMemory = file.Permissions?.ReadMemory == true,
            RecentJobs = file.RecentJobs == true,
            ApprovalTimeoutHours = file.ApprovalTimeoutHours ?? 24,
            Notify = !string.Equals(file.Notify, "never", StringComparison.OrdinalIgnoreCase),
        };
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,60}$")]
    private static partial Regex ValidId();

    private sealed class TaskFile
    {
        public string? Name { get; set; }
        public TriggerSection? Trigger { get; set; }
        public string? Model { get; set; }
        public string? Skill { get; set; }
        public string? Instructions { get; set; }
        public ToolsSection? Tools { get; set; }
        public PermissionsSection? Permissions { get; set; }
        public BudgetSection? Budget { get; set; }
        public string? Notify { get; set; }
        public string? Folder { get; set; }
        public bool? RecentJobs { get; set; }
        public int? ApprovalTimeoutHours { get; set; }
    }

    private sealed class TriggerSection
    {
        public string? Cron { get; set; }
        public string? At { get; set; }
    }

    private sealed class ToolsSection
    {
        public List<string>? Allow { get; set; }
        // Accepted so the file can say so; only true is supported.
        public bool WriteNeedsApproval { get; set; } = true;
    }

    private sealed class PermissionsSection
    {
        public bool ReadPrivateData { get; set; }
        public bool ReadMemory { get; set; }
    }

    private sealed class BudgetSection
    {
        public long? MaxTokens { get; set; }
        public int? TimeoutMinutes { get; set; }
    }
}
