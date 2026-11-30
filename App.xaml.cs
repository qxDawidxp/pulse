using System.Windows;

namespace PCPulse;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, ex) =>
        {
            try
            {
                var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCPulse");
                Directory.CreateDirectory(dir);
                File.AppendAllText(System.IO.Path.Combine(dir, "errors.log"), $"[{DateTime.Now}] {ex.Exception}\n\n");
            }
            catch { }
            MessageBox.Show("Something went wrong:\n\n" + ex.Exception.Message, "PC Pulse", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        base.OnStartup(e);
    }
}
