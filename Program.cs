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
    internal static bool IsEmbedding { get; private set; }

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is { Length: 1 } && args[0] == "--omnirig-restore")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("COM recovery requires Windows.");
            new OmniRigRegistration().RestoreLatest();
            Console.WriteLine("OmniRig registration restored from the per-user snapshot.");
            return;
        }

        if (args.Length != 0 && args[0] == "--single-instance-probe")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            if (args.Length is not (2 or 3) || !Guid.TryParseExact(args[1], "N", out var probe)
                || args.Length == 3 && args[2] is not ("normal" or "embedding"))
                throw new ArgumentException("Invalid isolated instance probe arguments.");
            RunInstanceProbe(probe, args.Length == 3 && args[2] == "embedding");
            return;
        }

        if (args.Length != 0 && (args[0] is "--omnirig-isolated-test" or "--omnirig-cat-probe"
            or "--omnirig-arbitration-probe" or "--omnirig-profiles-probe"
            or "--omnirig-connection-probe" or "--omnirig-pid-probe") && args.Length != 3)
            throw new ArgumentException("Invalid isolated COM probe arguments.");
        if (args.Length != 0 && (args[0] is "--omnirig-activation-probe" or "--omnirig-gui-probe"))
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            if (args.Length is not (4 or 5) || !Guid.TryParse(args[3], out var classId)
                || !classId.ToString("D").StartsWith("7a8e4f31-", StringComparison.OrdinalIgnoreCase)
                || args.Length == 5 && !string.Equals(args[4], "-Embedding", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Invalid isolated COM activation probe arguments.");
            RunCoordinated(args, $"FTX1Control-ComProbe-{classId:N}", args.Length == 5);
            return;
        }
        if (!OperatingSystem.IsWindows() || args is { Length: 3 }
            && (args[0] is "--omnirig-isolated-test" or "--omnirig-cat-probe"
                or "--omnirig-arbitration-probe" or "--omnirig-profiles-probe"
                or "--omnirig-connection-probe" or "--omnirig-pid-probe"))
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return;
        }

        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            throw new InvalidOperationException("The per-user application data directory is unavailable.");
        var settings = Path.GetFullPath(localData).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings)));
        var embedding = args.Length == 1 && string.Equals(args[0], "-Embedding", StringComparison.OrdinalIgnoreCase);
        RunCoordinated(args, $"FTX1Control-{hash[..24]}", embedding);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RunCoordinated(string[] args, string name, bool embedding)
    {
        using var instance = new SingleInstanceCoordinator(name);
        if (!instance.IsPrimary)
        {
            if (embedding)
            {
                if (!instance.WaitForHostReady(TimeSpan.FromSeconds(30)))
                    throw new InvalidOperationException("The existing COM host did not become ready.");
            }
            else instance.SignalPrimary();
            return;
        }
        Instance = instance;
        IsEmbedding = embedding;
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        finally { IsEmbedding = false; Instance = null; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RunInstanceProbe(Guid id, bool embedding)
    {
        using var instance = new SingleInstanceCoordinator($"FTX1Control-Probe-{id:N}");
        if (!instance.IsPrimary)
        {
            if (embedding)
            {
                Console.WriteLine(instance.WaitForHostReady(TimeSpan.FromSeconds(30)) ? "HOST_READY" : "HOST_UNAVAILABLE");
                return;
            }
            instance.SignalPrimary();
            Console.WriteLine("SECONDARY");
            return;
        }
        Console.WriteLine("PRIMARY");
        instance.StartListening(() => Console.WriteLine("ACTIVATED"));
        while (true)
        {
            var line = Console.ReadLine();
            if (string.IsNullOrEmpty(line)) break;
            if (line == "ready") { instance.SetHostReady(true); Console.WriteLine("HOST_READY"); }
            else if (line == "unready") { instance.SetHostReady(false); Console.WriteLine("HOST_UNAVAILABLE"); }
            else throw new ArgumentException("Unexpected instance probe command.");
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
