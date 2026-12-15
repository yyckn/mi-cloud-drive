using System;
using System.Threading;
using System.Windows;
using System.IO.Pipes;
using System.Threading.Tasks;

namespace MiSync;

public partial class App : Application
{
    // A second launch restores the tray window without creating another logged-in client.
    private readonly string name = "MiSync." + System.Diagnostics.Process.GetCurrentProcess().SessionId;
    private Mutex? owner;
    private readonly CancellationTokenSource stop = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        owner = new Mutex(true, @"Local\" + name, out var first);
        if (!first)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", name, PipeDirection.Out,
                    PipeOptions.CurrentUserOnly);
                client.Connect(700);
            }
            catch (Exception ex) when (ex is System.IO.IOException or TimeoutException or UnauthorizedAccessException) { }
            owner.Dispose();
            owner = null;
            Shutdown();
            return;
        }
        base.OnStartup(e);
        _ = ListenAsync(stop.Token);
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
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
