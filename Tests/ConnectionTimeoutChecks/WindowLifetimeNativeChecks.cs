using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using FTX1Control.Views;

internal static class WindowLifetimeNativeChecks
{
    public sealed class TestApp : FTX1Control.App
    {
        public override void OnFrameworkInitializationCompleted()
        {
            var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
            var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-window-native-" + Guid.NewGuid().ToString("N"));
            var model = MainViewModel.CreateIsolatedComProbe(directory);
            model.AutoConnectRadio = false;
            model.MinimizeToSystemTray = true;
            var positionPath = Path.Combine(directory, "window-position.txt");
            Directory.CreateDirectory(directory);
            File.WriteAllText(positionPath, "350,220");
            var positionBefore = File.ReadAllBytes(positionPath);
            var window = new MainWindow(positionPath) { DataContext = model };
            var normalStart = Array.Exists(desktop.Args!, arg => arg == "--normal-start");
            FTX1Control.App.ConfigureInitialWindow(desktop, window, !normalStart, !normalStart);
            var handle = window.TryGetPlatformHandle()!.Handle;
            var shows = 0;
            var opens = 0;
            Win32Properties.CustomWndProcHookCallback hook =
                (IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (message == 0x18 && wParam != IntPtr.Zero)
                        shows++;
                    return IntPtr.Zero;
                };
            Win32Properties.AddWndProcHookCallback(window, hook);
            window.Opened += (_, _) => opens++;
            window.ShutdownStarting = () => { };
            window.Closed += (_, _) =>
            {
                if (Array.Exists(desktop.Args!, arg => arg == "--never-show"))
                {
                    var positionAfter = File.Exists(positionPath) ? File.ReadAllBytes(positionPath) : null;
                    Assert(positionAfter is not null && positionBefore.AsSpan().SequenceEqual(positionAfter),
                        "Closing the never-shown window changed its saved position.");
                }
                else if (!normalStart)
                {
                    Assert(File.ReadAllText(positionPath) == "410,265",
                        "Closing the minimized window saved an incorrect position.");
                }
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
                Console.WriteLine("Native tray startup and shutdown checks passed.");
                desktop.Shutdown();
            };
            window.InitializeBackgroundServices();

            var cycle = 0;
            void RunStep()
            {
                try
                {
                    if (cycle == 0)
                    {
                        if (normalStart)
                        {
                            Assert(window.IsVisible && IsWindowVisible(handle) && shows > 0 && opens == 1,
                                "The desktop lifetime did not show the normal-start window.");
                            window.IsolatedProbe = true;
                            window.RequestExitFromSystemTray();
                            return;
                        }
                        Assert(!window.IsVisible && !IsWindowVisible(handle) && shows == 0 && opens == 0,
                            "The main window was displayed during tray startup.");
                        Assert((bool)typeof(MainViewModel).GetField("_autoConnectStarted",
                            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!,
                            "CAT startup was not initialized while the window was hidden.");
                        Assert((bool)typeof(EncoderKeyboardStateTracker).GetField("_isRegistered",
                            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!,
                            "Background keyboard input was not registered before the first window display.");
                        if (Array.Exists(desktop.Args!, arg => arg == "--never-show"))
                        {
                            window.RequestExitFromSystemTray();
                            return;
                        }
                    }
                    else
                    {
                        Assert(!window.IsVisible && !IsWindowVisible(handle),
                            "The minimized window remained visible.");
                    }

                    if (cycle++ == 3)
                    {
                        window.RequestExitFromSystemTray();
                        return;
                    }

                    window.RestoreFromSystemTray();
                    Assert(window.IsVisible && IsWindowVisible(handle) && window.ShowInTaskbar
                        && window.WindowState == WindowState.Normal,
                        "The main window was not restored normally.");
                    window.Position = new PixelPoint(350 + cycle * 20, 220 + cycle * 15);
                    window.WindowState = WindowState.Minimized;
                    Dispatcher.UIThread.Post(RunStep);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    model.Dispose();
                    desktop.Shutdown(1);
                }
            }

            Dispatcher.UIThread.Post(RunStep);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
