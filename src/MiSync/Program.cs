using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Threading;

namespace MiSync;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        using var process = Process.GetCurrentProcess();
        return RunOnce("MiSync." + process.SessionId, Array.IndexOf(args, "--startup") >= 0, Launch);
    }

    // A second launch should not load WPF, theme dictionaries or the sync engine.
    internal static int RunOnce(string name, bool background, Func<string, int> launch)
    {
        using var owner = new Mutex(true, @"Local\" + name, out bool first);
        if (first)
        {
            try { return launch(name); }
            finally { owner.ReleaseMutex(); }
        }

        if (background) return 0;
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
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) { }
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Launch(string name)
    {
        var app = new App { PipeName = name };
        app.InitializeComponent();
        return app.Run();
    }
}
