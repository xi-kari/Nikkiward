using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Nikkiward.Features.Shell;
using Nikkiward.Services;

namespace Nikkiward.Features.Automation;

/// <summary>
/// A browser frame for the interface MaaNikki serves on this computer. The page inside belongs to
/// MaaNikki: it gets its own WebView2 profile, no bridge into Nikkiward and no device permissions,
/// and it is only loaded from the address it was opened on while the linked program listens there.
/// </summary>
public sealed partial class AutomationConsolePage : Page
{
    private const string WebView2FolderName = "AutomationWebView2";
    private TaskCompletionSource? _closed;
    private Uri? _home;
    private Func<bool>? _served;

    public AutomationConsolePage()
    {
        InitializeComponent();
        NativeSkin.Bind(this);
        Unloaded += (_, _) =>
        {
            _closed?.TrySetResult();
            // Only once the page is off screen: closed while still shown, the browser leaves a dark hole for a frame.
            ConsoleWebView.Close();
        };
    }

    /// <param name="address">The loopback address of the running MaaNikki.</param>
    /// <param name="served">Whether the linked program is the one listening there right now.</param>
    internal async Task ShowAsync(Uri address, Func<bool> served)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closed = closed;
        _home = address;
        _served = served;
        try
        {
            StatusText.Text = "正在连接 MaaNikki…";
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null,
                Path.Combine(ApplicationDataPaths.Root, WebView2FolderName), new CoreWebView2EnvironmentOptions());
            if (closed.Task.IsCompleted) return;
            await ConsoleWebView.EnsureCoreWebView2Async(environment);
            if (closed.Task.IsCompleted) return;
            var core = ConsoleWebView.CoreWebView2;
            ConsoleWebView.DefaultBackgroundColor = WebViewDefaults.Background;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.NavigationStarting += (_, e) =>
            {
                if (e.Uri == "about:blank") return;
                if (!Inside(e.Uri))
                {
                    e.Cancel = true;
                    if (e.IsUserInitiated) OpenExternally(e.Uri);
                }
                else if (_served?.Invoke() != true)
                {
                    e.Cancel = true;
                    StatusText.Text = "MaaNikki 已经不在这个地址上了。请返回自动化页面。";
                }
            };
            core.FrameNavigationStarting += (_, e) => e.Cancel = e.Uri != "about:blank" && !Inside(e.Uri);
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (e.IsUserInitiated) OpenExternally(e.Uri);
            };
            core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
            core.PermissionRequested += (_, e) =>
            {
                e.State = CoreWebView2PermissionState.Deny;
                e.SavesInProfile = false;
            };
            core.NavigationCompleted += (_, e) =>
            {
                // A navigation this page refused ends as "cancelled"; whatever was shown before is still there.
                if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
                StatusText.Text = e.IsSuccess
                    ? "这是 MaaNikki 自己的界面，由本机正在运行的 MaaNikki 提供"
                    : "连不上 MaaNikki（它可能已经退出）。可以刷新，或返回自动化页面。";
            };
            core.ProcessFailed += (_, e) => DispatcherQueue.TryEnqueue(() =>
                StatusText.Text = $"内嵌界面运行异常（{e.ProcessFailedKind}），请刷新。");
            core.Navigate(address.AbsoluteUri);
            ConsoleWebView.Visibility = Visibility.Visible;
            await closed.Task;
        }
        finally
        {
            _closed = null;
            _served = null;
        }
    }

    private bool Inside(string uri) => _home is { } home && Uri.TryCreate(uri, UriKind.Absolute, out var target) &&
        target.Scheme == home.Scheme && target.Host == home.Host && target.Port == home.Port;

    // Links the user follows out of MaaNikki's interface (its manual, release notes) belong in their own browser.
    private static void OpenExternally(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var target) && target.Scheme is "http" or "https")
            _ = Windows.System.Launcher.LaunchUriAsync(target);
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e) => _closed?.TrySetResult();

    private void OnReloadClicked(object sender, RoutedEventArgs e)
    {
        if (ConsoleWebView.CoreWebView2 is { } core && _home is { } home) core.Navigate(home.AbsoluteUri);
    }

    private void OnExternalClicked(object sender, RoutedEventArgs e)
    {
        if (_home is { } home) _ = Windows.System.Launcher.LaunchUriAsync(home);
    }
}
