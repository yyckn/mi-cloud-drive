using System;
using System.Threading;
using System.Windows;
using System.IO.Pipes;
using System.Threading.Tasks;

namespace MiSync;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
#if NETFRAMEWORK
        FrameworkTheme.Apply(this);
#else
#pragma warning disable WPF0001
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
#endif
    }

    internal string PipeName { get; set; } = "";
    private readonly CancellationTokenSource stop = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        bool background = Array.IndexOf(e.Args, "--startup") >= 0;
        base.OnStartup(e);
        var window = new MiSync.MainWindow();
        MainWindow = window;
        _ = ListenAsync(stop.Token);
        if (background) window.StartInTray();
        else window.Show();
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
#if NETFRAMEWORK
                var acl = new PipeSecurity();
                acl.SetAccessRuleProtection(true, false);
                using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                    acl.AddAccessRule(new PipeAccessRule(identity.User,
                        PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, acl);
#else
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#endif
                await pipe.WaitForConnectionAsync(ct);
                if (MainWindow is MiSync.MainWindow window) window.RestoreWindow();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { return; }
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel && MainWindow is MiSync.MainWindow window) window.EndSession();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        stop.Cancel();
        stop.Dispose();
        base.OnExit(e);
    }
}
