using System.ComponentModel;
using System.Diagnostics;

namespace Nikkiward.Features.Automation;

/// <summary>What the automation page shows, and which of its buttons may act right now.</summary>
internal static class AutomationPage
{
    internal const string Route = "automation";

    internal static readonly string[] Actions =
    [
        "acknowledge", "reset", "poll", "link", "confirm", "unlink", "open", "get",
        "select", "quit", "run", "console", "whimbox-run", "whimbox-stop",
    ];

    /// <param name="Loaded">False until the linked programs were looked at for the first time since enabling.</param>
    internal sealed record Inputs(
        AutomationDocument Document,
        bool Loaded,
        bool Busy,
        string? Message,
        AutomationToolState MaaNikki,
        MaaNikkiSnapshot? Snapshot,
        MaaNikkiWebEndpoint? Web,
        bool MaaNikkiProcess,
        AutomationToolState Whimbox,
        WhimboxSnapshot Link,
        bool WhimboxProcess)
    {
        internal bool MaaNikkiRunning => Web is not null || MaaNikkiProcess;

        /// <summary>The task list a run would use: the remembered one while it still exists, else the first usable.</summary>
        internal string? Instance => Snapshot is null ? null
            : Snapshot.CanRun(Document.MaaNikkiInstance) ? Document.MaaNikkiInstance
            : Snapshot.Instances.FirstOrDefault(item => item.Runnable)?.Name;
    }

    internal static bool Allowed(string action, AutomationTool? tool, Inputs inputs)
    {
        if (action == "poll") return true;
        if (inputs.Busy) return false;
        if (!inputs.Document.Acknowledged) return action == "acknowledge";
        if (action == "reset") return true;
        if (!inputs.Loaded) return false;
        var maa = inputs.MaaNikki;
        var whimbox = inputs.Whimbox;
        var state = tool == AutomationTool.Whimbox ? whimbox : maa;
        return action switch
        {
            "get" or "link" => tool is not null,
            "confirm" => tool is not null && state.Status == AutomationToolStatus.Changed,
            "unlink" => tool is not null && state.Status != AutomationToolStatus.NotLinked,
            // MaaNikki has no single-instance guard: a second copy would run its tasks alongside the first.
            "open" => tool == AutomationTool.Whimbox ? whimbox.IsReady : tool == AutomationTool.MaaNikki && maa.IsReady && !inputs.MaaNikkiRunning,
            "select" or "quit" => maa.IsReady,
            "run" => maa.IsReady && !inputs.MaaNikkiRunning && inputs.Instance is not null,
            "console" => maa.IsReady && inputs.Web is not null,
            "whimbox-run" => whimbox.IsReady && inputs.Link is { Connected: true, Run: null, SessionBusy: false },
            "whimbox-stop" => whimbox.IsReady && inputs.Link is { Connected: true, Run: not null },
            _ => false,
        };
    }

