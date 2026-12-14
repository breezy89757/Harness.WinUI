// Harness.WinUI — Licensed under the MIT License.

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Harness.Core.Background;
using Harness.Core.Config;
using Harness.Core.Tools;

namespace Harness.WinUI;

/// <summary>The background tasks button and window (one at a time).</summary>
public sealed partial class MainWindow
{
    private const string HostServerName = "harness-host";
    private BackgroundTasksWindow? _background;
    private bool _chatReady;

    /// <summary>Shows a job's result (or why it failed) as a conversation in this window.</summary>
    private async Task OpenJobAsync(HostJob job)
    {
        // Reports are the .md files the host writes; nothing else is read from here.
        var report = job.Report is { } path && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
            ? await File.ReadAllTextAsync(path)
            : job.Error;
        if (report is null)
            return;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        var key = job.Report is { } file ? Path.GetFileNameWithoutExtension(file) : $"failed-{job.Id}-{DateTime.Now:yyyyMMdd}";
        try
        {
            await ViewModel.OpenJobResultAsync(key, job.Name, report);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            ShowHint(Strings.SaveFileFailed(ex.Message), 3500);
        }
    }

    /// <summary>A notification was clicked: find the job at the host and show it.</summary>
    public async Task OpenJobAsync(long jobId)
    {
        if (HostEndpoint.Load() is not { } endpoint)
            return;
        try
        {
            await using var client = await HostClient.ConnectAsync(endpoint);
            if ((await client.ListAsync()).Jobs.FirstOrDefault(j => j.Id == jobId) is not { } job)
                return;
            if (job.IsOpen)
                OpenBackgroundTasks();
            else
                await OpenJobAsync(job);
        }
        catch (Exception ex)
        {
            Diagnostics.Log($"background job {jobId}: {ex.Message}");
            OpenBackgroundTasks();
        }
    }

    /// <summary>At startup the chat page has to be up before a conversation can be shown in it.</summary>
    public void OpenJobWhenReady(long jobId)
    {
        var tries = 0;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.Tick += async (_, _) =>
        {
            if ((!_chatReady || ViewModel.IsBusy) && ++tries < 60)
                return;
            timer.Stop();
            await OpenJobAsync(jobId);
        };
        timer.Start();
    }

    private void BackgroundButton_Click(object sender, RoutedEventArgs e) => OpenBackgroundTasks();

    private void OpenBackgroundTasks()
    {
        if (_background is null)
        {
            _background = new BackgroundTasksWindow(async endpoint =>
            {
                // The token goes into the encrypted secret store; mcp.json only refers to it.
                SecretStore.Set(HostServerName, endpoint.Token);
                var server = new McpServerConfig
                {
                    Type = "http",
                    Url = endpoint.Url,
                    Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + SecretStore.Reference(HostServerName) },
                };
                McpConfig.Upsert(HostServerName, server);
                var status = await _tools.Mcp.ConnectAsync(HostServerName, server);
                return status.Error;
            }, OpenJobAsync);
            _background.Closed += (_, _) => _background = null;
            Closed += (_, _) => _background?.Close();
        }
        if (_background.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        _background.Activate();
    }
}
