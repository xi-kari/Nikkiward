using System.Text.Json;
using Nikkiward.Features.Automation;
using Nikkiward.Features.Pages;
using Nikkiward.Features.Shell;
using Windows.Storage.Pickers;

namespace Nikkiward;

public sealed partial class MainPage
{
    private AutomationToolRegistry? _automationRegistry;
    private AutomationDocument? _automationDocument;
    private WhimboxLink? _whimbox;
    private AutomationToolState _maaNikkiTool = AutomationToolState.NotLinked, _whimboxTool = AutomationToolState.NotLinked;
    private MaaNikkiSnapshot? _maaNikkiSnapshot;
    private MaaNikkiWebEndpoint? _maaNikkiWeb;
    private bool _maaNikkiProcess, _whimboxProcess, _automationBusy, _automationLoaded;
    private string? _automationMessage;
    private int _automationRefreshing, _automationRefreshQueued, _whimboxRefreshQueued;

    private AutomationToolRegistry AutomationRegistry => _automationRegistry ??= new();

    private AutomationDocument AutomationDocument => _automationDocument ??= AutomationRegistry.Load();

    /// <summary>
    /// Destinations the top navigation shows only once the user has asked for them. Automation drives the
    /// game through third-party programs, so its tab stays out of the way until its notice was accepted.
    /// </summary>
    internal string[] OptionalDestinations
    {
        get
        {
            try
            {
                return AutomationDocument.Acknowledged ? [AutomationPage.Route] : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return [];
            }
        }
    }

    private PageAdapter AutomationPageAdapter() => new(AutomationPage.Route, AutomationPage.Actions,
        () => AutomationPage.State(AutomationInputs()), HandleAutomationActionAsync);

    private AutomationPage.Inputs AutomationInputs() => new(AutomationDocument, _automationLoaded, _automationBusy,
        _automationMessage, _maaNikkiTool, _maaNikkiSnapshot, _maaNikkiWeb, _maaNikkiProcess, _whimboxTool,
        _whimbox?.Snapshot() ?? WhimboxSnapshot.Offline, _whimboxProcess);

