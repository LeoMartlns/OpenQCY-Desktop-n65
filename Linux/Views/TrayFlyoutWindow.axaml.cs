using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace OpenQCY_Desktop.Linux.Views;

public sealed partial class TrayFlyoutWindow : Window
{
    public TrayFlyoutWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) =>
        {
            if (IsVisible && !App.IsExiting)
            {
                Hide();
            }
        };
        Closing += (_, args) =>
        {
            if (!App.IsExiting && !App.IsSmokeTest)
            {
                args.Cancel = true;
                Hide();
            }
        };
    }

    public void ShowNearNotificationArea()
    {
        var screen = Screens.Primary;
        if (screen is not null)
        {
            var area = screen.WorkingArea;
            var scale = screen.Scaling;
            var pixelWidth = (int)Math.Round(Width * scale);
            var pixelHeight = (int)Math.Round(Height * scale);
            var margin = (int)Math.Round(12 * scale);
            var x = area.X + area.Width - pixelWidth - margin;
            var y = area.Y + area.Height - pixelHeight - margin;
            Position = new PixelPoint(Math.Max(area.X, x), Math.Max(area.Y, y));
        }

        Show();
        Activate();
    }

    private void OpenDesktop_Click(object? sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            app.ShowMainWindow();
        }
    }

    private void Close_Click(object? sender, RoutedEventArgs e)
    {
        Hide();
    }

    private void Exit_Click(object? sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            app.ExitApplication();
        }
    }
}
