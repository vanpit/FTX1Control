using Avalonia;
using FTX1Control.Services;
#if DEBUG
using AvaloniaUI.DiagnosticsSupport;
#endif
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FTX1Control;

sealed class Program
{
    internal static SingleInstanceCoordinator? Instance { get; private set; }

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (OperatingSystem.IsWindows() && args.Length == 2 && args[0] == "--single-instance-probe"
            && Guid.TryParseExact(args[1], "N", out var probe))
        {
            RunInstanceProbe(probe);
            return;
        }

        if (!OperatingSystem.IsWindows() || args is { Length: 3 } && args[0] == "--omnirig-isolated-test")
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return;
        }

        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            throw new InvalidOperationException("The per-user application data directory is unavailable.");
        var settings = Path.GetFullPath(localData).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings)));
        using var instance = new SingleInstanceCoordinator($"FTX1Control-{hash[..24]}");
        if (!instance.IsPrimary)
        {
            instance.SignalPrimary();
            return;
        }
        Instance = instance;
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        finally { Instance = null; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RunInstanceProbe(Guid id)
    {
        using var instance = new SingleInstanceCoordinator($"FTX1Control-Probe-{id:N}");
        if (!instance.IsPrimary)
        {
            instance.SignalPrimary();
            Console.WriteLine("SECONDARY");
            return;
        }
        Console.WriteLine("PRIMARY");
        instance.StartListening(() => Console.WriteLine("ACTIVATED"));
        Console.ReadLine();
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
