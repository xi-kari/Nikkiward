using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Nikkiward.Features.Automation;
using Nikkiward.Features.Pages;

internal static class AutomationTests
{
    internal static (string, Func<Task>)[] All => [
        ("automation starts disabled and remembers the accepted notice", NoticeIsRemembered),
        ("automation links only the named programs", LinkValidatesTheProgram),
        ("a linked program that changed waits for confirmation", ChangedProgramWaitsForConfirmation),
        ("a damaged automation record reads as nothing linked", DamagedRecordReadsAsEmpty),
        ("MaaNikki task lists are read without touching its folder", MaaNikkiConfigurationIsRead),
        ("MaaNikki run arguments use its own switches", MaaNikkiRunArguments),
        ("a MaaNikki port counts only when the linked program listens on it", PortBelongsToTheLinkedProgram),
        ("Windows names the process behind a listening port", WindowsNamesTheListener),
        ("the Whimbox link lists tools and follows a run", WhimboxRunIsFollowed),
        ("the Whimbox link refuses what it cannot run safely", WhimboxRefusals),
        ("the Whimbox link keeps to the session and task the page showed", WhimboxSessionAndTarget),
        ("a Whimbox run that ended before its answer is not shown as running", WhimboxEndBeforeAnswer),
        ("the Whimbox link reports a missing or lost backend as offline", WhimboxOffline),
        ("the Whimbox link recovers from a backend that leaves mid-handshake", WhimboxHandshakeRaces),
        ("the Whimbox link keeps what the backend announces mid-handshake", WhimboxHandshakeNews),
        ("a Whimbox session that changed while it was looked up is taken as it is now", WhimboxLookupNews),
        ("automation buttons follow what is safe right now", PageRules),
        ("the automation page state serializes for the page", PageStateSerializes),
        ("automation is a routed destination with an optional tab", RouteAndOptionalTab),
    ];

    private static async Task NoticeIsRemembered()
    {
        using var fixture = new Fixture();
        var registry = new AutomationToolRegistry(fixture.Root);
        Require(!registry.Load().Acknowledged && registry.Load().MaaNikki is null, "a fresh install has nothing enabled");
        Require(!File.Exists(registry.DocumentPath), "reading does not create the record");
        Require((await registry.AcknowledgeAsync()).Acknowledged, "accepting returns the new record");
        var first = new AutomationToolRegistry(fixture.Root).Load().AcknowledgedAtUtc;
        Require(first is not null, "the acceptance survives a restart");
        await registry.AcknowledgeAsync();
        Require(registry.Load().AcknowledgedAtUtc == first, "accepting twice keeps the first time");
        await registry.SaveMaaNikkiChoiceAsync("日常任务", true);
        var saved = registry.Load();
        Require(saved is { MaaNikkiInstance: "日常任务", MaaNikkiQuitAfterRun: true, Acknowledged: true }, "the run choice is kept");
        await registry.ResetAsync();
        Require(!File.Exists(registry.DocumentPath) && !registry.Load().Acknowledged, "disabling removes the record");
    }

    private static async Task LinkValidatesTheProgram()
    {
        using var fixture = new Fixture();
        var registry = new AutomationToolRegistry(fixture.Root);
        var maa = fixture.MaaNikki();
        var document = await registry.RegisterAsync(AutomationTool.MaaNikki, maa);
        var state = await registry.InspectAsync(document, AutomationTool.MaaNikki);
        Require(state is { Status: AutomationToolStatus.Ready, Version: "0.9.52" } && state.ExecutablePath == maa, "MaaNikki links with its version");
        Require((await registry.InspectAsync(document, AutomationTool.Whimbox)).Status == AutomationToolStatus.NotLinked, "the other tool stays unlinked");

        var renamed = Path.Combine(Path.GetDirectoryName(maa)!, "Other.exe");
        File.WriteAllText(renamed, "x");
        await Refuses<InvalidDataException>(() => registry.RegisterAsync(AutomationTool.MaaNikki, renamed), "another file name");

        var bare = fixture.Folder("bare");
        File.WriteAllText(Path.Combine(bare, "MaaNikki.exe"), "x");
        await Refuses<InvalidDataException>(() => registry.RegisterAsync(AutomationTool.MaaNikki, Path.Combine(bare, "MaaNikki.exe")), "no interface.json");

        var foreign = fixture.Folder("foreign");
        File.WriteAllText(Path.Combine(foreign, "MaaNikki.exe"), "x");
        File.WriteAllText(Path.Combine(foreign, "interface.json"), """{"name":"MaaEnd","version":"1.0"}""");
        await Refuses<InvalidDataException>(() => registry.RegisterAsync(AutomationTool.MaaNikki, Path.Combine(foreign, "MaaNikki.exe")), "another project");

        await Refuses<FileNotFoundException>(() => registry.RegisterAsync(AutomationTool.Whimbox, Path.Combine(fixture.Root, "whimbox_app.exe")), "a missing file");
        await Refuses<InvalidDataException>(() => registry.RegisterAsync(AutomationTool.Whimbox, maa), "MaaNikki offered as Whimbox");
        var whimbox = Path.Combine(fixture.Folder("whimbox"), "whimbox_app.exe");
        File.WriteAllText(whimbox, "electron");
        document = await registry.RegisterAsync(AutomationTool.Whimbox, whimbox);
        Require(document.MaaNikki is not null && document.Whimbox?.ExecutablePath == whimbox, "both tools are kept side by side");
        document = await registry.UnregisterAsync(AutomationTool.MaaNikki);
        Require(document.MaaNikki is null && document.Whimbox is not null, "unlinking one keeps the other");
    }

