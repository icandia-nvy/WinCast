using Microsoft.UI.Xaml;

namespace AirCastWin.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        this.UnhandledException += (_, e) =>
        {
            LogCrash("Xaml.UnhandledException", e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            LogCrash("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception ex)
        {
            LogCrash("OnLaunched", ex);
            throw;
        }
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "wincast-error.log");
            File.AppendAllText(path, $"[{DateTime.Now:O}] {source}: {ex}\n\n");
        }
        catch
        {
            // Ignorar
        }
    }
}
