using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Nikkiward.Features.Background;
using Nikkiward.Models;
using Nikkiward.Services;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace Nikkiward;

public sealed partial class MainWindow : Window
{
    // The window keeps one size, close to Starward's (about 1185 x 669): 1200 x 675 view pixels of content.
    private const int DesignWidth = 1200;
    private const int DesignHeight = 675;

    private const double TitleBarStripHeight = 48;
    private const double CaptionButtonsWidth = 160;

    private InputNonClientPointerSource? _nonClientPointerSource;
    private readonly NativeWindowRuntime _nativeWindowRuntime;
    private MainPage? _mainPage;
    internal void NotifyReminder(string text) => _nativeWindowRuntime.NotifyReminder(text);

    private readonly WindowTray _tray;
    private bool _allowClose;
    private bool _exitPending;
    // Once the window has closed, AppWindow is gone. Work the page queued or was still awaiting
    // before that arrives afterwards all the same, most of all when the window closes during start-up.
    private bool _closed;
    private Task _placementSave = Task.CompletedTask;

    public event EventHandler<NativeWindowActivationChangedEventArgs>? ForegroundActivationChanged
    {
        add => _nativeWindowRuntime.ActivationChanged += value;
        remove => _nativeWindowRuntime.ActivationChanged -= value;
    }

    public bool IsForegroundActive => _nativeWindowRuntime.IsApplicationActive;