    private static async Task ChangedProgramWaitsForConfirmation()
    {
        using var fixture = new Fixture();
        var registry = new AutomationToolRegistry(fixture.Root);
        var maa = fixture.MaaNikki();
        var document = await registry.RegisterAsync(AutomationTool.MaaNikki, maa);
        File.WriteAllText(maa, "a newer, longer build of the client");
        Require((await registry.InspectAsync(document, AutomationTool.MaaNikki)).Status == AutomationToolStatus.Changed, "a changed file is reported");
        Require((await registry.VerifyForLaunchAsync(document, AutomationTool.MaaNikki)).Status == AutomationToolStatus.Changed, "and is not launched");

        document = await registry.RegisterAsync(AutomationTool.MaaNikki, maa);
        Require((await registry.InspectAsync(document, AutomationTool.MaaNikki)).IsReady, "confirming accepts the new file");
        var copy = Path.Combine(fixture.Folder("alias"), "MaaNikki.exe");
        File.Copy(maa, copy);
        Require(registry.HasConfirmedContent(document.MaaNikki!, copy), "the same content at another path is recognised");
        Require(!registry.HasConfirmedContent(document.MaaNikki!, Path.Combine(fixture.Root, "MaaNikki", "interface.json")) &&
            !registry.HasConfirmedContent(document.MaaNikki!, Path.Combine(fixture.Root, "missing.exe")), "other content, or none, is not");

        // The page's repeated looks trust an unchanged size and write time; a launch never does.
        var (length, stamp) = (new FileInfo(maa).Length, File.GetLastWriteTimeUtc(maa));
        File.WriteAllText(maa, "a wrong build, same length, of this");
        File.SetLastWriteTimeUtc(maa, stamp);
        Require(new FileInfo(maa).Length == length && File.GetLastWriteTimeUtc(maa) == stamp, "the swapped file looks the same from outside");
        Require((await registry.InspectAsync(document, AutomationTool.MaaNikki)).IsReady, "the remembered digest answers a repeated look");
        Require((await registry.VerifyForLaunchAsync(document, AutomationTool.MaaNikki)).Status == AutomationToolStatus.Changed, "a launch hashes the file again");
        Require((await registry.InspectAsync(document, AutomationTool.MaaNikki)).Status == AutomationToolStatus.Changed, "and the page sees it from then on");

        File.Delete(maa);
        var missing = await registry.InspectAsync(document, AutomationTool.MaaNikki);
        Require(missing.Status == AutomationToolStatus.Missing && missing.ExecutablePath == maa, "a removed program is reported with its old place");
    }

    private static Task DamagedRecordReadsAsEmpty()
    {
        using var fixture = new Fixture();
        var registry = new AutomationToolRegistry(fixture.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(registry.DocumentPath)!);
        foreach (var text in new[]
        {
            "{ not json",
            """{"schemaVersion":99,"acknowledgedAtUtc":"2026-12-15T00:00:00+00:00"}""",
            """{"schemaVersion":1,"acknowledgedAtUtc":"2026-12-15T00:00:00+00:00","maaNikki":{"executablePath":"MaaNikki.exe","sha256":"00"}}""",
            """{"schemaVersion":1,"acknowledgedAtUtc":"2026-12-15T00:00:00+00:00","padding":" """ + new string(' ', 1024 * 1024) + "\"}",
        })
        {
            File.WriteAllText(registry.DocumentPath, text);
            var document = registry.Load();
            Require(!document.Acknowledged && document.MaaNikki is null, "unusable record of " + text.Length + " characters");
        }
        return Task.CompletedTask;
    }

    private static Task MaaNikkiConfigurationIsRead()
    {
        using var fixture = new Fixture();
        var folder = Path.GetDirectoryName(fixture.MaaNikki())!;
        var fresh = MaaNikkiInstall.Read(folder);
        Require(fresh is { Version: "0.9.52", WebEnabled: true, WebPort: MaaNikkiInstall.DefaultWebPort } &&
            fresh.Instances.Count == 0 && fresh.Problem is not null, "an unconfigured MaaNikki says so");

        Directory.CreateDirectory(Path.Combine(folder, "config"));
        var config = Path.Combine(folder, "config", "mxu-MaaNikki.json");
        File.WriteAllText(config, "\uFEFF" + """
            {
              // MaaNikki's client reads this file as JSON with comments
              "version": "1.0",
              "instances": [
                {"id": "a", "name": "日常任务", "tasks": [{"id": "1", "taskName": "Dig", "enabled": true}, {"id": "2", "taskName": "Home", "enabled": false}]},
                {"id": "b", "name": "小号", "tasks": []},
                {"id": "c", "name": "小号", "tasks": [{"id": "3", "taskName": "Dig", "enabled": true}]},
                {"id": "d", "tasks": []},
                "broken",
              ],
              "settings": {"webServerEnabled": false, "webServerPort": 13000, "theme": "dark"},
            }
            """);
        var before = File.GetLastWriteTimeUtc(config);
        var read = MaaNikkiInstall.Read(folder);
        Require(read is { WebEnabled: false, WebPort: 13000, Problem: null } && read.Instances.Count == 3, "settings and named task lists are read");
        Require(read.Instances[0] is { Name: "日常任务", EnabledTasks: 1, TotalTasks: 2, Runnable: true }, "task counts");
        Require(read.Instances.Skip(1).All(item => item is { Name: "小号", Runnable: false }), "a shared name cannot be run");
        Require(read.CanRun("日常任务") && !read.CanRun("小号") && !read.CanRun("没有") && !read.CanRun(null), "only a unique name runs");
        Require(File.GetLastWriteTimeUtc(config) == before && Directory.GetFiles(Path.Combine(folder, "config")).Length == 1, "the folder is left as it was");

        File.WriteAllText(config, """{"version":"1.0","instances":[],"settings":{"webServerPort":0}}""");
        var empty = MaaNikkiInstall.Read(folder);
        Require(empty is { WebEnabled: true, WebPort: MaaNikkiInstall.DefaultWebPort } && empty.Problem is not null, "defaults for an empty configuration");
        File.WriteAllText(config, "[1,2");
        Require(MaaNikkiInstall.Read(folder) is { Version: "0.9.52" } half && half.Instances.Count == 0 && half.Problem is not null, "a half-written file is not fatal");
        File.WriteAllText(config, """{"instances":[""" + string.Join(',', Enumerable.Range(0, 5000).Select(i => $$"""{"name":"n{{i % 2500}}"}""")) + "]}");
        var many = MaaNikkiInstall.Read(folder);
        Require(many.Instances.Count == 200 && many.Instances.All(item => item.Runnable), "an oversized list is cut short before it is compared");
        Require(MaaNikkiInstall.Read(fixture.Root).Problem is not null && !MaaNikkiInstall.TryIdentify(fixture.Root, out _), "a folder that is not MaaNikki");
        return Task.CompletedTask;
    }

