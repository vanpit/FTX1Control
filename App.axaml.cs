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
                StartIsolatedOmniRigTest(desktop, args[1], args[2]);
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
        string settingsDirectory, string libraryPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        settingsDirectory = Path.GetFullPath(settingsDirectory);
        if (!Directory.Exists(settingsDirectory) || Directory.EnumerateFileSystemEntries(settingsDirectory).Any())
            throw new InvalidOperationException("The isolated COM test requires an empty settings directory.");
        libraryPath = Path.GetFullPath(libraryPath);
        if (!File.Exists(libraryPath)) throw new FileNotFoundException("Independent type library not found.", libraryPath);

        var viewModel = MainViewModel.CreateIsolatedComProbe(settingsDirectory);
        OmniRigLocalServer host;
        try
        {
            host = new OmniRigLocalServer(new Guid("F1DAAF13-692C-4D09-A1BD-89B31C24C4E1"), () =>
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
            viewModel.Dispose();
            throw;
        }
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.Exit += (_, _) =>
        {
            try
            {
                if (OperatingSystem.IsWindows()) host.Dispose();
            }
            finally { viewModel.Dispose(); }
        };
        var shutdown = new Thread(() =>
        {
            Console.In.ReadLine();
            Dispatcher.UIThread.Post(() => desktop.Shutdown());
        }) { IsBackground = true, Name = "Isolated COM test shutdown" };
        shutdown.Start();
        Console.WriteLine("READY isolated application COM host");
    }
}