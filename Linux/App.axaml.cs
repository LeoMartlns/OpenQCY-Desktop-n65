using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using OpenQCY_Desktop.Linux.Services;
using OpenQCY_Desktop.Linux.ViewModels;
using OpenQCY_Desktop.Linux.Views;

namespace OpenQCY_Desktop.Linux;

public sealed partial class App : Application
{
    public static LinuxMainViewModel ViewModel { get; private set; } = null!;
    public static bool IsExiting { get; private set; }
    public static bool IsSmokeTest { get; set; }
    public static bool IsStartupLaunch { get; set; }
    public static SingleInstanceGuard? InstanceGuard { get; set; }

    private MainWindow? _mainWindow;
    private TrayFlyoutWindow? _trayFlyoutWindow;
    private TrayIcon? _trayIcon;
    private IClassicDesktopStyleApplicationLifetime? _desktop;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        ViewModel = new LinuxMainViewModel();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            _mainWindow = new MainWindow { DataContext = ViewModel };
            desktop.MainWindow = _mainWindow;

            if (IsSmokeTest)
            {
                using (var iconStream = AssetLoader.Open(new Uri("avares://OpenQCY.Desktop/Assets/AppIcon-v2.png")))
                {
                    _ = new WindowIcon(iconStream);
                }

                _trayFlyoutWindow = new TrayFlyoutWindow { DataContext = ViewModel };
                _mainWindow.Show();
                _trayFlyoutWindow.Show();

                Dispatcher.UIThread.Post(() =>
                {
                    ViewModel.ActiveSection = "Sound";
                    ViewModel.ActiveSection = "Controls";
                    ViewModel.ActiveSection = "Connection";
                    ViewModel.ActiveSection = "General";
                    ViewModel.ActiveSection = "Overview";

                    IsExiting = true;
                    _trayFlyoutWindow.Close();
                    _mainWindow.Close();
                    desktop.Shutdown(0);
                }, DispatcherPriority.Background);
                base.OnFrameworkInitializationCompleted();
                return;
            }

            InitializeTrayIcon();
            ViewModel.TrayStateChanged += (_, _) => Dispatcher.UIThread.Post(RefreshTrayState);

            if (InstanceGuard is not null)
            {
                InstanceGuard.ActivationRequested += () => Dispatcher.UIThread.Post(ShowMainWindow);
            }

            if (IsStartupLaunch)
            {
                _mainWindow.ShowInTaskbar = false;
                _ = ViewModel.StartAsync();
            }
            else
            {
                _mainWindow.Show();
                _ = ViewModel.StartAsync();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    public void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        HideTrayFlyout();
        _mainWindow.ShowInTaskbar = true;
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    public void ToggleTrayFlyout()
    {
        _trayFlyoutWindow ??= new TrayFlyoutWindow { DataContext = ViewModel };
        if (_trayFlyoutWindow.IsVisible)
        {
            _trayFlyoutWindow.Hide();
        }
        else
        {
            _trayFlyoutWindow.ShowNearNotificationArea();
        }
    }

    public void HideTrayFlyout()
    {
        _trayFlyoutWindow?.Hide();
    }

    public async void ExitApplication()
    {
        if (IsExiting)
        {
            return;
        }

        IsExiting = true;
        try
        {
            await ViewModel.ShutdownAsync();
        }
        catch
        {
        }

        try
        {
            _trayIcon?.Dispose();
            _trayIcon = null;
        }
        catch
        {
        }

        _trayFlyoutWindow?.Close();
        _mainWindow?.Close();
        InstanceGuard?.Dispose();
        _desktop?.Shutdown(0);
    }

    private void InitializeTrayIcon()
    {
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://OpenQCY.Desktop/Assets/AppIcon-v2.png"));
            _trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = ViewModel.TrayToolTipText,
                IsVisible = true,
            };
            _trayIcon.Clicked += (_, _) => ToggleTrayFlyout();
            RefreshTrayState();
            TrayIcon.SetIcons(this, [_trayIcon]);
        }
        catch
        {
            // Keep main window usable even if the desktop environment has no StatusNotifier tray host.
            _trayIcon = null;
        }
    }

    private void RefreshTrayState()
    {
        if (_trayIcon is null || IsExiting)
        {
            return;
        }

        _trayIcon.ToolTipText = ViewModel.TrayToolTipText;

        var menu = new NativeMenu();

        var openItem = new NativeMenuItem(ViewModel.Text.TrayOpenSettingsTooltip);
        openItem.Click += (_, _) => ShowMainWindow();
        menu.Add(openItem);

        var quickPanelItem = new NativeMenuItem(ViewModel.Text.TrayQuickPanelLabel);
        quickPanelItem.Click += (_, _) => ToggleTrayFlyout();
        menu.Add(quickPanelItem);

        var refreshItem = new NativeMenuItem(ViewModel.Text.ConnectRefreshButton);
        refreshItem.Click += (_, _) => _ = ViewModel.DiscoverDevicesCommand.ExecuteAsync(null);
        menu.Add(refreshItem);

        menu.Add(new NativeMenuItemSeparator());

        var noiseMenu = new NativeMenu();
        AddNoiseItem(noiseMenu, "Noise cancellation", ViewModel.IsNoiseCancellationSelected);
        AddNoiseItem(noiseMenu, "Transparency", ViewModel.IsTransparencySelected);
        AddNoiseItem(noiseMenu, "Normal", ViewModel.IsNormalNoiseSelected);
        menu.Add(new NativeMenuItem(ViewModel.Text.NoiseControlTitle) { Menu = noiseMenu });

        var gameModeItem = new NativeMenuItem(ViewModel.Text.GameModeTitle)
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = ViewModel.GameModeEnabled,
        };
        gameModeItem.Click += (_, _) => ViewModel.ToggleGameModeFromTray();
        menu.Add(gameModeItem);

        menu.Add(new NativeMenuItemSeparator());

        var exitItem = new NativeMenuItem(ViewModel.Text.TrayExitTooltip);
        exitItem.Click += (_, _) => ExitApplication();
        menu.Add(exitItem);

        _trayIcon.Menu = menu;
    }

    private static void AddNoiseItem(NativeMenu menu, string canonicalKey, bool isChecked)
    {
        var item = new NativeMenuItem(ViewModel.Text.NoiseModeLabel(canonicalKey))
        {
            ToggleType = NativeMenuItemToggleType.Radio,
            IsChecked = isChecked,
        };
        item.Click += (_, _) => ViewModel.SelectNoiseModeByCanonicalKey(canonicalKey);
        menu.Add(item);
    }

    public bool HasTrayIcon => _trayIcon is not null;
}