    private static Task MaaNikkiRunArguments()
    {
        Require(MaaNikkiInstall.RunArguments("日常 任务", false).SequenceEqual(["--autostart", "--instance=日常 任务"]), "the name stays one argument");
        Require(MaaNikkiInstall.RunArguments("-q", true).SequenceEqual(["--autostart", "--instance=-q", "--quit-after-run"]), "a name cannot become a switch");
        foreach (var name in new[] { "", "a\nb", new string('x', 201) })
        {
            try
            {
                MaaNikkiInstall.RunArguments(name, false);
                throw new Exception("accepted an unusable name");
            }
            catch (InvalidDataException)
            {
            }
        }
        return Task.CompletedTask;
    }

    private static Task PortBelongsToTheLinkedProgram()
    {
        const string linked = @"D:\Tools\MaaNikki\MaaNikki.exe";
        // 1: the linked program. 2: another program built on the same client. 3: a MaaNikki of other content elsewhere.
        var files = new Dictionary<int, string> { [1] = @"d:\tools\maanikki\MAANIKKI.EXE", [2] = @"C:\Programs\MaaPetit\MaaPetit.exe", [3] = @"E:\Old\MaaNikki.exe" };
        var hashed = new List<string>();
        bool Owns(int process) => MaaNikkiProbe.Owns(linked, path => { hashed.Add(path); return false; }, files[process], "MaaNikki");
        (int, int)[] table = [(12700, 1), (12701, 2), (12702, 3), (12704, 1), (12703, 1), (12711, 1), (80, 1)];
        Require(MaaNikkiProbe.Find(12701, Owns, () => table)?.Port == 12703, "the lowest port in the ten the linked program listens on");
        Require(hashed.SequenceEqual([@"E:\Old\MaaNikki.exe"]), "only a file of the program's name is ever compared by content");
        Require(MaaNikkiProbe.Find(12701, Owns, () => [(12701, 2), (12702, 3), (12711, 1), (12700, 1)]) is null, "ports held by anything else, or outside the ten, do not count");
        Require(MaaNikkiProbe.Find(12701, Owns, () => []) is null, "nothing listening");
        Require(new MaaNikkiWebEndpoint(12703).Address.AbsoluteUri == "http://127.0.0.1:12703/", "the address is this computer's loopback");

        Require(MaaNikkiProbe.Owns(linked, _ => true, @"X:\Alias\MaaNikki.exe", null), "the confirmed content under another path is the linked program");
        Require(!MaaNikkiProbe.Owns(linked, _ => true, @"X:\Alias\Other.exe", "MaaNikki"), "another file name is not, whatever it contains");
        Require(MaaNikkiProbe.Owns(linked, _ => false, null, "maanikki") && !MaaNikkiProbe.Owns(linked, _ => true, null, "python") &&
            !MaaNikkiProbe.Owns(linked, _ => true, null, null), "a process Windows will not open is told by its name alone");
        return Task.CompletedTask;
    }

    private static Task WindowsNamesTheListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port;
        try
        {
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Require(LocalProcesses.Listeners().Where(item => item.Port == port).Select(item => item.ProcessId).SequenceEqual([Environment.ProcessId]),
                "this test's own listener is attributed to this process");
            Require(string.Equals(LocalProcesses.ImagePath(Environment.ProcessId), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase),
                "the program file of a process: " + LocalProcesses.ImagePath(Environment.ProcessId));
            using var self = Process.GetCurrentProcess();
            Require(LocalProcesses.Name(Environment.ProcessId) == self.ProcessName && LocalProcesses.Exists(self.ProcessName), "its name");
            Require(MaaNikkiProbe.Find(port, process => MaaNikkiProbe.Owns(Environment.ProcessPath!, _ => false,
                LocalProcesses.ImagePath(process), LocalProcesses.Name(process)))?.Port == port, "found through the real table");
            Require(MaaNikkiProbe.Find(port, process => MaaNikkiProbe.Owns(@"C:\Elsewhere\" + Path.GetFileName(Environment.ProcessPath!), _ => false,
                LocalProcesses.ImagePath(process), LocalProcesses.Name(process))) is null, "but not for another program of the same name");
        }
        finally
        {
            listener.Stop();
        }

