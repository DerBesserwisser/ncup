using Avalonia;
using Avalonia.Controls;

namespace NcupGui;

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Läuft das Programm schon? Dann Dateien dorthin weiterreichen und Fenster nach vorne holen.
        if (!SingleInstance.TryBecomePrimary(args))
            return 0;

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        finally
        {
            SingleInstance.Stop();
        }
    }

    // Wird auch vom Avalonia-Designer verwendet
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions { WmClass = "NextcloudUploader" })
            .LogToTrace();
}
