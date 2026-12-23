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
#if NETFRAMEWORK
        InitializeComponent();
        FrameworkTheme.Apply(this);
#else
#pragma warning disable WPF0001
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
#endif
    }

    // A second launch restores the tray window without creating another logged-in client.
    private readonly string name = "MiSync." + System.Diagnostics.Process.GetCurrentProcess().SessionId;
    private Mutex? owner;
    private readonly CancellationTokenSource stop = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        bool background = Array.IndexOf(e.Args, "--startup") >= 0;
        owner = new Mutex(true, @"Local\" + name, out var first);
        if (!first)
        {
            if (background)
            {
                owner.Dispose();
                owner = null;
                Shutdown();
                return;
            }
            try
            {
                using var client = new NamedPipeClientStream(".", name, PipeDirection.Out,
#if NETFRAMEWORK
                    PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Identification);
#else
                    PipeOptions.CurrentUserOnly);
#endif
                client.Connect(700);
            }
            catch (Exception ex) when (ex is System.IO.IOException or TimeoutException or UnauthorizedAccessException) { }
            owner.Dispose();
            owner = null;
            Shutdown();
            return;
        }
        base.OnStartup(e);
        var window = new MiSync.MainWindow();
        MainWindow = window;
        if (background) window.StartInTray();
        else window.Show();
        _ = ListenAsync(stop.Token);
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
                acl.AddAccessRule(new PipeAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User,
                    PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
                using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, acl);
#else
                using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1,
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
        owner?.ReleaseMutex();
        owner?.Dispose();
        base.OnExit(e);
    }
}
