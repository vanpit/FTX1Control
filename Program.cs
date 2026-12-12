using Avalonia;
#if DEBUG
using AvaloniaUI.DiagnosticsSupport;
#endif
using System;
using System.Threading;

namespace FTX1Control;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    private static Mutex? _singleInstanceMutex;

    [STAThread]
    public static void Main(string[] args)
    {
        var embedding = Array.Exists(args,
            arg => string.Equals(arg, "-Embedding", StringComparison.OrdinalIgnoreCase));
        _singleInstanceMutex = new Mutex(
            initiallyOwned: true,
            name: @"Local\FTX1Control-SingleInstance",
            createdNew: out var createdNew);
        if (!createdNew)
        {
            if (!embedding)
                return;
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            return;
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            if (_singleInstanceMutex is { } mutex)
            {
                mutex.ReleaseMutex();
                mutex.Dispose();
            }
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
