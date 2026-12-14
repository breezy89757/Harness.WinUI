// Harness.WinUI — Licensed under the MIT License.

namespace Harness.Host;

/// <summary>One line per event in host.log (and on the console when there is one).</summary>
public sealed class HostLog(string path)
{
    private readonly Lock _lock = new();

    public void Write(string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message.ReplaceLineEndings(" ")}";
        Console.WriteLine(line);
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 2_000_000)
                    File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must not take the host down.
            }
        }
    }
}