    private async Task HandleAutomationActionAsync(string action, JsonElement message)
    {
        var token = _lifetimeCancellation?.Token ?? CancellationToken.None;
        if (action == "poll")
        {
            await RefreshAutomationAsync(token);
            return;
        }

        AutomationTool? tool = message.TryGetProperty("tool", out var name) && name.ValueKind == JsonValueKind.String
            ? AutomationToolRules.Parse(name.GetString()!) : null;
        // A click can arrive after the state it was drawn from went stale; it is dropped, and the redraw shows why.
        if (!AutomationPage.Allowed(action, tool, AutomationInputs()))
        {
            await RefreshAutomationAsync(token, force: true);
            return;
        }

        if (action == "console")
        {
            _ = OpenAutomationConsoleAsync();
            return;
        }

        _automationBusy = true;
        _automationMessage = null;
        try
        {
            CurrentWebPage?.Refresh();
            await ExecuteAutomationAsync(action, tool, message, token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _automationMessage = ex.Message;
            if (ex is not (AutomationException or IOException or UnauthorizedAccessException or InvalidDataException))
                ViewModel.ReportUiError($"自动化操作失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _automationBusy = false;
        }

        await RefreshAutomationAsync(token, force: true);
    }

    private async Task ExecuteAutomationAsync(string action, AutomationTool? tool, JsonElement message, CancellationToken token)
    {
        var document = AutomationDocument;
        switch (action)
        {
            case "acknowledge":
                _automationLoaded = false;
                _automationDocument = await AutomationRegistry.AcknowledgeAsync(token);
                break;
            case "reset":
                if (!await ConfirmWebSettingsAsync("停用自动化？",
                        "将解除 MaaNikki 和奇想盒的关联，并收起自动化入口。两个工具本身和它们的配置都不会改动。", "停用")) break;
                await AutomationRegistry.ResetAsync(token);
                _automationDocument = new();
                await ReleaseWhimboxAsync();
                break;
            case "get":
                await OpenSettingsLinkAsync(AutomationToolRules.Homepage(tool!.Value));
                break;
            case "link":
                if (await PickAutomationExecutableAsync() is { } picked)
                    _automationDocument = await AutomationRegistry.RegisterAsync(tool!.Value, picked, token);
                break;
            case "confirm":
                _automationDocument = await AutomationRegistry.RegisterAsync(
                    tool!.Value, document.Registration(tool.Value)!.ExecutablePath, token);
                break;
            case "unlink":
                _automationDocument = await AutomationRegistry.UnregisterAsync(tool!.Value, token);
                break;
            case "open":
                await StartAutomationToolAsync(tool!.Value, [], token);
                break;
            case "select":
                var instance = SettingsValues.Field(message, "value");
                if (_maaNikkiSnapshot?.CanRun(instance) != true) throw new AutomationException("这套配置已经不在 MaaNikki 里了。");
                _automationDocument = await AutomationRegistry.SaveMaaNikkiChoiceAsync(instance, document.MaaNikkiQuitAfterRun, token);
                break;
            case "quit":
                _automationDocument = await AutomationRegistry.SaveMaaNikkiChoiceAsync(
                    document.MaaNikkiInstance, SettingsValues.Toggle(SettingsValues.Field(message, "value")), token);
                break;
            case "run":
                // The page says which task list it showed; MaaNikki's file is read again so that list is run or nothing is.
                var chosen = SettingsValues.Field(message, "value");
                var folder = _maaNikkiTool.Directory!;
                if (!(await Task.Run(() => MaaNikkiInstall.Read(folder), token)).CanRun(chosen))
                    throw new AutomationException("这套配置已经不在 MaaNikki 里了。");
                _automationDocument = await AutomationRegistry.SaveMaaNikkiChoiceAsync(chosen, document.MaaNikkiQuitAfterRun, token);
                await StartAutomationToolAsync(AutomationTool.MaaNikki,
                    MaaNikkiInstall.RunArguments(chosen, document.MaaNikkiQuitAfterRun), token);
                break;
            case "whimbox-run":
                await WhimboxLinkInstance().RunAsync(SettingsValues.Field(message, "id"), token);
                break;
            case "whimbox-stop":
                await WhimboxLinkInstance().StopAsync(SettingsValues.Field(message, "id"), token);
                break;
        }
    }

    private async Task StartAutomationToolAsync(AutomationTool tool, IReadOnlyList<string> arguments, CancellationToken token)
    {
        var state = await AutomationRegistry.VerifyForLaunchAsync(AutomationDocument, tool, token);
        if (!state.IsReady)
            throw new AutomationException(state.Status == AutomationToolStatus.Changed
                ? "程序文件有变化，请先确认再启动。" : "程序不在原处，请重新关联。");
        // Checked again here: the page's last look can be a few seconds old.
        if (tool == AutomationTool.MaaNikki && await Task.Run(() => AutomationLauncher.IsRunning(tool), token))
            throw new AutomationException("MaaNikki 已经在运行。请在它的界面里开始任务。");
        // The Windows permission prompt blocks the call until it is answered, so it runs off the UI thread.
        var started = await Task.Run(() => AutomationLauncher.Start(state.ExecutablePath!, arguments), token);
        _automationMessage = tool == AutomationTool.MaaNikki
            ? !started ? "没有启动 MaaNikki：权限请求被取消。"
                : arguments.Count > 0 ? "已请求 MaaNikki 按所选配置执行。" : "已请求打开 MaaNikki。"
            : started ? "已请求打开奇想盒。" : "没有启动奇想盒：权限请求被取消。";
    }

    private static async Task<string?> PickAutomationExecutableAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder, ViewMode = PickerViewMode.List };
        picker.FileTypeFilter.Add(".exe");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        return (await picker.PickSingleFileAsync())?.Path is { Length: > 0 } path ? path : null;
    }

    private WhimboxLink WhimboxLinkInstance()
    {
        if (_whimbox is { } existing) return existing;
        var link = new WhimboxLink();
        link.Changed += OnWhimboxChanged;
        return _whimbox = link;
    }

    private async Task ReleaseWhimboxAsync()
    {
        if (_whimbox is not { } link) return;
        _whimbox = null;
        link.Changed -= OnWhimboxChanged;
        await link.DisposeAsync();
    }

    private void ReleaseAutomation() => _ = ReleaseWhimboxAsync();

