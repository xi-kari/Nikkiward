using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nikkiward.ViewModels;

namespace Nikkiward.Features.Launcher.Skins;

public sealed partial class CinemaView : UserControl
{
    private readonly LauncherPage _host;

    internal CinemaView(LauncherPage host)
    {
        _host = host;
        InitializeComponent();
        NativeSkin.Bind(this, Heading);
        Loaded += (_, _) =>
        {
            _host.ViewModel.PropertyChanged -= OnModelChanged;
            _host.ViewModel.PropertyChanged += OnModelChanged;
        };
        Unloaded += (_, _) => _host.ViewModel.PropertyChanged -= OnModelChanged;
    }

    // The launch line, the button and whether it is enabled are bound to the home's projections of the
    // launch state. The model announces the launch state, not those projections, so the bindings kept
    // their first values: a button stuck on "检查安装中" that never became clickable. Setting the context
    // again makes every binding read its value afresh.
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainPageViewModel.LaunchButtonState)) return;
        if (DispatcherQueue.HasThreadAccess) RereadBindings();
        else DispatcherQueue.TryEnqueue(RereadBindings);
    }

    private void RereadBindings()
    {
        var model = DataContext;
        DataContext = null;
        DataContext = model;
    }

    private void OnCommand(object sender, RoutedEventArgs e) =>
        MainPage.FromElement(this).InvokeHomeCommand((string)((Button)sender).Tag, null);

    private void OnLaunch(object sender, RoutedEventArgs e) => _host.InvokeAction("launch");

    private void OnRetry(object sender, RoutedEventArgs e) => _host.RetryWebHome();

    private void OnProfilesClicked(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        foreach (var profile in _host.ViewModel.Profiles)
        {
            var item = new MenuFlyoutItem { Text = profile.DisplayName, IsEnabled = !profile.IsSelected };
            item.Click += (_, _) => MainPage.FromElement(this).InvokeHomeCommand("select-profile", profile.ProfileId);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.ShowAt((Button)sender);
    }
}
