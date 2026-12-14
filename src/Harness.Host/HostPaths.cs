// Harness.WinUI — Licensed under the MIT License.

using Harness.Core.Config;

namespace Harness.Host;

/// <summary>
/// Where the background host keeps its own files. The provider settings, mcp.json and skills are the app's (<see cref="AppPaths"/>);
/// task files, the job queue, per-job sandboxes and reports are here, so they can be moved aside for a trial run.
/// </summary>
public sealed record HostPaths(string State, string Tasks)
{
    public static HostPaths Default(string? state = null, string? tasks = null)
    {
        state = Path.GetFullPath(state ?? AppPaths.Combine("host"));
        return new HostPaths(state, Path.GetFullPath(tasks ?? Path.Combine(state, "tasks")));
    }

    public string Database => Path.Combine(State, "jobs.db");
    public string Log => Path.Combine(State, "host.log");
    public string Permissions => Path.Combine(State, "permissions.json");
    public string Sandbox(long jobId) => Path.Combine(State, "sandbox", jobId.ToString());
    public string Reports => Path.Combine(State, "reports");
}