    internal static object State(Inputs inputs)
    {
        var acknowledged = inputs.Document.Acknowledged;
        var shown = acknowledged && inputs.Loaded;
        bool Can(string action, AutomationTool? tool = null) => Allowed(action, tool, inputs);
        var snapshot = inputs.Snapshot;
        var link = inputs.Link;
        var running = link.Run;
        return new
        {
            acknowledged,
            // Until the first look is back the page draws no cards, rather than "not linked" for a moment.
            loading = acknowledged && !inputs.Loaded,
            busy = inputs.Busy,
            message = inputs.Message,
            maaNikki = !shown ? null : new
            {
                status = StatusText(inputs.MaaNikki, snapshot?.Version ?? inputs.MaaNikki.Version),
                linked = inputs.MaaNikki.Status != AutomationToolStatus.NotLinked,
                ready = inputs.MaaNikki.IsReady,
                changed = inputs.MaaNikki.Status == AutomationToolStatus.Changed,
                path = inputs.MaaNikki.ExecutablePath,
                running = inputs.MaaNikkiRunning,
                activity = !inputs.MaaNikki.IsReady ? null
                    : inputs.Web is { } web ? $"运行中 · 本机端口 {web.Port}"
                    : inputs.MaaNikkiProcess ? (snapshot?.WebEnabled == false ? "运行中 · 它的 Web 服务已关闭" : "运行中 · 正在等它的界面就绪")
                    : "未运行",
                problem = inputs.MaaNikki.IsReady ? snapshot?.Problem : null,
                instances = inputs.MaaNikki.IsReady ? snapshot?.Instances.Select(item => new
                {
                    name = item.Name,
                    runnable = item.Runnable,
                    detail = item.Runnable ? $"已勾选 {item.EnabledTasks} / {item.TotalTasks} 项" : "名称重复，MaaNikki 不会执行",
                }) : null,
                instance = inputs.MaaNikki.IsReady ? inputs.Instance : null,
                quitAfterRun = inputs.Document.MaaNikkiQuitAfterRun,
                canLink = Can("link", AutomationTool.MaaNikki),
                canConfirm = Can("confirm", AutomationTool.MaaNikki),
                canUnlink = Can("unlink", AutomationTool.MaaNikki),
                canOpen = Can("open", AutomationTool.MaaNikki),
                canRun = Can("run"),
                canConsole = Can("console"),
                canChoose = Can("select"),
            },
            whimbox = !shown ? null : new
            {
                status = StatusText(inputs.Whimbox, inputs.Whimbox.Version),
                linked = inputs.Whimbox.Status != AutomationToolStatus.NotLinked,
                ready = inputs.Whimbox.IsReady,
                changed = inputs.Whimbox.Status == AutomationToolStatus.Changed,
                path = inputs.Whimbox.ExecutablePath,
                connected = link.Connected,
                task = running?.TaskId,
                activity = !inputs.Whimbox.IsReady ? null
                    : running is not null ? "正在执行：" + ToolName(link, running.ToolId) + (running.Phase == "stopping" ? "（正在停止）" : "")
                    : link is { Connected: true, SessionBusy: true } ? "正在执行它自己发起的任务"
                    : link.Connected ? "已连接，空闲"
                    : inputs.WhimboxProcess ? "已打开，正在等后端就绪" : "未运行",
                tools = inputs.Whimbox.IsReady && link.Connected
                    ? link.Tools.Where(tool => !tool.NeedsInput).Select(tool => new { id = tool.Id, name = tool.Name, description = tool.Description })
                    : null,
                oneDragon = link.Tools.Any(tool => tool.Id == WhimboxLink.OneDragon && !tool.NeedsInput),
                log = inputs.Whimbox.IsReady ? link.Log : Array.Empty<string>(),
                canLink = Can("link", AutomationTool.Whimbox),
                canConfirm = Can("confirm", AutomationTool.Whimbox),
                canUnlink = Can("unlink", AutomationTool.Whimbox),
                canOpen = Can("open", AutomationTool.Whimbox),
                canRun = Can("whimbox-run"),
                canStop = Can("whimbox-stop"),
            },
        };
    }

    private static string ToolName(WhimboxSnapshot link, string id) =>
        link.Tools.FirstOrDefault(tool => tool.Id == id)?.Name ?? (id.Length == 0 ? "任务" : id);

    private static string StatusText(AutomationToolState tool, string? version) => tool.Status switch
    {
        AutomationToolStatus.NotLinked => "尚未关联",
        AutomationToolStatus.Missing => "已关联，但程序不在原处",
        AutomationToolStatus.Changed => "程序文件有变化，等你确认",
        _ => string.IsNullOrWhiteSpace(version) ? "已关联" : "已关联 · " + (char.IsAsciiDigit(version[0]) ? "v" : "") + version,
    };
}

internal static class AutomationLauncher
{
    private const int UserCancelled = 1223;

    /// <summary>
    /// Starts the program the way a double-click would. Both tools ask Windows for administrator
    /// rights themselves; declining that prompt is a normal outcome and reads as "not started".
    /// </summary>
    internal static bool Start(string executablePath, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath),
            UseShellExecute = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == UserCancelled)
        {
            return false;
        }
    }

    internal static bool IsRunning(AutomationTool tool) =>
        LocalProcesses.Exists(Path.GetFileNameWithoutExtension(AutomationToolRules.ExecutableName(tool)));
}
