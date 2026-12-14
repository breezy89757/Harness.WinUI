// Harness.WinUI — Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Harness.Core.Background;
using Microsoft.Win32;
using Windows.UI.Notifications;

namespace Harness.Host;

/// <summary>Windows toasts from a program with no window, under an AppUserModelID registered for the current user (as the portable app does).</summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public static class Notifier
{
    private const string AppId = "Harness.Host";

    /// <summary>Set by the tests: nothing is shown.</summary>
    public static bool Muted { get; set; }
    private static readonly List<ToastNotification> s_shown = [];

    private static void OpenApp(long jobId)
    {
        try
        {
            var exe = File.Exists(AppLink.AppPathFile) ? File.ReadAllText(AppLink.AppPathFile).Trim() : "";
            // Only the app itself is ever started from here.
            if (Path.GetFileName(exe).Equals("Harness.WinUI.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe))
                Process.Start(exe, [AppLink.JobArgument, jobId.ToString(CultureInfo.InvariantCulture)]);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <param name="jobId">Clicking the notification opens this job in the app (while the host is running).</param>
    public static void Show(string title, string body, long? jobId = null)
    {
        if (Muted)
            return;

        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}"))
                key.SetValue("DisplayName", "Harness 背景任務");

            var content = ToastNotificationManager.GetTemplateContent(ToastTemplateType.ToastText02);
            var texts = content.GetElementsByTagName("text");
            texts[0].InnerText = title;
            texts[1].InnerText = body.Length > 200 ? body[..200] + "…" : body;
            var toast = new ToastNotification(content);
            if (jobId is { } id)
            {
                toast.Activated += (_, _) => OpenApp(id);
                // Kept, so the click still has someone to call after this method returns.
                lock (s_shown)
                {
                    s_shown.Add(toast);
                    if (s_shown.Count > 50)
                        s_shown.RemoveAt(0);
                }
            }
            ToastNotificationManager.CreateToastNotifier(AppId).Show(toast);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException)
        {
            // Notifications unavailable (e.g. policy): the log and the report are still there.
        }
    }
}