        Require(LocalProcesses.Listeners().All(item => item.Port != port), "a closed listener is gone from the table");
        Require(LocalProcesses.ImagePath(0) is null && LocalProcesses.Name(int.MaxValue) is null &&
            !LocalProcesses.Exists("nikkiward-no-such-process"), "processes that cannot be opened or do not exist");
        return Task.CompletedTask;
    }

    private static async Task WhimboxRunIsFollowed()
    {
        var socket = new FakeSocket();
        await using var link = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(socket));
        var changes = 0;
        link.Changed += () => Interlocked.Increment(ref changes);
        Require(!link.Snapshot().Connected, "offline before connecting");
        Require(await link.ConnectAsync(), "connects to a backend that answers");
        var snapshot = link.Snapshot();
        Require(snapshot is { Connected: true, Run: null, SessionBusy: false } && snapshot.Tools.Count == 3, "tools are listed once");
        Require(snapshot.Tools.Single(tool => tool.Id == "nikki.all_in_one") is { Name: "一条龙", NeedsInput: false }, "one-dragon needs no input");
        Require(snapshot.Tools.Single(tool => tool.Id == "nikki.run_macro").NeedsInput, "a tool with required input is marked");
        Require(socket.Methods.SequenceEqual(["health", "plugin.list", "session.list"]), "connecting only reads");

        await link.RunAsync(WhimboxLink.OneDragon);
        var run = socket.Sent.Last();
        Require(run.GetProperty("method").GetString() == "task.run" &&
            run.GetProperty("params").GetProperty("session_id").GetString() == "sess_default" &&
            run.GetProperty("params").GetProperty("tool_id").GetString() == "nikki.all_in_one", "the run names the session and the tool");
        Require(link.Snapshot().Run is { TaskId: "task_1", ToolId: "nikki.all_in_one" }, "the run is tracked");

        socket.Notify("event.run.status", new { session_id = "sess_default", run_id = "task_1", task_id = "task_1", source = "task", phase = "running", tool_id = "nikki.all_in_one" });
        socket.Notify("event.run.log", new { session_id = "sess_default", run_id = "task_1", source = "task", message = "开始执行一条龙任务\n进入游戏", raw_message = "", level = "info" });
        socket.Notify("event.run.status", new { session_id = "sess_default", run_id = "sess_default", source = "agent", phase = "completed" });
        socket.Notify("event.unknown", new { anything = 1 });
        await Until(() => link.Snapshot().Log.Count == 2, "log lines arrive");
        Require(link.Snapshot() is { Run.Phase: "running" } && link.Snapshot().Log.SequenceEqual(["开始执行一条龙任务", "进入游戏"]), "progress is followed");

        await link.StopAsync("task_1");
        Require(socket.Sent.Last().GetProperty("method").GetString() == "task.stop" &&
            socket.Sent.Last().GetProperty("params").GetProperty("task_id").GetString() == "task_1", "stopping names the task");
        socket.Notify("event.run.status", new { session_id = "sess_default", task_id = "task_1", source = "task", phase = "stopping", tool_id = "nikki.all_in_one" });
        socket.Notify("event.run.status", new { session_id = "sess_default", task_id = "task_1", source = "task", phase = "cancelled", tool_id = "nikki.all_in_one" });
        await Until(() => link.Snapshot().Run is null, "the run ends");
        Require(link.Snapshot().Log.Last() == "任务已停止。" && changes > 0, "the end is recorded and announced");

        // A run started in the Whimbox window itself is shown, and can be stopped from here too.
        socket.Notify("event.session.state", new { session_id = "sess_default", state = "RUNNING" });
        socket.Notify("event.run.status", new { session_id = "sess_default", task_id = "task_9", source = "task", phase = "started", tool_id = "nikki.dig" });
        await Until(() => link.Snapshot() is { SessionBusy: true, Run.TaskId: "task_9" }, "a run started elsewhere is seen");
        await Refuses<AutomationException>(() => link.RunAsync("nikki.dig"), "a second run while one is active");
        socket.Notify("event.run.status", new { session_id = "sess_default", task_id = "task_9", source = "task", phase = "error", error = "找不到游戏窗口" });
        socket.Notify("event.session.state", new { session_id = "sess_default", state = "IDLE" });
        await Until(() => link.Snapshot() is { SessionBusy: false, Run: null }, "that run ends");
        Require(link.Snapshot().Log.Last() == "任务出错：找不到游戏窗口", "its failure is recorded");
    }

    private static async Task WhimboxRefusals()
    {
        var socket = new FakeSocket();
        await using var link = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(socket));
        await Refuses<AutomationException>(() => link.RunAsync(WhimboxLink.OneDragon), "running before connecting");
        await Refuses<AutomationException>(() => link.StopAsync("task_1"), "stopping before connecting");
        socket.Sessions = "[]";
        Require(await link.ConnectAsync(), "a backend without a session still connects");
        await Refuses<AutomationException>(() => link.RunAsync("nikki.run_macro"), "a tool that needs input");
        await Refuses<AutomationException>(() => link.RunAsync("nikki.unknown"), "a tool the backend did not list");
        await Refuses<AutomationException>(() => link.RunAsync(WhimboxLink.OneDragon), "no session yet");
        Require(!socket.Methods.Contains("session.create") && !socket.Methods.Contains("task.run"), "Nikkiward never creates the session itself");
        await Refuses<AutomationException>(() => link.StopAsync("task_1"), "nothing to stop");

        socket.Sessions = """[{"session_id":"sess_default","name":"default","profile":"default","state":"RUNNING"}]""";
        await Refuses<AutomationException>(() => link.RunAsync(WhimboxLink.OneDragon), "a session found busy");
        Require(link.Snapshot().SessionBusy && !socket.Methods.Contains("task.run"), "the busy session is remembered, nothing is sent");
        socket.Notify("event.session.state", new { session_id = "sess_default", state = "IDLE" });
        await Until(() => !link.Snapshot().SessionBusy, "the session becomes free");

        socket.FailRun = "session not found";
        try
        {
            await link.RunAsync(WhimboxLink.OneDragon);
            throw new Exception("a rejected run was reported as started");
        }
        catch (AutomationException ex)
        {
            Require(ex.Message.Contains("session not found"), "the backend's reason is passed on: " + ex.Message);
        }
        Require(link.Snapshot().Run is null, "a rejected run is not tracked");
    }

    private static async Task WhimboxSessionAndTarget()
    {
        var socket = new FakeSocket();
        await using var link = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(socket));
        Require(await link.ConnectAsync(), "connected");

        // Another session's task is its own business: it is neither shown nor offered for stopping.
        socket.Notify("event.run.status", new { session_id = "sess_other", task_id = "task_x", source = "task", phase = "started", tool_id = "nikki.dig" });
        socket.Notify("event.run.log", new { session_id = "sess_other", source = "task", message = "别的会话" });
        socket.Notify("event.session.state", new { session_id = "sess_other", state = "RUNNING" });
        socket.Notify("event.run.log", new { session_id = "sess_default", source = "task", message = "本会话" });
        await Until(() => link.Snapshot().Log.Count > 0, "this session's line arrives after the others were read");
        Require(link.Snapshot() is { Run: null, SessionBusy: false } && link.Snapshot().Log.SequenceEqual(["本会话"]), "only this session is followed");

        await link.RunAsync("nikki.dig");
        await Refuses<AutomationException>(() => link.StopAsync("task_0"), "a task the page no longer shows");
        Require(socket.Methods.Count(method => method == "task.stop") == 0, "nothing is stopped for a stale button");
        await link.StopAsync("task_1");
        socket.Notify("event.run.status", new { session_id = "sess_default", task_id = "task_1", source = "task", phase = "cancelled" });
        await Until(() => link.Snapshot().Run is null, "stopped");
        socket.Notify("event.run.status", new { session_id = "sess_default", task_id = "task_1", source = "task", phase = "running" });
        socket.Notify("event.run.log", new { session_id = "sess_default", source = "task", message = "之后" });
        await Until(() => link.Snapshot().Log.Last() == "之后", "later lines arrive");
        Require(link.Snapshot().Run is null, "a late word about an ended task does not bring it back");

        // A closed session is not used again; the next run asks which session there is now.
        socket.Notify("event.session.state", new { session_id = "sess_default", state = "CLOSED" });
        socket.Notify("event.run.log", new { session_id = "sess_default", source = "task", message = "关闭后" });
        await Until(() => link.Snapshot().Log.Last() == "关闭后", "the close was read");
        socket.Sessions = """[{"session_id":"sess_default","name":"default","profile":"default","state":"CLOSED"},{"session_id":"sess_new","name":"default","profile":"default","state":"IDLE"}]""";
        await link.RunAsync(WhimboxLink.OneDragon);
        Require(socket.Methods.Count(method => method == "session.list") == 2 &&
            socket.Sent.Last().GetProperty("params").GetProperty("session_id").GetString() == "sess_new", "the run goes to the session that exists now");
    }

    private static async Task WhimboxEndBeforeAnswer()
    {
        var socket = new FakeSocket { EndBeforeAnswer = true };
        await using var link = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(socket));
        Require(await link.ConnectAsync(), "connected");
        await link.RunAsync(WhimboxLink.OneDragon);
        Require(link.Snapshot().Run is null && link.Snapshot().Log.Last() == "任务出错：找不到游戏窗口", "the task that already failed is not left as running");
        socket.EndBeforeAnswer = false;
        await link.RunAsync(WhimboxLink.OneDragon);
        Require(link.Snapshot().Run is { TaskId: "task_2" }, "and the next run is followed as usual");
    }

    private static async Task WhimboxOffline()
    {
        await using var absent = new WhimboxLink(_ => throw new WebSocketException("refused"));
        Require(!await absent.ConnectAsync() && !absent.Snapshot().Connected, "no backend is not an error");

        var socket = new FakeSocket();
        await using var link = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(socket));
        Require(await link.ConnectAsync(), "connected");
        await link.RunAsync(WhimboxLink.OneDragon);
        socket.Close();
        await Until(() => !link.Snapshot().Connected && socket.Disposed, "a closed backend is noticed and its socket released");
        Require(link.Snapshot() is { Run: null, SessionBusy: false } && link.Snapshot().Tools.Count == 0, "nothing stale is shown");
        await Refuses<AutomationException>(() => link.StopAsync("task_1"), "stopping after the backend left");

        // A backend that keeps the connection but stops answering is not shown as connected for ever.
        var quiet = new FakeSocket();
        await using var stalled = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(quiet), TimeSpan.FromMilliseconds(150));
        Require(await stalled.ConnectAsync(), "connected while it answers");
        quiet.Silent = true;
        await Refuses<AutomationException>(() => stalled.RunAsync(WhimboxLink.OneDragon), "a request left unanswered");
        await Until(() => !stalled.Snapshot().Connected && quiet.Disposed, "the silent backend is let go");

        // A message that cannot be read ends the connection instead of the application.
        var garbled = new FakeSocket();
        await using var broken = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(garbled));
        Require(await broken.ConnectAsync(), "connected");
        garbled.Raw("""{"jsonrpc":"2.0","method":"event.run.log","params":{"session_id":"sess_default","message":"\ud800"}}""");
        await Until(() => !broken.Snapshot().Connected && garbled.Disposed, "an unreadable message closes the connection");

        var silent = new FakeSocket { Silent = true };
        await using var stuck = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(silent));
        using var patience = new CancellationTokenSource();
        var connecting = stuck.ConnectAsync(patience.Token);
        await Until(() => silent.Methods.Contains("health"), "the first request is waiting");
        patience.Cancel();
        await Refuses<OperationCanceledException>(() => connecting, "a connect the caller gave up");
        Require(!stuck.Snapshot().Connected, "nothing is left connected");
        await Until(() => silent.Disposed, "its socket is released");
    }

    private static async Task WhimboxHandshakeRaces()
    {
        // The backend answers the last question and leaves at once. Whichever side notices first, the link
        // ends up offline and can connect again.
        for (var round = 0; round < 20; round++)
        {
            var sockets = new Queue<FakeSocket>([new FakeSocket { CloseAfter = "session.list" }, new FakeSocket()]);
            await using var link = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(sockets.Dequeue()));
            await link.ConnectAsync();
            await Until(() => !link.Snapshot().Connected, "a backend that left during the handshake is not shown as connected");
            Require(await link.ConnectAsync() && link.Snapshot().Connected, "and the next attempt connects");
        }

        // Released while the handshake is still waiting for an answer: the late answer must not revive it.
        var held = new FakeSocket { Hold = new TaskCompletionSource() };
        var released = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(held));
        var connecting = released.ConnectAsync();
        await Until(() => held.Methods.Contains("health"), "the handshake is under way");
        await released.DisposeAsync();
        held.Hold.SetResult();
        Require(!await connecting && !released.Snapshot().Connected, "a released link stays released");
        await Until(() => held.Disposed, "and gives its socket back");
        Require(!await released.ConnectAsync(), "it does not connect again either");

        // An answer that cannot be read during the handshake leaves the link able to try again.
        var sequence = new Queue<FakeSocket>([new FakeSocket { BadAnswerTo = "plugin.list" }, new FakeSocket()]);
        await using var retried = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(sequence.Dequeue()));
        Require(!await retried.ConnectAsync(), "a handshake that cannot be read fails");
        Require(await retried.ConnectAsync(), "the next one is not locked out");
    }

    private static async Task WhimboxHandshakeNews()
    {
        // The session's task ends right after the backend answered that the session was busy, while the
        // link is still joining. Nothing later says the session is free again, so that word must be kept.
        for (var round = 0; round < 20; round++)
        {
            var socket = new FakeSocket
            {
                Sessions = """[{"session_id":"sess_default","name":"default","profile":"default","state":"RUNNING"}]""",
                AnnounceAfter = ("session.list", "event.session.state", new { session_id = "sess_default", state = "IDLE" }),
            };
            await using var link = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(socket));
            Require(await link.ConnectAsync(), "connected");
            await Until(() => !link.Snapshot().SessionBusy, "a session that became free during the handshake is shown as free");
            await link.RunAsync(WhimboxLink.OneDragon);
            Require(link.Snapshot().Run is { TaskId: "task_1" }, "and a run can be started in it");
        }

        // A run that was already going when the link joined is shown from the lines announced meanwhile.
        var busy = new FakeSocket
        {
            Sessions = """[{"session_id":"sess_default","name":"default","profile":"default","state":"RUNNING"}]""",
            AnnounceAfter = ("plugin.list", "event.run.status", new { session_id = "sess_default", task_id = "task_7", source = "task", phase = "running", tool_id = "nikki.dig" }),
        };
        await using var joined = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(busy));
        Require(await joined.ConnectAsync(), "connected to a busy backend");
        Require(joined.Snapshot() is { SessionBusy: true, Run: { TaskId: "task_7", ToolId: "nikki.dig" } }, "the run announced during the handshake is followed");

        // What a failed handshake heard is not carried into the next one.
        var sockets = new Queue<FakeSocket>([
            new FakeSocket { BadAnswerTo = "session.list", AnnounceAfter = ("plugin.list", "event.session.state", new { session_id = "sess_default", state = "RUNNING" }) },
            new FakeSocket()]);
        await using var retried = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(sockets.Dequeue()));
        Require(!await retried.ConnectAsync(), "the first handshake fails");
        Require(await retried.ConnectAsync() && retried.Snapshot() is { SessionBusy: false, Run: null }, "the second starts clean");
    }

    private static async Task WhimboxLookupNews()
    {
        // The link joined before the Whimbox program had made its session, so a run first asks which session
        // there is. The session's task ends while that answer is being prepared: the answer still says busy,
        // and the word that the session is free, sent ahead of it, is the only one there will be.
        var socket = new FakeSocket { Sessions = "[]" };
        await using var link = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(socket));
        Require(await link.ConnectAsync(), "connected before there is a session");
        socket.Sessions = """[{"session_id":"sess_default","name":"default","profile":"default","state":"RUNNING"}]""";
        socket.AnnounceBefore = ("session.list", "event.session.state", new { session_id = "sess_default", state = "IDLE" });
        await link.RunAsync(WhimboxLink.OneDragon);
        Require(link.Snapshot() is { SessionBusy: false, Run: { TaskId: "task_1" } }, "a session that became free while it was looked up is used");

        // A session that closed in that time is not used, and the next run asks again.
        var closing = new FakeSocket { Sessions = "[]" };
        await using var second = new WhimboxLink(_ => Task.FromResult<IRpcSocket>(closing));
        Require(await second.ConnectAsync(), "connected");
        closing.Sessions = """[{"session_id":"sess_default","name":"default","profile":"default","state":"IDLE"}]""";
        closing.AnnounceBefore = ("session.list", "event.session.state", new { session_id = "sess_default", state = "CLOSED" });
        await Refuses<AutomationException>(() => second.RunAsync(WhimboxLink.OneDragon), "a session that closed while it was looked up");
        Require(closing.Methods.All(method => method != "task.run"), "nothing is started in it");
        closing.Sessions = """[{"session_id":"sess_new","name":"default","profile":"default","state":"IDLE"}]""";
        closing.AnnounceBefore = null;
        await second.RunAsync(WhimboxLink.OneDragon);
        Require(closing.Sent.Last().GetProperty("params").GetProperty("session_id").GetString() == "sess_new", "the next run goes to the session that exists now");
    }

    private static Task PageRules()
    {
        var ready = new AutomationToolState(AutomationToolStatus.Ready, @"D:\Tools\MaaNikki\MaaNikki.exe", "0.9.52");
        var snapshot = new MaaNikkiSnapshot("0.9.52", [new("日常任务", 3, 5, true), new("小号", 1, 1, false)], true, 12701, null);
        var tools = new WhimboxTool[] { new(WhimboxLink.OneDragon, "一条龙", "", false), new("nikki.run_macro", "运行宏", "", true) };
        var idle = new AutomationPage.Inputs(new AutomationDocument(), false, false, null, AutomationToolState.NotLinked, null, null, false,
            AutomationToolState.NotLinked, WhimboxSnapshot.Offline, false);
        bool Can(AutomationPage.Inputs inputs, string action, AutomationTool? tool = null) => AutomationPage.Allowed(action, tool, inputs);

        Require(Can(idle, "acknowledge") && Can(idle, "poll"), "before the notice: accept or look");
        foreach (var action in AutomationPage.Actions.Except(["acknowledge", "poll"]))
            Require(!Can(idle, action, AutomationTool.MaaNikki) && !Can(idle, action, AutomationTool.Whimbox), "before the notice: " + action);

        var enabling = idle with { Document = new() { AcknowledgedAtUtc = DateTimeOffset.UtcNow } };
        Require(Can(enabling, "reset") && Can(enabling, "poll") && !Can(enabling, "acknowledge") &&
            !Can(enabling, "link", AutomationTool.MaaNikki) && !Can(enabling, "get", AutomationTool.Whimbox), "until the first look is back, only disabling");

        var on = enabling with { Loaded = true };
        Require(Can(on, "reset") && Can(on, "link", AutomationTool.MaaNikki) && Can(on, "get", AutomationTool.Whimbox), "enabled, nothing linked");
        Require(!Can(on, "link") && !Can(on, "open", AutomationTool.MaaNikki) && !Can(on, "run") && !Can(on, "unlink", AutomationTool.Whimbox), "nothing to act on yet");

        var linked = on with { MaaNikki = ready, Snapshot = snapshot };
        Require(Can(linked, "run") && Can(linked, "open", AutomationTool.MaaNikki) && Can(linked, "select") && !Can(linked, "console"), "linked and stopped");
        Require(linked.Instance == "日常任务", "the first runnable task list is offered");
        Require((linked with { Document = linked.Document with { MaaNikkiInstance = "小号" } }).Instance == "日常任务", "a remembered list that cannot run is replaced");
        Require(!Can(linked with { Snapshot = snapshot with { Instances = [new("小号", 1, 1, false)] } }, "run"), "no runnable task list, no run");

        var running = linked with { Web = new(12701), MaaNikkiProcess = true };
        Require(!Can(running, "run") && !Can(running, "open", AutomationTool.MaaNikki) && Can(running, "console"), "a running MaaNikki is shown, never started twice");
        var noWeb = linked with { MaaNikkiProcess = true };
        Require(!Can(noWeb, "run") && !Can(noWeb, "open", AutomationTool.MaaNikki) && !Can(noWeb, "console"), "running without a port of its own");

        var changed = on with { MaaNikki = ready with { Status = AutomationToolStatus.Changed } };
        Require(Can(changed, "confirm", AutomationTool.MaaNikki) && !Can(changed, "run") && !Can(changed, "open", AutomationTool.MaaNikki) &&
            Can(changed, "unlink", AutomationTool.MaaNikki) && !Can(changed, "confirm", AutomationTool.Whimbox), "a changed program only waits for its confirmation");

        var whimbox = on with { Whimbox = ready, Link = new(true, tools, null, false, []) };
        Require(Can(whimbox, "whimbox-run") && !Can(whimbox, "whimbox-stop") && Can(whimbox, "open", AutomationTool.Whimbox), "Whimbox idle");
        var busy = whimbox with { Link = whimbox.Link with { Run = new("task_1", WhimboxLink.OneDragon, "running") } };
        Require(!Can(busy, "whimbox-run") && Can(busy, "whimbox-stop"), "Whimbox running");
        Require(!Can(whimbox with { Link = whimbox.Link with { SessionBusy = true } }, "whimbox-run"), "Whimbox busy with its own run");
        Require(!Can(on with { Whimbox = ready }, "whimbox-run"), "Whimbox not connected");

        var working = linked with { Busy = true };
        Require(Can(working, "poll") && AutomationPage.Actions.Except(["poll"]).All(action => !Can(working, action, AutomationTool.MaaNikki)), "one operation at a time");
        return Task.CompletedTask;
    }

    private static Task PageStateSerializes()
    {
        var off = JsonSerializer.SerializeToElement(AutomationPage.State(new(new AutomationDocument(), false, false, null,
            AutomationToolState.NotLinked, null, null, false, AutomationToolState.NotLinked, WhimboxSnapshot.Offline, false)));
        Require(!off.GetProperty("acknowledged").GetBoolean() && !off.GetProperty("loading").GetBoolean() &&
            off.GetProperty("maaNikki").ValueKind == JsonValueKind.Null && off.GetProperty("whimbox").ValueKind == JsonValueKind.Null, "nothing about the tools before the notice");

        var ready = new AutomationToolState(AutomationToolStatus.Ready, @"D:\Tools\MaaNikki\MaaNikki.exe", "0.9.40");
        var inputs = new AutomationPage.Inputs(
            new AutomationDocument { AcknowledgedAtUtc = DateTimeOffset.UtcNow, MaaNikkiInstance = "日常任务", MaaNikkiQuitAfterRun = true },
            true, false, "已请求打开 MaaNikki。", ready,
            new MaaNikkiSnapshot("0.9.52", [new("日常任务", 3, 5, true), new("小号", 0, 0, false)], true, 12701, null),
            new MaaNikkiWebEndpoint(12702), true,
            ready with { ExecutablePath = @"C:\Program Files\whimbox_app\whimbox_app.exe", Version = "3.3.3" },
            new(true, [new(WhimboxLink.OneDragon, "一条龙", "一键完成日常", false), new("nikki.run_macro", "运行宏", "", true)],
                new("task_1", WhimboxLink.OneDragon, "stopping"), true, ["开始"]), true);

        var first = JsonSerializer.SerializeToElement(AutomationPage.State(inputs with { Loaded = false }));
        Require(first.GetProperty("acknowledged").GetBoolean() && first.GetProperty("loading").GetBoolean() &&
            first.GetProperty("maaNikki").ValueKind == JsonValueKind.Null && first.GetProperty("whimbox").ValueKind == JsonValueKind.Null,
            "no card is drawn from a look that has not come back yet");

        var state = JsonSerializer.SerializeToElement(AutomationPage.State(inputs));
        var maa = state.GetProperty("maaNikki");
        Require(!state.GetProperty("loading").GetBoolean() && maa.GetProperty("status").GetString() == "已关联 · v0.9.52", "the version MaaNikki reports now, not the one at linking");
        Require(maa.GetProperty("activity").GetString() == "运行中 · 本机端口 12702" && maa.GetProperty("canConsole").GetBoolean() &&
            !maa.GetProperty("canRun").GetBoolean() && maa.GetProperty("running").GetBoolean(), "running state");
        Require(maa.GetProperty("instance").GetString() == "日常任务" && maa.GetProperty("quitAfterRun").GetBoolean() &&
            maa.GetProperty("instances").GetArrayLength() == 2 && !maa.GetProperty("instances")[1].GetProperty("runnable").GetBoolean(), "task lists");
        var whimbox = state.GetProperty("whimbox");
        Require(whimbox.GetProperty("status").GetString() == "已关联 · v3.3.3" && whimbox.GetProperty("activity").GetString() == "正在执行：一条龙（正在停止）", "Whimbox status");
        Require(whimbox.GetProperty("tools").GetArrayLength() == 1 && whimbox.GetProperty("oneDragon").GetBoolean() &&
            whimbox.GetProperty("canStop").GetBoolean() && !whimbox.GetProperty("canRun").GetBoolean() &&
            whimbox.GetProperty("task").GetString() == "task_1" && whimbox.GetProperty("log")[0].GetString() == "开始",
            "only tools that run without input are offered, and the stop button knows its task");
        Require(state.GetProperty("message").GetString() == "已请求打开 MaaNikki。", "the last result is shown");
        return Task.CompletedTask;
    }

    private static Task RouteAndOptionalTab()
    {
        Require(PageRoutes.NavigationTag(AutomationPage.Route) == "automation", "the route has a shell destination");
        using var navigate = JsonDocument.Parse("""{"action":"navigate","to":"automation","page":"settings"}""");
        Require(PageRoutes.NavigationDestination(navigate.RootElement, "settings", true) == "automation", "the settings row can go there");
        var adapter = new PageAdapter(AutomationPage.Route, AutomationPage.Actions, () => new { acknowledged = true }, (_, _) => Task.CompletedTask);
        Require(PageRoutes.Allows("automation", "automation", adapter, "whimbox-stop") && !PageRoutes.Allows("automation", "automation", adapter, "delete"), "only listed actions");
        JsonElement Posted(string[]? optional)
        {
            string? json = null;
            adapter.PostState("automation", "cinema", "dark", value => json = value, reason => throw new Exception(reason), optional);
            return JsonDocument.Parse(json!).RootElement;
        }
        Require(Posted(null).GetProperty("optional").GetArrayLength() == 0, "no optional tab unless the shell lists one");
        Require(Posted(["automation"]).GetProperty("optional")[0].GetString() == "automation", "the shell's optional tabs reach the page");
        return Task.CompletedTask;
    }

    private static void Require(bool condition, string because)
    {
        if (!condition) throw new Exception(because);
    }

    private static async Task Refuses<TException>(Func<Task> action, string what) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException)
        {
            return;
        }
        throw new Exception("accepted " + what);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var waited = 0; waited < 5000; waited += 10)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new Exception("timed out waiting: " + what);
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture() => Root = Directory.CreateTempSubdirectory("NikkiwardAutomation").FullName;

        public string Root { get; }

        public string Folder(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;

        /// <summary>The smallest folder that passes for an unpacked MaaNikki.</summary>
        public string MaaNikki()
        {
            var folder = Folder("MaaNikki");
            File.WriteAllText(Path.Combine(folder, "interface.json"), """{"interface_version":2,"name":"MaaNikki","version":"0.9.52"}""");
            var path = Path.Combine(folder, "MaaNikki.exe");
            File.WriteAllText(path, "not a real program");
            return path;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Answers the way the Whimbox backend does for the handful of methods Nikkiward uses.</summary>
    private sealed class FakeSocket : IRpcSocket
    {
        private readonly Channel<string?> _inbox = Channel.CreateUnbounded<string?>();
        private readonly List<JsonElement> _sent = [];
        private int _tasks;

        public string Sessions { get; set; } = """[{"session_id":"sess_other","name":"chat","profile":"default","state":"IDLE"},{"session_id":"sess_default","name":"default","profile":"default","state":"IDLE"}]""";

        public string? FailRun { get; set; }

        /// <summary>Requests are taken and never answered.</summary>
        public bool Silent { get; set; }

        /// <summary>The task announces its start and its failure before the request that started it is answered.</summary>
        public bool EndBeforeAnswer { get; set; }

        /// <summary>The connection closes right after this method was answered.</summary>
        public string? CloseAfter { get; init; }

        /// <summary>This method is answered with text that is not JSON.</summary>
        public string? BadAnswerTo { get; init; }

        /// <summary>Answers wait until this completes.</summary>
        public TaskCompletionSource? Hold { get; init; }

        /// <summary>Right behind the answer to this method, the backend announces this.</summary>
        public (string Method, string Event, object Parameters)? AnnounceAfter { get; init; }

        /// <summary>Just ahead of the answer to this method, the backend announces this.</summary>
        public (string Method, string Event, object Parameters)? AnnounceBefore { get; set; }

        public bool Disposed { get; private set; }

        public JsonElement[] Sent
        {
            get { lock (_sent) return [.. _sent]; }
        }

        public string[] Methods => [.. Sent.Select(message => message.GetProperty("method").GetString()!)];

        public Task SendAsync(string text, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(text);
            var message = document.RootElement.Clone();
            lock (_sent) _sent.Add(message);
            if (Silent) return Task.CompletedTask;
            var id = message.GetProperty("id").GetInt64();
            var method = message.GetProperty("method").GetString()!;
            if (method == BadAnswerTo)
            {
                Answer("{ this is not json");
                return Task.CompletedTask;
            }

            if (method == "task.run" && FailRun is { } reason)
            {
                Answer(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id, error = new { code = -32602, message = "Invalid params", data = new { detail = reason } },
                }));
                return Task.CompletedTask;
            }

            var task = method == "task.run" ? "task_" + Interlocked.Increment(ref _tasks) : null;
            if (task is not null && EndBeforeAnswer)
            {
                Notify("event.run.status", new { session_id = "sess_default", task_id = task, source = "task", phase = "started", tool_id = "nikki.all_in_one" });
                Notify("event.run.status", new { session_id = "sess_default", task_id = task, source = "task", phase = "error", error = "找不到游戏窗口" });
            }

            var result = method switch
            {
                "health" => """{"status":"ok"}""",
                "plugin.list" => """
                    {"version":1,"plugins":[
                      {"id":"game_nikki","name":"无限暖暖","tools":[
                        {"id":"nikki.all_in_one","name":"一条龙","description":"一键完成所有日常任务","input_schema":{"type":"object","properties":{}}},
                        {"id":"nikki.dig","name":"美鸭梨挖掘","input_schema":{"type":"object","properties":{},"required":[]}},
                        {"id":"nikki.run_macro","name":"运行宏","input_schema":{"type":"object","properties":{"macro_name":{"type":"string"}},"required":["macro_name"]}},
                        {"id":"nikki.dig","name":"重复的条目"},
                        {"name":"没有编号"}]},
                      {"id":"broken","error":"TOOL_FUNCS not found"}]}
                    """,
                "session.list" => Sessions,
                "task.run" => $$"""{"task_id":"{{task}}"}""",
                "task.stop" => """{"ok":true}""",
                _ => "null",
            };
            if (AnnounceBefore is { } early && early.Method == method) Notify(early.Event, early.Parameters);
            Answer($$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""");
            if (AnnounceAfter is { } news && news.Method == method) Notify(news.Event, news.Parameters);
            if (method == CloseAfter) Close();
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            while (await _inbox.Reader.WaitToReadAsync(cancellationToken))
                if (_inbox.Reader.TryRead(out var text)) return text;
            return null;
        }

        public void Notify(string method, object parameters) =>
            Raw(JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters }));

        public void Raw(string text) => _inbox.Writer.TryWrite(text);

        public void Close() => _inbox.Writer.TryWrite(null);

        private void Answer(string text)
        {
            if (Hold is null) Raw(text);
            else Hold.Task.ContinueWith(_ => Raw(text), TaskScheduler.Default);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _inbox.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
