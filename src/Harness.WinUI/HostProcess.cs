// Harness.WinUI — Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using Harness.Core.Config;

namespace Harness.WinUI;

/// <summary>
/// The background host that ships in the app's "host" folder: the app starts it by itself, so there is nothing to install. It
/// keeps running after the app closes; whether it also starts at sign-in is the user's switch (the usual Run key, no admin).
/// </summary>
internal static class HostProcess
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Harness.Host";

    private static string Exe => Path.Combine(AppContext.BaseDirectory, "host", "Harness.Host.exe");

    public static bool IsIncluded => File.Exists(Exe);

    /// <summary>Starts the host. One that is already running makes the new one end at once.</summary>
    public static void Start()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Exe, ["--data-root", AppPaths.DataRoot]) { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            Diagnostics.Log($"background host: {ex.Message}");
        }
    }

    public static bool StartsAtSignIn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is not null;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value)
                key.SetValue(RunValue, $"\"{Exe}\" --data-root \"{AppPaths.DataRoot}\"");
            else
                key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
    }
}
