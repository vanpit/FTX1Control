using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using Avalonia.Threading;
using FTX1Control.ViewModels;
using FTX1Control.Views;

internal static class ApplicationShutdownRegressionChecks
{
    internal static void Run()
    {
        RunScenario(fromTray: false, hiddenWindow: false);
        RunScenario(fromTray: true, hiddenWindow: true);
        Console.WriteLine("Application shutdown path checks passed.");
    }

    private static void RunScenario(bool fromTray, bool hiddenWindow)
    {
        var settingsDirectory = Path.Combine(Path.GetTempPath(), "FTX1Control-shutdown-" + Guid.NewGuid().ToString("N"));
        var model = MainViewModel.CreateIsolatedComProbe(settingsDirectory);
        var lifecycle = (SemaphoreSlim)typeof(MainViewModel)
            .GetField("_localApiLifecycle", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(model)!;
        var window = new MainWindow { DataContext = model, IsolatedProbe = true };
        var shutdownStartingCalls = 0;
        var closed = false;
        window.ShutdownStarting = () => shutdownStartingCalls++;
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
