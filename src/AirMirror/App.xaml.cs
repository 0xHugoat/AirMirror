using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace AirMirror;

public partial class App : Application
{
    /// <summary>
    /// Single instance: two copies would start two engines, the second one could not bind
    /// the ports, and both windows would claim to be ready while nothing is discoverable.
    /// The handle is kept alive for the lifetime of the process.
    /// </summary>
    private Mutex? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);

        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.Handled = true;
        };

        if (e.Args.Length > 0 && e.Args[0].Equals("--selftest", StringComparison.OrdinalIgnoreCase))
        {
            Shutdown(SelfTest.Run());
            return;
        }

        _instance = new Mutex(true, @"Local\AirMirror.SingleInstance", out var created);
        if (!created)
        {
            MessageBox.Show("AirMirror is already running. Use the window that is already open.",
                "AirMirror", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(1);
            return;
        }

        new MainWindow().Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }

    private static void WriteCrashLog(Exception? ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AirMirror");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:u}] {ex}{Environment.NewLine}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // A crash log must never bring the application down.
        }
    }
}