    // Run logs can arrive in bursts from a background thread; one redraw per dispatcher pass is enough.
    private void OnWhimboxChanged()
    {
        if (Interlocked.Exchange(ref _whimboxRefreshQueued, 1) == 1) return;
        if (DispatcherQueue?.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _whimboxRefreshQueued, 0);
                if (CurrentWebPage is { CurrentPage: AutomationPage.Route } page) page.Refresh();
            }) != true)
            Interlocked.Exchange(ref _whimboxRefreshQueued, 0);
    }

    /// <summary>
    /// Looks at both tools again: is the linked file still the one confirmed, what does MaaNikki's own
    /// configuration list, and is either program running. One pass at a time; a forced request made
    /// meanwhile, or a record that changed under a pass, is answered by one more.
    /// </summary>
    private async Task RefreshAutomationAsync(CancellationToken token, bool force = false)
    {
        if (Interlocked.Exchange(ref _automationRefreshing, 1) == 1)
        {
            if (force) Interlocked.Exchange(ref _automationRefreshQueued, 1);
            return;
        }

        try
        {
            AutomationDocument document;
            do
            {
                Interlocked.Exchange(ref _automationRefreshQueued, 0);
                document = AutomationDocument;
                var maa = AutomationToolState.NotLinked;
                var whimbox = AutomationToolState.NotLinked;
                MaaNikkiSnapshot? snapshot = null;
                MaaNikkiWebEndpoint? web = null;
                bool maaProcess = false, whimboxProcess = false;
                if (document.Acknowledged)
                {
                    maa = await AutomationRegistry.InspectAsync(document, AutomationTool.MaaNikki, token);
                    whimbox = await AutomationRegistry.InspectAsync(document, AutomationTool.Whimbox, token);
                    if (maa.IsReady)
                    {
                        var registration = document.MaaNikki!;
                        (snapshot, maaProcess, web) = await Task.Run(() => LookAtMaaNikki(registration), token);
                    }

                    if (whimbox.IsReady)
                        whimboxProcess = await Task.Run(() => AutomationLauncher.IsRunning(AutomationTool.Whimbox), token);
                }

                // A connection belongs to the program it was opened for. Its port is only tried while that
                // program's process exists, so nothing else that happens to use the port is contacted.
                if (!whimbox.IsReady) await ReleaseWhimboxAsync();
                else if (whimboxProcess) await WhimboxLinkInstance().ConnectAsync(token);

                (_maaNikkiTool, _whimboxTool, _maaNikkiSnapshot, _maaNikkiWeb, _maaNikkiProcess, _whimboxProcess) =
                    (maa, whimbox, snapshot, web, maaProcess, whimboxProcess);
                _automationLoaded = document.Acknowledged;
            }
            while (Interlocked.Exchange(ref _automationRefreshQueued, 0) == 1 || !ReferenceEquals(document, AutomationDocument));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // The page asks every few seconds from an event handler; nothing found there may take the application down.
            _automationMessage = "读取自动化工具状态失败：" + ex.Message;
            ViewModel.ReportUiError($"自动化状态读取失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _automationRefreshing, 0);
        }

        if (CurrentWebPage is { CurrentPage: AutomationPage.Route } page) page.Refresh();
    }

    private (MaaNikkiSnapshot Snapshot, bool Running, MaaNikkiWebEndpoint? Web) LookAtMaaNikki(AutomationToolRegistration registration)
    {
        var snapshot = MaaNikkiInstall.Read(Path.GetDirectoryName(registration.ExecutablePath)!);
        var running = AutomationLauncher.IsRunning(AutomationTool.MaaNikki);
        return (snapshot, running, running && snapshot.WebEnabled ? FindMaaNikkiWeb(registration, snapshot.WebPort) : null);
    }

    private MaaNikkiWebEndpoint? FindMaaNikkiWeb(AutomationToolRegistration registration, int firstPort) =>
        MaaNikkiProbe.Find(firstPort, process => MaaNikkiProbe.Owns(registration.ExecutablePath,
            path => AutomationRegistry.HasConfirmedContent(registration, path),
            LocalProcesses.ImagePath(process), LocalProcesses.Name(process)));

    /// <summary>
    /// Shows MaaNikki's own interface, served by the running MaaNikki on this computer, inside the window.
    /// Closing it returns to the automation page.
    /// </summary>
    private async Task OpenAutomationConsoleAsync()
    {
        if (_maaNikkiWeb is not { } endpoint || AutomationDocument.MaaNikki is not { } registration) return;
        try
        {
            ContentFrame.Navigate(typeof(AutomationConsolePage), null, AppearanceRuntimeValues.CreateNavigationTransitionInfo());
            var console = ContentFrame.Content as AutomationConsolePage
                ?? throw new InvalidOperationException("无法打开内嵌界面。");
            // Asked again before every page load: the port has to belong to the linked program at that moment.
            await console.ShowAsync(endpoint.Address, () => FindMaaNikkiWeb(registration, endpoint.Port)?.Port == endpoint.Port);
        }
        catch (Exception ex)
        {
            _automationMessage = "MaaNikki 的界面没能在这里打开：" + ex.Message;
            ViewModel.ReportUiError($"自动化内嵌界面打开失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (ContentFrame.Content is AutomationConsolePage) ShowWebPage(AutomationPage.Route);
        }
    }
}
