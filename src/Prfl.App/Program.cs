using Avalonia;
using Prfl.Core;

namespace Prfl.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) =>
        WprHelper.RunIfRequested(args) ?? BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
