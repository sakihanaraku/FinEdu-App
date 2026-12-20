using System.Windows;

namespace FinEduApp;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Motion.Install();
        var service = new Backend();
        using var startup = new CancellationTokenSource();
        var login = new LoginWindow(service, startup.Token);
        // Closing the only window must not shut down the dispatcher during the handoff.
        if (login.ShowDialog() != true || login.SignedInStatus is not { } status)
        {
            startup.Cancel();
            service.Dispose();
            Shutdown();
            return;
        }

        MainWindow = new MainWindow(service, status);
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow.Show();
    }
}
