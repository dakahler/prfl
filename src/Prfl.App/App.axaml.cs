using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Prfl.Core;

namespace Prfl.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var folder = Path.GetDirectoryName(MainViewModel.RecordingsFolder)!;
            var window = new MainWindow(
                new RecentRecordings(Path.Combine(folder, "recent.json"), MainViewModel.RecordingsFolder),
                new SourceSettings(Path.Combine(folder, "source.json")),
                new SavedViews(Path.Combine(folder, "Views")),
                new AppSettings(Path.Combine(folder, "settings.json")));
            SettingsForm.Apply(window.ViewModel.Settings.Appearance);
            window.Opened += (_, _) => MacDockIcon.Set();
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                await window.ViewModel.ReopenTabsAsync();
                if (desktop.Args is [var path, ..]) await window.ViewModel.OpenOrImportAsync(path);
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
