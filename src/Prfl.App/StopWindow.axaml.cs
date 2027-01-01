using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Prfl.App;

/// <summary>Asks whether to stop the recording when the main window is closed. The result is true to stop.</summary>
public partial class StopWindow : Window
{
    public StopWindow() => InitializeComponent();

    private void OnKeep(object? sender, RoutedEventArgs e) => Close(false);
    private void OnStop(object? sender, RoutedEventArgs e) => Close(true);
}
