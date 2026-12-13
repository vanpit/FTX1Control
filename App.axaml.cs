using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FTX1Control.Models;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using FTX1Control.Views;
using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace FTX1Control;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.Args is { Length: 3 } args && args[0] == "--omnirig-isolated-test")
            {
                StartIsolatedOmniRigTest(desktop, args[1], args[2],
                    new Guid("F1DAAF13-692C-4D09-A1BD-89B31C24C4E1"), coordinated: false);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            if (desktop.Args is { Length: 4 or 5 } activation && activation[0] == "--omnirig-activation-probe")
            {
                StartIsolatedOmniRigTest(desktop, activation[1], activation[2],
                    Guid.Parse(activation[3]), coordinated: true);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var viewModel = new MainViewModel();
            desktop.MainWindow = new MainWindow
            {
                DataContext = viewModel,
            };
            if (OperatingSystem.IsWindows())
            {
                var window = desktop.MainWindow;
                Program.Instance?.StartListening(() => Dispatcher.UIThread.Post(() =>
                {
                    if (!window.IsVisible) window.Show();
                    if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                    window.Activate();
                }));
            }
            if (System.OperatingSystem.IsWindows())
            {
                var encoderOsd = new EncoderOsdService(viewModel);
                desktop.MainWindow.Closed += (_, _) => encoderOsd.Dispose();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void StartIsolatedOmniRigTest(IClassicDesktopStyleApplicationLifetime desktop,
        string settingsDirectory, string libraryPath, Guid classId, bool coordinated)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        settingsDirectory = Path.GetFullPath(settingsDirectory);
        if (!Directory.Exists(settingsDirectory) || Directory.EnumerateFileSystemEntries(settingsDirectory).Any())
            throw new InvalidOperationException("The isolated COM test requires an empty settings directory.");
        libraryPath = Path.GetFullPath(libraryPath);
        if (!File.Exists(libraryPath)) throw new FileNotFoundException("Independent type library not found.", libraryPath);

        var viewModel = MainViewModel.CreateIsolatedComProbe(settingsDirectory);
        OmniRigLocalServer host;
        EventWaitHandle? stop = null;
        try
        {
            if (coordinated)
            {
                stop = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\FTX1Control-ComProbe-{classId:N}.stop");
                stop.Reset();
            }
            host = new OmniRigLocalServer(classId, () =>
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                OmniRigTypeInfoDispatch.VerifyActivationContextForTesting();
                var server = viewModel.CreateOmniRigServer();
                server.EnableTypeInformationForTesting(libraryPath);
                return server;
            });
        }
        catch
        {
            stop?.Dispose();
            viewModel.Dispose();
            throw;
        }
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.Exit += (_, _) =>
        {
            try
            {
                try
                {
                    if (OperatingSystem.IsWindows() && coordinated) Program.Instance?.SetHostReady(false);
                }
                finally { if (OperatingSystem.IsWindows()) host.Dispose(); }
            }
            finally { viewModel.Dispose(); }
        };
        var shutdown = new Thread(() =>
        {
            if (stop is null) Console.In.ReadLine();
            else
            {
                using (stop) stop.WaitOne();
            }
            Dispatcher.UIThread.Post(() => desktop.Shutdown());
        }) { IsBackground = true, Name = "Isolated COM test shutdown" };
        shutdown.Start();
        if (coordinated) Program.Instance!.SetHostReady(true);
        Console.WriteLine("READY isolated application COM host");
    }
}