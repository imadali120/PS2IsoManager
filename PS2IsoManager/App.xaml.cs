using System.IO;
using System.Windows;
using System.Windows.Threading;
using PS2IsoManager.Services;

namespace PS2IsoManager;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static bool _reporting;

    public App()
    {
        // The app must never just disappear, or fail to appear: every
        // unexpected error is written to crash.log and shown.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception, closing: true);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteLog(e.Exception);
            e.SetObserved();
        };
    }

    public static string CrashLogPath => Path.Combine(AppSettings.DataDirectory, "crash.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            ThemeManager.ApplyTheme(ThemeManager.LoadSavedTheme());
        }
        catch (Exception ex)
        {
            WriteLog(ex); // the default colours still work
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Without a window on screen there is nothing to carry on with.
        bool started = MainWindow is { IsLoaded: true };
        Report(e.Exception, closing: !started);
        e.Handled = true;
        if (!started)
            Shutdown(1);
    }

    private static void Report(Exception? ex, bool closing)
    {
        string? logged = WriteLog(ex);
        if (_reporting) return;
        _reporting = true;
        try
        {
            string message = closing
                ? "PS2 ISO Manager could not start, or had to close."
                : "Something went wrong, and the last action may not have finished.";
            message += $"\n\n{ex?.GetType().Name}: {ex?.Message}";
            if (logged != null)
                message += $"\n\nDetails were saved to:\n{logged}";
            try
            {
                Views.MessageDialog.Show(message, "PS2 ISO Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch
            {
                // The app's own dialog needs a working UI; if that is what
                // broke, fall back to the plain Windows one.
                MessageBox.Show(message, "PS2 ISO Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch
        {
        }
        finally
        {
            _reporting = false;
        }
    }

    private static string? WriteLog(Exception? ex)
    {
        string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {typeof(App).Assembly.GetName().Version} on {Environment.OSVersion}\n{ex}\n\n";
        foreach (string path in new[] { CrashLogPath, Path.Combine(Path.GetTempPath(), "PS2IsoManager-crash.log") })
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, entry);
                return path;
            }
            catch
            {
            }
        }
        return null;
    }
}
