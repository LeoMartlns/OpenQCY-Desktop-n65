using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using OpenQCY_Desktop.Linux.ViewModels;
using OpenQCY_Desktop.ViewModels;

namespace OpenQCY_Desktop.Linux.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Closing += MainWindow_Closing;
        KeyDown += MainWindow_KeyDown;
        DataContextChanged += MainWindow_DataContextChanged;
    }

    private LinuxMainViewModel? ViewModel => DataContext as LinuxMainViewModel;

    private void MainWindow_DataContextChanged(object? sender, EventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.CopyToClipboardAsync = CopyTextToClipboardAsync;
        }
    }

    private void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (App.IsExiting || App.IsSmokeTest)
        {
            return;
        }

        if (Application.Current is App { HasTrayIcon: true })
        {
            e.Cancel = true;
            ShowInTaskbar = false;
            Hide();
            return;
        }

        if (Application.Current is App app)
        {
            e.Cancel = true;
            app.ExitApplication();
        }
    }

    private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && GestureSheet.IsVisible)
        {
            CloseGestureSheet();
            e.Handled = true;
        }
    }

    private void NavButton_Click(object? sender, RoutedEventArgs e)
    {
        CloseGestureSheet();
    }

    private void GestureButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: GestureViewModel gesture } || ViewModel is null)
        {
            return;
        }

        GestureSheetTitle.Text = gesture.DisplayName;
        GestureSheetOptions.Children.Clear();

        var accent = (IBrush?)Application.Current?.FindResource("OpenQCYAccentBrush") ?? Brushes.MediumAquamarine;
        var stroke = (IBrush?)Application.Current?.FindResource("OpenQCYStrokeBrush") ?? Brushes.DimGray;
        var checkGeometry = Application.Current?.FindResource("IconCheck") as Geometry;

        foreach (var action in GestureViewModel.Actions)
        {
            var isSelected = action == gesture.Action;
            var actionLabel = ViewModel.Text.TouchActionLabel(action);
            if (GestureSheetOptions.Children.Count > 0)
            {
                GestureSheetOptions.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(14, 0, 14, 0),
                    Background = stroke,
                });
            }

            var row = new Grid();
            var label = new TextBlock
            {
                Text = actionLabel,
                FontSize = 15,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(label);

            if (isSelected)
            {
                label.Foreground = accent;
                label.FontWeight = FontWeight.SemiBold;
                if (checkGeometry is not null)
                {
                    row.Children.Add(new PathIcon
                    {
                        Data = checkGeometry,
                        Width = 16,
                        Height = 16,
                        Foreground = accent,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Center,
                    });
                }
            }

            var capturedAction = action;
            var option = new Button
            {
                Content = row,
                Padding = new Thickness(14, 14, 14, 14),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(12),
            };
            option.Click += (_, _) =>
            {
                gesture.Action = capturedAction;
                CloseGestureSheet();
            };
            GestureSheetOptions.Children.Add(option);
        }

        GestureSheet.IsVisible = true;
    }

    private void CloseGestureSheet()
    {
        if (!GestureSheet.IsVisible)
        {
            return;
        }

        GestureSheet.IsVisible = false;
        GestureSheetOptions.Children.Clear();
    }

    private void GestureSheetBack_Click(object? sender, RoutedEventArgs e) => CloseGestureSheet();

    private void GestureSheetBackdrop_Pressed(object? sender, PointerPressedEventArgs e) => CloseGestureSheet();

    private async Task CopyTextToClipboardAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private async void CopyProtocolLog_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(ViewModel.ProtocolLogText);
            ViewModel.SaveStatus = ViewModel.Text.IsPortuguese
                ? "Log de protocolo copiado para a área de transferência"
                : "Protocol log copied to clipboard";
        }
    }
}
