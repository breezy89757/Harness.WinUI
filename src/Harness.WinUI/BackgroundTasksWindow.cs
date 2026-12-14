// Harness.WinUI — Licensed under the MIT License.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Harness.Core.Background;
using Harness.Core.Memory;

namespace Harness.WinUI;

/// <summary>
/// What the background host is doing: what waits for an approval (with the same four answers as the chat's approval card),
/// the task files, and the latest jobs. It asks the host every couple of seconds; a part is only rebuilt when it changed, so
/// buttons and scroll positions stay put.
/// </summary>
public sealed class BackgroundTasksWindow : Window
{
    private readonly Func<HostEndpoint, Task<string?>> _useInChat;
    private readonly Func<HostJob, Task> _openJob;
    private readonly TextBlock _status = Text("", secondary: true);
    private readonly Button _chat = new() { Content = Strings.BackgroundUseInChat, IsEnabled = false };
    private readonly TextBox _sentence = new() { PlaceholderText = Strings.BackgroundDescribePlaceholder, MaxLength = 2000, TextWrapping = TextWrapping.Wrap };
    private readonly Button _draft = new() { Content = Strings.BackgroundDescribe, IsEnabled = false };
    private readonly TextBlock _drafting = Text("", secondary: true);
    private long? _draftJob;
    private DateTime? _started;
    private HashSet<long> _beforeDraft = [];
    private readonly StackPanel _questions = new() { Spacing = 8 };
    private readonly StackPanel _suggestions = new() { Spacing = 8 };
    private readonly StackPanel _tasks = new() { Spacing = 4 };
    private readonly StackPanel _jobs = new() { Spacing = 4 };
    private readonly Dictionary<StackPanel, string> _shown = [];
    private readonly CancellationTokenSource _closed = new();
    private HostClient? _client;
    private HostEndpoint? _endpoint;

