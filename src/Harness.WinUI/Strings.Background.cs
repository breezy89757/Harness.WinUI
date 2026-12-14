// Harness.WinUI — Licensed under the MIT License.

namespace Harness.WinUI;

/// <summary>Texts of the background tasks window: what Harness.Host runs while the app is closed.</summary>
public static partial class Strings
{
    public static string BackgroundTitle => T("Background tasks", "背景任務");
    public static string BackgroundStarting => T("Starting the background host…", "正在啟動背景主機…");
    public static string BackgroundNoHost => T(
        "The background host didn't start. See host\\host.log in the data folder; this window keeps trying.",
        "背景主機啟動不了。原因在資料夾的 host\\host.log；這個視窗會繼續嘗試。");
    public static string BackgroundNotIncluded => T("This build doesn't include the background host.", "這個版本沒有附背景主機。");
    public static string BackgroundAtSignIn => T("Start when I sign in to Windows", "開機登入時自動啟動");
    public static string BackgroundAtSignInHint => T(
        "Off: after a restart, scheduled tasks only run once you open this window.",
        "關閉時：重開機後，要打開這個視窗一次，排程才會繼續跑。");
    public static string BackgroundConnected(string url) => T($"Connected to {url}", $"已連上 {url}");
    public static string BackgroundWaiting => T("Waiting for you", "等你核准");
    public static string BackgroundNothingWaiting => T("Nothing is waiting.", "目前沒有要核准的事。");
    public static string BackgroundAsks(string name, long job, string tool) => T($"\"{name}\" (job {job}) wants to use {tool}", $"「{name}」(job {job}) 要執行 {tool}");
    public static string BackgroundAllowOnce => T("Allow once", "允許一次");
    public static string BackgroundAllowJob => T("Allow for this job", "本任務都允許");
    public static string BackgroundAllowAlways => T("Always allow", "永遠允許");
    public static string BackgroundDeny => T("Deny", "拒絕");
    public static string BackgroundSuggestions => T("Suggestions", "建議");
    public static string BackgroundNoSuggestions => T("No suggestions.", "目前沒有建議。");
    public static string BackgroundSuggestTask(string title) => T($"Task: {title}", $"任務：{title}");
    public static string BackgroundSuggestMemory => T("Remember this?", "要記住這件事嗎？");
    public static string BackgroundTools(string tools) => T($"Tools: {(tools.Length == 0 ? "read only" : tools)}", $"工具：{(tools.Length == 0 ? "唯讀" : tools)}");
    public static string BackgroundAccept => T("Accept", "接受");
    public static string BackgroundDismiss => T("Dismiss", "忽略");
    public static string BackgroundDescribePlaceholder => T(
        "Describe a task in one sentence, e.g. every weekday at 9, tell me what is new at https://…",
        "一句話建任務，例如：每個平日早上 9 點，幫我看 https://… 有沒有新文章");
    public static string BackgroundDescribe => T("Draft it", "擬任務");
    public static string BackgroundDrafting => T("Drafting… the draft appears under Suggestions.", "擬草稿中…完成後會出現在「建議」。");
    public static string BackgroundDraftNone => T("No draft was made; open the job's report to see what was missing.", "沒有擬出草稿；開啟下面那筆工作的報告看缺了什麼。");
    public static string BackgroundNewTask(string name) => T($"New task: {name}", $"新任務：{name}");
    public static string BackgroundWhen(string cron) => T($"Runs: {BackgroundSchedule(cron)}", $"排程：{BackgroundSchedule(cron)}");
    public static string BackgroundFolder(string folder) => T($"Folder: {folder}", $"資料夾：{folder}");
    public static string BackgroundCreate => T("Create", "建立");
    public static string BackgroundDisable => T("Turn off", "停用");

    // The common shapes in words; anything else is shown as the cron line it is.
    public static string BackgroundSchedule(string cron)
    {
        if (cron.Length == 0)
            return BackgroundByHand;
        if (cron.StartsWith("at ", StringComparison.Ordinal))
            return T($"once, {cron[3..]}", $"只跑一次 {cron[3..]}");
        var part = cron.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (part is not [var minute, var hour, "*", "*", var day] || !int.TryParse(minute, out var m) || !int.TryParse(hour, out var h))
            return cron;
        var days = day switch
        {
            "*" => T("every day", "每天"),
            "1-5" => T("weekdays", "平日"),
            "0" or "7" => T("Sundays", "每週日"),
            "1" => T("Mondays", "每週一"),
            "2" => T("Tuesdays", "每週二"),
            "3" => T("Wednesdays", "每週三"),
            "4" => T("Thursdays", "每週四"),
            "5" => T("Fridays", "每週五"),
            "6" => T("Saturdays", "每週六"),
            _ => null,
        };
        return days is null ? cron : $"{days} {h:00}:{m:00}";
    }

    public static string BackgroundAskedFor(string name) => T($"Result of the background task \"{name}\"", $"背景任務「{name}」的結果");
    /// <summary>The risks of a set of tools (names separated by commas).</summary>
    public static IEnumerable<string> BackgroundRisks(string tools)
    {
        var names = tools.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Contains("run_command"))
        {
            yield return T("Can run commands: once you allow one, it can do anything you can on this PC. Read it first.",
                "會執行指令：你一按允許，它能做任何你在這台電腦上能做的事。先看清楚內容。");
        }
        if (names.Any(n => n is "read_file" or "list_directory" or "find_files" or "search_text") && names.Any(n => n is "fetch_url" or "web_search"))
        {
            yield return T("Reads files and goes online, neither asks: a malicious page could get file contents sent out. Keep the folder narrow.",
                "讀檔和上網都不會詢問：惡意網頁可能誘導它把檔案內容傳出去。資料夾範圍設小一點。");
        }
    }

    public static string BackgroundAllowCommands => T("Allow this task to run commands (scripts)", "允許這個任務執行指令（跑腳本）");
    public static string BackgroundAllowCommandsHint => T(
        "Each command still waits for you. Answer \"Always allow\" once and the same kind of simple command runs by itself from then on.",
        "每個指令仍會先問你。按一次「永遠允許」，之後同類的簡單指令就會自己跑。");
    public static string BackgroundTasks => T("Tasks", "任務");
    public static string BackgroundNoTasks => T("No tasks yet: describe one in the box above.", "還沒有任務：在上面用一句話建一個。");
    public static string BackgroundRunNow => T("Run now", "現在執行");
    public static string BackgroundByHand => T("by hand", "手動");
    public static string BackgroundJobs => T("Latest jobs", "最近的工作");
    public static string BackgroundCancel => T("Cancel", "取消");
    public static string BackgroundOpenReport => T("Open in chat", "開啟對話");
    public static string BackgroundUseInChat => T("Let chat hand in tasks", "讓聊天可以派工");
    public static string BackgroundUseInChatDone => T("Added to MCP servers as \"harness-host\".", "已加到 MCP 伺服器，名稱 harness-host。");
    public static string BackgroundStatus(string status) => status switch
    {
        "queued" => T("Queued", "排隊中"),
        "running" => T("Running", "執行中"),
        "awaiting_input" => T("Waiting for approval", "等核准"),
        "completed" => T("Done", "完成"),
        "failed" => T("Failed", "失敗"),
        "cancelled" => T("Cancelled", "已取消"),
        _ => status,
    };
}