    public MainWindow()
    {
        InitializeComponent();

        Title = "Nikkiward";
        ExtendsContentIntoTitleBar = true;

        AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.IconShowOptions = IconShowOptions.HideIconAndSystemMenu;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.TitleBar.BackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.InactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonPressedBackgroundColor = Colors.Transparent;
        ApplyCaptionButtonPolarity(ArtPreferredTheme.Dark);
        AppWindow.Closing += OnAppWindowClosing;

        try
        {
            _nonClientPointerSource =
                InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        }
        catch
        {
            _nonClientPointerSource = null;
        }

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "NikkiwardIcon.ico"));

        var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _nativeWindowRuntime = new NativeWindowRuntime(windowHandle);
        RevealWhenDrawn(windowHandle);
        _tray = new WindowTray(enabled =>
        {
            _nativeWindowRuntime.SetTrayEnabled(enabled);
            if (enabled)
            {
                TrayError.IsOpen = false;
            }
        }, message =>
        {
            TrayError.Message = message;
            TrayError.IsOpen = true;
        });
        _nativeWindowRuntime.ShowWindowRequested += OnNativeShowWindowRequested;
        _nativeWindowRuntime.ExitRequested += OnNativeExitRequested;
        _nativeWindowRuntime.ScreenshotRequested += OnNativeScreenshotRequested;
        _nativeWindowRuntime.SystemAppearanceChanged += (_, _) => DispatcherQueue.TryEnqueue(NativeSkin.Refresh);
        Closed += OnWindowClosed;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
        }

        AppWindow.Changed += OnWindowMetricsChanged;
        RootFrame.Loaded += (_, _) =>
        {
            RootFrame.XamlRoot.Changed += OnRootMetricsChanged;
            ApplyFixedClientSize();
        };
        RootFrame.Navigate(typeof(MainPage));
        if (RootFrame.Content is MainPage mainPage)
        {
            _mainPage = mainPage;
            mainPage.ViewModel.AfterLaunchWindowRequested += OnAfterLaunchWindowRequested;
            mainPage.TitleBarPassthroughChanged += OnTitleBarPassthroughChanged;
            RootFrame.SizeChanged += OnRootFrameSizeChanged;
        }
    }

    public void ApplyCaptionButtonPolarity(ArtPreferredTheme artworkTheme)
    {
        if (_closed) return;
        var foreground = artworkTheme == ArtPreferredTheme.Dark
            ? Windows.UI.Color.FromArgb(0xFF, 0xF7, 0xF2, 0xEA)
            : Windows.UI.Color.FromArgb(0xFF, 0x24, 0x1E, 0x1B);
        try
        {
            if (new AccessibilitySettings().HighContrast)
            {
                foreground = new UISettings().GetColorValue(UIColorType.Foreground);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
        }

        AppWindow.TitleBar.ButtonForegroundColor = foreground;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = foreground;
        AppWindow.TitleBar.ButtonHoverForegroundColor = foreground;
        AppWindow.TitleBar.ButtonPressedForegroundColor = foreground;
    }

    internal void Open(CloseWindowBehavior behavior, bool bringToFront) =>
        _tray.Open(behavior, bringToFront ? ShowWindowCore : Activate);

    public void ApplyCloseBehavior(CloseWindowBehavior behavior) =>
        _tray.ApplyCloseBehavior(behavior, AppWindow.IsVisible);

    public HotkeyRegistrationResult ApplyHotkeys(
        string showWindowHotkey,
        string screenshotHotkey) =>
        _nativeWindowRuntime.ApplyHotkeys(showWindowHotkey, screenshotHotkey);

    internal async Task ExitApplicationAsync(Action? beforeClose = null)
    {
        if (_exitPending)
        {
            return;
        }

        _exitPending = true;
        try
        {
            await SaveWindowPlacementAsync();
            beforeClose?.Invoke();
            _allowClose = true;
            Close();
        }
        finally
        {
            _exitPending = false;
        }
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            return;
        }

        args.Cancel = true;
        if (_exitPending)
        {
            return;
        }

        if (_tray.CloseBehavior is CloseWindowBehavior.Exit)
        {
            // Finish the cancelled native close before calling Window.Close().
            await Task.Yield();
            await ExitApplicationAsync();
            return;
        }

        await HideToTrayAsync();
    }

    private async void OnAfterLaunchWindowRequested(AfterLaunchBehavior behavior)
    {
        if (_exitPending || !AppWindow.IsVisible)
        {
            return;
        }

        try
        {
            if (behavior == AfterLaunchBehavior.HideToTray)
            {
                await HideToTrayAsync();
            }
            else if (behavior == AfterLaunchBehavior.Minimize && AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Minimize();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            _mainPage?.ViewModel.ReportUiError($"游戏已运行，收起窗口失败：{ex.Message}");
        }
    }

    private Task HideToTrayAsync()
    {
        if (!_tray.TrySetEnabled(true))
        {
            return Task.CompletedTask;
        }
        var save = SaveWindowPlacementAsync();
        AppWindow.Hide();
        return save;
    }

    private void OnNativeShowWindowRequested(object? sender, EventArgs e)
    {
        if (_mainPage?.CaptureRegisteredSettingsHotkey(screenshot: false) != true) ShowWindowCore();
    }

    private async void OnNativeExitRequested(object? sender, EventArgs e) =>
        await ExitApplicationAsync();

    private void OnNativeScreenshotRequested(object? sender, EventArgs e)
    {
        if (_mainPage?.CaptureRegisteredSettingsHotkey(screenshot: true) != true)
            _mainPage?.CaptureGameScreenshotFromHotkey();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        if (_mainPage is not null)
        {
            _mainPage.ViewModel.AfterLaunchWindowRequested -= OnAfterLaunchWindowRequested;
            _mainPage.TitleBarPassthroughChanged -= OnTitleBarPassthroughChanged;
        }

        RootFrame.SizeChanged -= OnRootFrameSizeChanged;
        AppWindow.Changed -= OnWindowMetricsChanged;
        if (RootFrame.XamlRoot is { } root) root.Changed -= OnRootMetricsChanged;
        _nativeWindowRuntime.ShowWindowRequested -= OnNativeShowWindowRequested;
        _nativeWindowRuntime.ExitRequested -= OnNativeExitRequested;
        _nativeWindowRuntime.ScreenshotRequested -= OnNativeScreenshotRequested;
        _nativeWindowRuntime.Dispose();
    }

    // The drag and click regions are in client coordinates, so moving the window leaves them as they are.
    // Recomputing them on every position change made dragging the window stutter.
    private void OnWindowMetricsChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPresenterChange || args.DidVisibilityChange) UpdateTitleBarPassthroughRegion();
    }

    private void OnRootMetricsChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        // Once per scale change, so a resize that lands a pixel off cannot keep resizing.
        if (sender.RasterizationScale != _fixedSizeScale) ApplyFixedClientSize();
        UpdateTitleBarPassthroughRegion();
    }

    private void OnTitleBarPassthroughChanged(object? sender, EventArgs e)
    {
        UpdateTitleBarPassthroughRegion();
    }

    private void OnRootFrameSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTitleBarPassthroughRegion();
    }

    /// <summary>
    /// Carves every interactive element the active page places inside the drag
    /// strip out of the non-client area. Without this the title bar swallows
    /// their clicks; the page header lives in that strip so the chrome above
    /// content stays a single 48px row instead of a title bar plus a command bar.
    /// </summary>
    private void UpdateTitleBarPassthroughRegion()
    {
        if (_closed || _nonClientPointerSource is null || _mainPage?.XamlRoot is not { } root)
        {
            return;
        }

        int inset = CaptionWidth(root.RasterizationScale);
        var rects = new List<RectInt32>();
        foreach (var region in _mainPage.TitleBarPassthroughRegions)
        {
            if (region.XamlRoot is null ||
                region.Visibility != Visibility.Visible ||
                region.ActualWidth <= 0 ||
                region.ActualHeight <= 0)
            {
                continue;
            }

            var scale = region.XamlRoot.RasterizationScale;
            var bounds = region.TransformToVisual(null).TransformBounds(
                new Windows.Foundation.Rect(
                    0,
                    0,
                    region.ActualWidth,
                    region.ActualHeight));
            if (bounds.IsEmpty) continue;
            var left = checked((int)Math.Floor(bounds.X * scale));
            var top = checked((int)Math.Floor(bounds.Y * scale));
            var right = checked((int)Math.Ceiling((bounds.X + bounds.Width) * scale));
            var bottom = checked((int)Math.Ceiling((bounds.Y + bounds.Height) * scale));
            left = Math.Max(0, left);
            right = Math.Min(right, AppWindow.ClientSize.Width);
            if (top < TitleBarStripHeight * scale)
                right = Math.Min(right, AppWindow.ClientSize.Width - inset);
            if (right <= left || bottom <= top)
            {
                continue;
            }

            rects.Add(new RectInt32(left, top, right - left, bottom - top));
        }

        _nonClientPointerSource.SetRegionRects(
            NonClientRegionKind.Passthrough,
            rects.Count == 0 ? null : [.. rects]);

        UpdateCaptionRegion(rects);
    }

    private int CaptionWidth(double scale)
    {
        var inset = AppWindow.TitleBar.RightInset;
        return inset > 0 ? inset : checked((int)Math.Ceiling(CaptionButtonsWidth * scale));
    }

    private void UpdateCaptionRegion(List<RectInt32> passthrough)
    {
        if (_nonClientPointerSource is null || _mainPage?.XamlRoot is null)
        {
            return;
        }

        var scale = _mainPage.XamlRoot.RasterizationScale;
        var stripHeight = checked((int)Math.Ceiling(TitleBarStripHeight * scale));
        const int leftReserve = 0;
        var windowWidth = AppWindow.ClientSize.Width;
        var captionWidth = CaptionWidth(scale);
        var right = Math.Max(leftReserve, windowWidth - captionWidth);
        if (right <= leftReserve)
        {
            _nonClientPointerSource.SetRegionRects(NonClientRegionKind.Caption, null);
            return;
        }

        // Walk left to right, emitting the gaps between interactive regions.
        var blockers = passthrough
            .Where(rect => rect.Y < stripHeight && rect.Y + rect.Height > 0)
            .OrderBy(rect => rect.X)
            .ToList();

        var caption = new List<RectInt32>();
        var cursor = leftReserve;
        foreach (var blocker in blockers)
        {
            var blockerLeft = Math.Clamp(blocker.X, leftReserve, right);
            if (blockerLeft > cursor)
            {
                caption.Add(new RectInt32(cursor, 0, blockerLeft - cursor, stripHeight));
            }

            cursor = Math.Max(cursor, Math.Clamp(blocker.X + blocker.Width, leftReserve, right));
        }

        if (cursor < right)
        {
            caption.Add(new RectInt32(cursor, 0, right - cursor, stripHeight));
        }

        _nonClientPointerSource.SetRegionRects(
            NonClientRegionKind.Caption,
            caption.Count == 0 ? null : [.. caption]);
    }

    /// <summary>
    /// Brings the shell forward in response to a gamepad gesture. Called on the
    /// UI thread from the gamepad controller.
    /// </summary>
    public void ShowByGamepad()
    {
        ShowWindowCore();
    }

    internal void ShowWindowCore()
    {
        try
        {
            AppWindow.Show();
            if (AppWindow.Presenter is OverlappedPresenter presenter
                && presenter.State is OverlappedPresenterState.Minimized)
            {
                presenter.Restore();
            }

            Activate();
            _tray.TrySetEnabled(_tray.CloseBehavior is CloseWindowBehavior.MinimizeToTray);

            // Activate alone does not steal focus from a full-screen game.
            SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        }
        catch
        {
            // A foreground-lock refusal is the expected failure here and leaves
            // the window shown but behind the game; nothing to recover.
        }
    }

    /// <summary>
    /// A new window is on screen before its first content is, and shows white in between. Cloaked, it is
    /// open and focusable but not painted, until the compositor has shown that first content.
    /// </summary>
    private void RevealWhenDrawn(IntPtr windowHandle)
    {
        const int cloak = 13; // DWMWA_CLOAK
        int on = 1;
        if (DwmSetWindowAttribute(windowHandle, cloak, ref on, sizeof(int)) != 0) return;

        var late = DispatcherQueue.CreateTimer();
        late.Interval = TimeSpan.FromSeconds(1);
        void Reveal()
        {
            late.Stop();
            int off = 0;
            DwmSetWindowAttribute(windowHandle, cloak, ref off, sizeof(int));
        }
        void OnRendered(object? sender, Microsoft.UI.Xaml.Media.RenderedEventArgs args)
        {
            if (!RootFrame.IsLoaded) return;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendered -= OnRendered;
            // The frame just drawn reaches the screen one or two compositor passes later.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                DwmFlush();
                DwmFlush();
                Reveal();
            });
        }
        // A window that starts hidden draws nothing; the timer keeps it from staying cloaked.
        late.Tick += (_, _) => Reveal();
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendered += OnRendered;
        late.Start();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr windowHandle, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);
}
