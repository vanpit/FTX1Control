using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using FTX1Control.ViewModels;
using FTX1Control.Views;

internal static class ApplicationShutdownRegressionChecks
{
    internal static void Run()
    {
        RunScenario(fromTray: false, hiddenWindow: false);
        RunScenario(fromTray: true, hiddenWindow: true);
        RunScenario(fromTray: true, hiddenWindow: true, shutdownCallbackThrows: true);
        RunRepeatedHideAndRestoreScenario();
        RunCloseToSystemTrayDisabledScenario();
        RunOperatingSystemShutdownScenario();
        Console.WriteLine("Application shutdown path checks passed.");
    }

    private static void RunRepeatedHideAndRestoreScenario()
    {
        var settingsDirectory = Path.Combine(Path.GetTempPath(), "FTX1Control-hide-" + Guid.NewGuid().ToString("N"));
        var model = MainViewModel.CreateIsolatedComProbe(settingsDirectory);
        var window = new MainWindow(Path.Combine(settingsDirectory, "window-position.txt"))
            { DataContext = model, IsolatedProbe = false };
        var shutdownStartingCalls = 0;
        var closed = false;
        window.ShutdownStarting = () => shutdownStartingCalls++;
        window.Closed += (_, _) => closed = true;

        try
        {
            window.Show();
            var closeCore = typeof(MainWindow).GetMethod("CloseCore", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("The Avalonia window close hook was unavailable.");
            for (var cycle = 0; cycle < 3; cycle++)
            {
                var expectedPosition = new PixelPoint(120 + cycle * 40, 180 + cycle * 25);
                window.Position = expectedPosition;
                closeCore.Invoke(window, new object[] { WindowCloseReason.WindowClosing, cycle == 1, false });
                Assert(!window.IsVisible && !window.ShowInTaskbar,
                    "Closing the main window did not hide it from the taskbar and leave the tray icon available.");
                Assert(!(bool)typeof(MainViewModel)
                        .GetField("_isDisposed", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(model)!
                    && shutdownStartingCalls == 0 && !closed,
                    "Hiding the main window stopped application services or closed the application.");

                window.RestoreFromSystemTray();
                Assert(window.IsVisible && window.ShowInTaskbar && window.WindowState == WindowState.Normal,
                    "Repeated tray activation did not restore the main window.");
                Assert(window.Position == expectedPosition,
                    $"Tray restore changed the window position: expected {expectedPosition}, actual {window.Position}.");
            }
        }
        finally
        {
            model.Dispose();
            if (Directory.Exists(settingsDirectory))
                Directory.Delete(settingsDirectory, recursive: true);
        }
    }

    private static void RunOperatingSystemShutdownScenario()
    {
        var settingsDirectory = Path.Combine(Path.GetTempPath(), "FTX1Control-os-shutdown-" + Guid.NewGuid().ToString("N"));
        var model = MainViewModel.CreateIsolatedComProbe(settingsDirectory);
        var window = new MainWindow { DataContext = model, IsolatedProbe = true };
        var shutdownStartingCalls = 0;
        var closed = false;
        window.ShutdownStarting = () => shutdownStartingCalls++;
        window.Closed += (_, _) => closed = true;

        try
        {
            window.Show();
            var closeCore = typeof(MainWindow).GetMethod("CloseCore", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("The Avalonia window close hook was unavailable.");
            closeCore.Invoke(window, new object[] { WindowCloseReason.OSShutdown, false, false });
            Assert(closed && shutdownStartingCalls == 1
                && (bool)typeof(MainViewModel)
                    .GetField("_isDisposed", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(model)!,
                "The operating-system shutdown request was blocked or failed to dispose application services.");
        }
        finally
        {
            if (!closed)
                model.Dispose();
            if (Directory.Exists(settingsDirectory))
                Directory.Delete(settingsDirectory, recursive: true);
        }
    }

    private static void RunCloseToSystemTrayDisabledScenario()
    {
        var settingsDirectory = Path.Combine(Path.GetTempPath(), "FTX1Control-close-setting-" + Guid.NewGuid().ToString("N"));
        var model = MainViewModel.CreateIsolatedComProbe(settingsDirectory);
        model.CloseToSystemTray = false;
        var lifecycle = (SemaphoreSlim)typeof(MainViewModel)
            .GetField("_localApiLifecycle", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(model)!;
        var window = new MainWindow(Path.Combine(settingsDirectory, "window-position.txt"))
            { DataContext = model, IsolatedProbe = false };
        var shutdownStartingCalls = 0;
        var closed = false;
        window.ShutdownStarting = () => shutdownStartingCalls++;
        window.Closed += (_, _) => closed = true;
        lifecycle.Wait();

        try
        {
            window.Show();
            var closeCore = typeof(MainWindow).GetMethod("CloseCore", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("The Avalonia window close hook was unavailable.");
            closeCore.Invoke(window, new object[] { WindowCloseReason.WindowClosing, false, false });
            Assert(window.IsVisible && shutdownStartingCalls == 1 && !closed,
                "Disabling close-to-tray did not run the graceful application shutdown.");

            lifecycle.Release();
            PumpUntil(() => closed, "The close button did not exit after disabling close-to-tray.");
            Assert((bool)typeof(MainViewModel)
                    .GetField("_isDisposed", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(model)!,
                "Disabling close-to-tray did not dispose application services.");
        }
        finally
        {
            if (lifecycle.CurrentCount == 0)
                lifecycle.Release();
            if (!closed)
                model.Dispose();
            if (Directory.Exists(settingsDirectory))
                Directory.Delete(settingsDirectory, recursive: true);
        }
    }

    private static void RunScenario(bool fromTray, bool hiddenWindow, bool shutdownCallbackThrows = false)
    {
        var settingsDirectory = Path.Combine(Path.GetTempPath(), "FTX1Control-shutdown-" + Guid.NewGuid().ToString("N"));
        var model = MainViewModel.CreateIsolatedComProbe(settingsDirectory);
        var lifecycle = (SemaphoreSlim)typeof(MainViewModel)
            .GetField("_localApiLifecycle", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(model)!;
        var window = new MainWindow { DataContext = model, IsolatedProbe = true };
        var shutdownStartingCalls = 0;
        var closed = false;
        window.ShutdownStarting = () =>
        {
            shutdownStartingCalls++;
            if (shutdownCallbackThrows)
                throw new InvalidOperationException("Simulated host shutdown failure.");
        };
        window.Closed += (_, _) => closed = true;
        lifecycle.Wait();

        try
        {
            window.Show();
            if (hiddenWindow)
                window.Hide();
            Assert(window.IsVisible != hiddenWindow, "The shutdown scenario did not establish its expected window visibility.");

            if (fromTray)
                window.RequestExitFromSystemTray();
            else
                window.Close();

            window.Close();
            Assert(!closed && shutdownStartingCalls == 1,
                "A repeated close bypassed or duplicated the pending shutdown sequence.");

            lifecycle.Release();
            PumpUntil(() => closed, "The window did not close after asynchronous service shutdown completed.");
            Assert((bool)typeof(MainViewModel)
                    .GetField("_isDisposed", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(model)!
                && shutdownStartingCalls == 1,
                "The window closed before service disposal completed or shutdown ran more than once.");
        }
        finally
        {
            if (lifecycle.CurrentCount == 0)
                lifecycle.Release();
            if (!closed)
            {
                var deadline = Stopwatch.StartNew();
                while (!closed && deadline.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(5);
                }
            }
            if (!closed)
                model.Dispose();
            if (Directory.Exists(settingsDirectory))
                Directory.Delete(settingsDirectory, recursive: true);
        }
    }

    private static void PumpUntil(Func<bool> condition, string message)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition() && deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Assert(condition(), message);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
