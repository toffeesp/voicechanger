using System;
using System.IO;
using System.Windows;

namespace VoiceChanger;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (s, args) =>
        {
            Log("Dispatcher: " + args.Exception);
            args.Handled = true;
            MessageBox.Show("Error: " + args.Exception.Message, "Voice Changer",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        };
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            Log("AppDomain: " + args.ExceptionObject);
        };
    }

    internal static void Log(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log"),
                DateTime.Now.ToString("o") + " " + message + Environment.NewLine);
        }
        catch
        {
            // ignore logging failures
        }
    }
}