    /// <param name="useInChat">Adds the host as an MCP server of the chat; returns what went wrong, or null.</param>
    public BackgroundTasksWindow(Func<HostEndpoint, Task<string?>> useInChat, Func<HostJob, Task> openJob)
    {
        _openJob = openJob;
        _useInChat = useInChat;
        Title = $"{Strings.BackgroundTitle} — Harness.WinUI";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Harness.ico"));
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        AppWindow.Resize(new SizeInt32((int)(820 * scale), (int)(760 * scale)));

        _chat.Click += async (_, _) => await ActAsync(async () =>
        {
            _chat.IsEnabled = false;
            var error = await _useInChat(_endpoint!);
            _status.Text = error ?? Strings.BackgroundUseInChatDone;
        });

        var page = new StackPanel { Spacing = 8, Padding = new Thickness(24), MaxWidth = 900 };
        AutomationProperties.SetAutomationId(page, "BackgroundPage");
        page.Children.Add(_status);
        if (HostProcess.IsIncluded)
        {
            var atSignIn = new ToggleSwitch
            {
                Header = Strings.BackgroundAtSignIn,
                IsOn = HostProcess.StartsAtSignIn,
                OffContent = Strings.BackgroundAtSignInHint,
                OnContent = "",
            };
            AutomationProperties.SetAutomationId(atSignIn, "BackgroundAtSignIn");
            atSignIn.Toggled += (_, _) => HostProcess.StartsAtSignIn = atSignIn.IsOn;
            page.Children.Add(atSignIn);
        }
        page.Children.Add(_chat);
        AutomationProperties.SetAutomationId(_sentence, "BackgroundSentence");
        page.Children.Add(_sentence);
        page.Children.Add(_draft);
        page.Children.Add(_drafting);
        _draft.Click += async (_, _) => await ActAsync(async () =>
        {
            if (_sentence.Text.Trim().Length == 0)
                return;
            _draft.IsEnabled = false;
            var waiting = (await _client!.ListAsync()).Proposals.Select(p => p.Id).ToHashSet();
            _draftJob = await _client.DescribeTaskAsync(_sentence.Text);
            _beforeDraft = waiting;
            _drafting.Text = Strings.BackgroundDrafting;
        });
        foreach (var (title, part) in new[] { (Strings.BackgroundWaiting, _questions), (Strings.BackgroundSuggestions, _suggestions), (Strings.BackgroundTasks, _tasks), (Strings.BackgroundJobs, _jobs) })
        {
            page.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], Margin = new Thickness(0, 16, 0, 0) });
            page.Children.Add(part);
        }
        Content = new ScrollViewer { Content = page };
        Closed += (_, _) => _closed.Cancel();
        _ = PollAsync();
    }

    private async Task PollAsync()
    {
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                await RefreshAsync();
                await Task.Delay(TimeSpan.FromSeconds(2), _closed.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        if (_client is not null)
            await _client.DisposeAsync();
    }

    private async Task RefreshAsync()
    {
        try
        {
            if (_client is null)
            {
                _endpoint = HostEndpoint.Load() ?? throw new InvalidOperationException("No host yet.");
                _client = await HostClient.ConnectAsync(_endpoint, _closed.Token);
                _chat.IsEnabled = true;
                _started = null;
                _draft.IsEnabled = _draftJob is null;
                _status.Text = Strings.BackgroundConnected(_endpoint.Url);
            }
            var overview = await _client.ListAsync(_closed.Token);
            var questions = new List<HostQuestion>();
            foreach (var job in overview.Jobs.Where(j => j.Status == "awaiting_input"))
            {
                if (await _client.QuestionAsync(job.Id, _closed.Token) is { } question)
                    questions.Add(question);
            }
            ShowQuestions(questions);
            ShowSuggestions(overview.Proposals);
            ShowTasks(overview.Tasks);
            ShowJobs(overview.Jobs);
            ShowDraft(overview);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_closed.IsCancellationRequested)
        {
            // The host isn't there (not started, or restarting): say so and connect again on the next round.
            Debug.WriteLine($"Background host: {ex.Message}");
            _status.Text = StartHost();
            _chat.IsEnabled = false;
            _draft.IsEnabled = false;
            foreach (var part in new[] { _questions, _suggestions, _tasks, _jobs })
                part.Children.Clear();
            _shown.Clear();
            if (_client is { } old)
            {
                _client = null;
                await old.DisposeAsync();
            }
        }
    }

    // No host answering: start the one that ships with the app, at most every half minute, and say how that is going.
    private string StartHost()
    {
        if (!HostProcess.IsIncluded)
            return Strings.BackgroundNotIncluded;
        if (_started is null || DateTime.UtcNow - _started > TimeSpan.FromSeconds(30))
        {
            var again = _started is not null;
            _started = DateTime.UtcNow;
            HostProcess.Start();
            return again ? Strings.BackgroundNoHost : Strings.BackgroundStarting;
        }
        return DateTime.UtcNow - _started > TimeSpan.FromSeconds(10) ? Strings.BackgroundNoHost : Strings.BackgroundStarting;
    }

    private void ShowDraft(HostOverview overview)
    {
        if (_draftJob is not { } id || overview.Jobs.FirstOrDefault(j => j.Id == id) is { IsOpen: true })
            return;
        _draftJob = null;
        _draft.IsEnabled = true;
        var drafted = overview.Proposals.Any(p => p.Kind == "schedule" && !_beforeDraft.Contains(p.Id));
        var report = overview.Jobs.FirstOrDefault(j => j.Id == id)?.Report;
        var why = report is not null && File.Exists(report) ? File.ReadAllText(report).Split("\n---")[0].Trim() : "";
        _drafting.Text = drafted ? "" : why.Length > 0 ? why : Strings.BackgroundDraftNone;
        if (drafted)
            _sentence.Text = "";
    }

    private bool Changed(StackPanel part, string state)
    {
        if (_shown.GetValueOrDefault(part) == state)
            return false;
        _shown[part] = state;
        part.Children.Clear();
        return true;
    }

    private void ShowQuestions(IReadOnlyList<HostQuestion> questions)
    {
        if (!Changed(_questions, "q:" + string.Join('|', questions.Select(q => q.WatchId + q.Key))))
            return;
        if (questions.Count == 0)
            _questions.Children.Add(Text(Strings.BackgroundNothingWaiting, secondary: true));
        foreach (var question in questions)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var (label, decision) in new[]
                     {
                         (Strings.BackgroundAllowOnce, HostClient.Once), (Strings.BackgroundAllowJob, HostClient.ForJob),
                         (Strings.BackgroundAllowAlways, HostClient.Always), (Strings.BackgroundDeny, HostClient.Deny),
                     })
            {
                // As in the chat: a call that is asked every time offers no "don't ask again".
                if (!question.CanRemember && decision is HostClient.ForJob or HostClient.Always)
                    continue;
                var button = new Button { Content = label };
                button.Click += async (_, _) =>
                {
                    buttons.IsHitTestVisible = false;
                    await ActAsync(() => _client!.AnswerAsync(question, decision));
                };
                buttons.Children.Add(button);
            }

            // Everything that would be run or written is shown in full (scrolled), never cut: it is what is being approved.
            var arguments = new ScrollViewer
            {
                MaxHeight = 220,
                Content = new TextBlock
                {
                    Text = question.Arguments,
                    FontFamily = new FontFamily("Consolas"),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                },
            };
            var card = new StackPanel { Spacing = 8 };
            card.Children.Add(Text(Strings.BackgroundAsks(question.Name, question.JobId, question.Tool)));
            card.Children.Add(arguments);
            card.Children.Add(buttons);
            _questions.Children.Add(Card(card));
        }
    }

    private static Border Card(UIElement content) => new()
    {
        Child = content,
        Padding = new Thickness(16),
        CornerRadius = new CornerRadius(8),
        BorderThickness = new Thickness(1),
        BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
    };

    private void ShowSuggestions(IReadOnlyList<HostProposal> proposals)
    {
        if (!Changed(_suggestions, "p:" + string.Join('|', proposals.Select(p => p.Id))))
            return;
        if (proposals.Count == 0)
            _suggestions.Children.Add(Text(Strings.BackgroundNoSuggestions, secondary: true));
        foreach (var proposal in proposals)
        {
            var task = proposal.Kind == "task";
            var schedule = proposal.Kind == "schedule" ? JsonDocument.Parse(proposal.Extra).RootElement : (JsonElement?)null;
            var card = new StackPanel { Spacing = 8 };
            card.Children.Add(Text(schedule is not null ? Strings.BackgroundNewTask(proposal.Title)
                : task ? Strings.BackgroundSuggestTask(proposal.Title) : Strings.BackgroundSuggestMemory));
            // What would run or be saved, in full: it is what is being accepted.
            card.Children.Add(new ScrollViewer
            {
                MaxHeight = 160,
                Content = new TextBlock { Text = proposal.Body, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            });
            if (task)
                card.Children.Add(Text(Strings.BackgroundTools(proposal.Extra), secondary: true));
            if (schedule is { } file)
            {
                card.Children.Add(Text(Strings.BackgroundWhen(file.GetProperty("cron").GetString()!)));
                card.Children.Add(Text(Strings.BackgroundTools(file.GetProperty("tools").GetString()!), secondary: true));
                if (file.GetProperty("folder").GetString() is { Length: > 0 } folder)
                    card.Children.Add(Text(Strings.BackgroundFolder(folder), secondary: true));
            }
            // What accepting opens up is said on the card, where it is decided.
            var tools = schedule is { } drafted ? drafted.GetProperty("tools").GetString()! : task ? proposal.Extra : "";
            foreach (var warning in Strings.BackgroundRisks(tools))
                card.Children.Add(Text("⚠ " + warning));
            if (proposal.Reason.Length > 0)
                card.Children.Add(Text(proposal.Reason, secondary: true));

            var commands = new CheckBox { Content = Strings.BackgroundAllowCommands };
            if (schedule is not null)
            {
                var risk = Text("");
                var explain = () => risk.Text = commands.IsChecked == true
                    ? "⚠ " + Strings.BackgroundRisks("run_command").First() + "\n" + Strings.BackgroundAllowCommandsHint
                    : "";
                commands.Checked += (_, _) => explain();
                commands.Unchecked += (_, _) => explain();
                card.Children.Add(commands);
                card.Children.Add(risk);
            }

            var accept = new Button { Content = schedule is null ? Strings.BackgroundAccept : Strings.BackgroundCreate };
            var dismiss = new Button { Content = Strings.BackgroundDismiss };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            buttons.Children.Add(accept);
            buttons.Children.Add(dismiss);
            accept.Click += async (_, _) =>
            {
                buttons.IsHitTestVisible = false;
                await ActAsync(async () =>
                {
                    if (schedule is { } drafted)
                        TaskFiles.Add(TaskFiles.DefaultFolder, drafted.GetProperty(commands.IsChecked == true ? "yaml_commands" : "yaml").GetString()!);
                    else if (task)
                        await _client!.SubmitAsync(proposal);
                    else
                        SaveMemory(proposal);
                    await _client!.CloseProposalAsync(proposal.Id, accepted: true);
                });
                buttons.IsHitTestVisible = true;
            };
            dismiss.Click += async (_, _) =>
            {
                buttons.IsHitTestVisible = false;
                await ActAsync(() => _client!.CloseProposalAsync(proposal.Id, accepted: false));
            };
            card.Children.Add(buttons);
            _suggestions.Children.Add(Card(card));
        }
    }

    // Saved by the app, on the user's click: the host has no way to write memories.
    private static void SaveMemory(HostProposal proposal) =>
        new MemoryStore().Add(
            proposal.Body, Enum.TryParse<MemoryType>(proposal.Extra, out var type) ? type : MemoryType.Fact, MemoryItem.GlobalScope, "assistant");

    private void ShowTasks(IReadOnlyList<HostTask> tasks)
    {
        if (!Changed(_tasks, "t:" + string.Join('|', tasks)))
            return;
        if (tasks.Count == 0)
            _tasks.Children.Add(Text(Strings.BackgroundNoTasks, secondary: true));
        foreach (var task in tasks)
        {
            var run = new Button { Content = Strings.BackgroundRunNow };
            run.Click += async (_, _) => await ActAsync(() => _client!.SubmitAsync(task.Id));
            var off = new Button { Content = Strings.BackgroundDisable };
            off.Click += async (_, _) => await ActAsync(() =>
            {
                TaskFiles.Disable(TaskFiles.DefaultFolder, task.Id);
                return Task.CompletedTask;
            });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            buttons.Children.Add(run);
            buttons.Children.Add(off);
            _tasks.Children.Add(Row($"{task.Name}  ·  {Strings.BackgroundSchedule(task.Cron ?? "")}", buttons));
        }
    }

    private void ShowJobs(IReadOnlyList<HostJob> jobs)
    {
        if (!Changed(_jobs, "j:" + string.Join('|', jobs)))
            return;
        foreach (var job in jobs)
        {
            Button? action = null;
            if (job.IsOpen)
            {
                action = new Button { Content = Strings.BackgroundCancel };
                action.Click += async (_, _) => await ActAsync(() => _client!.CancelAsync(job.Id));
            }
            else if (job.Report is not null || job.Error is not null)
            {
                action = new Button { Content = Strings.BackgroundOpenReport };
                action.Click += async (_, _) => await _openJob(job);
            }
            var error = job.Status == "failed" && job.Error is { } e ? $"\n{e}" : "";
            _jobs.Children.Add(Row($"#{job.Id}  {job.Name}  ·  {Strings.BackgroundStatus(job.Status)}{error}", action));
        }
    }

    // A button's action can fail because the host went away meanwhile; the next refresh says so.
    private async Task ActAsync(Func<Task> action)
    {
        try
        {
            await action();
            _shown.Clear();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }
    }

    private static TextBlock Text(string text, bool secondary = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (secondary)
            block.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        return block;
    }

    private static Grid Row(string text, FrameworkElement? button)
    {
        var grid = new Grid { ColumnSpacing = 12, MinHeight = 36 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Text(text));
        if (button is not null)
        {
            Grid.SetColumn(button, 1);
            grid.Children.Add(button);
        }
        return grid;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
