using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace OsmoMimo.WinUI;

public partial class App : Application
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    private MainWindow? _window;

    public App()
    {
        try { SetCurrentProcessExplicitAppUserModelID("OsmoMimo.Desktop"); } catch { }
        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("UnobservedTask", e.Exception);
            e.SetObserved();
        };
        InitializeComponent();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogCrash("XamlUnhandled", e.Exception, e.Message);
    }

    private const long MaxCrashLogBytes = 1024 * 1024; // 1 MB

    private static void LogCrash(string kind, Exception? ex, string extra = "")
    {
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(Core.Models.AppSettings.ResolveConfigFile()) ?? AppContext.BaseDirectory, "last_crash.log");
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(path) && new FileInfo(path).Length >= MaxCrashLogBytes)
            {
                var backup = path + ".old";
                File.Move(path, backup, overwrite: true);
            }
            var text = $"[{DateTime.Now:O}] {kind} {extra}\n{ex}\n\n";
            File.AppendAllText(path, text);
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
