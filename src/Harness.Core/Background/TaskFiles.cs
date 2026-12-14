// Harness.WinUI — Licensed under the MIT License.

namespace Harness.Core.Background;

/// <summary>
/// The host's task files, as the app changes them. Only the app writes here, and only on the user's click: the host and the
/// models can draft a task, not create one.
/// </summary>
public static class TaskFiles
{
    public static string DefaultFolder => Path.Combine(Config.AppPaths.Combine("host"), "tasks");

    /// <summary>Writes a new task file and returns its task id. The host picks it up by itself.</summary>
    public static string Add(string folder, string yaml)
    {
        Directory.CreateDirectory(folder);
        var stamp = "task-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var id = stamp;
        for (var n = 2; File.Exists(Path.Combine(folder, id + ".yaml")); n++)
            id = $"{stamp}-{n}";
        File.WriteAllText(Path.Combine(folder, id + ".yaml"), yaml);
        return id;
    }

    /// <summary>Stops a task by renaming its file to .yaml.off, so it can be brought back by hand.</summary>
    public static void Disable(string folder, string id)
    {
        var file = Path.Combine(folder, Path.GetFileName(id) + ".yaml");
        if (File.Exists(file))
            File.Move(file, file + ".off", overwrite: true);
    }
}
