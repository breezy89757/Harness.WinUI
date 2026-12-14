// Harness.WinUI — Licensed under the MIT License.

using System.IO.Pipes;
using Harness.Core.Config;

namespace Harness.Core.Background;

/// <summary>
/// How a click on the host's notification reaches the app: the host starts the app with "--job n"; an app that is already
/// open takes the number over a pipe (this user only) and the second one ends.
/// </summary>
public static class AppLink
{
    public const string JobArgument = "--job";
    private static string Pipe => "Harness.WinUI.job." + Environment.UserName;

    /// <summary>Where the app last ran from, written by the app for the host.</summary>
    public static string AppPathFile => Path.Combine(AppPaths.Combine("host-app.txt"));

    public static long? JobFrom(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i + 1 < arguments.Count; i++)
        {
            if (arguments[i] == JobArgument && long.TryParse(arguments[i + 1], out var id))
                return id;
        }
        return null;
    }

    /// <summary>Hands the job to an app that is already open; false when there is none.</summary>
    public static bool TrySend(long jobId)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", Pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(1000);
            using var writer = new StreamWriter(pipe);
            writer.WriteLine(jobId);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static async Task ListenAsync(Action<long> open, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    Pipe, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(pipe);
                if (long.TryParse(await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false), out var id))
                    open(id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
