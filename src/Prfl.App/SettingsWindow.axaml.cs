using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Prfl.Core;

namespace Prfl.App;

/// <summary>The settings as shown in their window. Each change applies and is saved at once.</summary>
public sealed partial class SettingsForm(AppSettings settings) : ObservableObject
{
    [ObservableProperty] private string? _problem;

    public IReadOnlyList<int> Rates => AppSettings.Rates;
    public string Folder => settings.RecordingsFolder ?? MainViewModel.RecordingsFolder;
    public bool HasOwnFolder => settings.RecordingsFolder is not null;

    public int Rate { get => settings.Rate; set { settings.Rate = value; OnPropertyChanged(); } }
    public bool ReopensTabs { get => settings.ReopensTabs; set { settings.ReopensTabs = value; OnPropertyChanged(); } }

    /// <summary>The choice in the list, in the order of <see cref="Appearance"/>.</summary>
    public int AppearanceIndex
    {
        get => (int)settings.Appearance;
        set
        {
            if (value < 0) return;
            settings.Appearance = (Appearance)value;
            Apply(settings.Appearance);
            OnPropertyChanged();
        }
    }

    public static void Apply(Appearance appearance) => Application.Current!.RequestedThemeVariant = appearance switch
    {
        Appearance.Light => ThemeVariant.Light,
        Appearance.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    /// <summary>Saves new recordings in a folder from now on, if that's possible. It's better to find out now than after recording.</summary>
    public void UseFolder(string folder)
    {
        Problem = null;
        // The folder picker may end it with a separator, and paths are compared with it later.
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        try
        {
            Directory.CreateDirectory(folder);
            using var test = new FileStream(Path.Combine(folder, $".prfl-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Problem = $"prfl can't save files in {folder}. {e.Message}";
            return;
        }
        // Choosing the usual folder is the same as not choosing one.
        SetFolder(ProfileLoader.IsSameFile(folder, MainViewModel.RecordingsFolder) ? null : folder);
    }

    [RelayCommand]
    private void UseDefaultFolder()
    {
        Problem = null;
        SetFolder(null);
    }

    private void SetFolder(string? folder)
    {
        settings.RecordingsFolder = folder;
        OnPropertyChanged(nameof(Folder));
        OnPropertyChanged(nameof(HasOwnFolder));
    }
}

public partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();

    private SettingsForm Form => (SettingsForm)DataContext!;

    private async void OnChooseFolder(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose where to save recordings",
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(Form.Folder),
        });
        if (folders is [var folder] && folder.TryGetLocalPath() is { } path) Form.UseFolder(path);
    }

    private void OnDone(object? sender, RoutedEventArgs e) => Close();
}
