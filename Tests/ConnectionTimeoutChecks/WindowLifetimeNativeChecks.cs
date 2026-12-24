using System;
using System.Diagnostics;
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
            bool resetCheck = Array.Exists(desktop.Args!, arg => arg == "--reset-position");
            var initialPosition = Array.Exists(desktop.Args!, arg => arg == "--removed-monitor")
                ? "1000000,200" : "-32000,-32000";
            File.WriteAllText(positionPath, resetCheck ? initialPosition : "350,220");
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
                else if (resetCheck)
                {
                    var origin = window.Screens.Primary!.WorkingArea.Position;
                    Assert(File.ReadAllText(positionPath) == $"{origin.X + 60},{origin.Y + 70}",
                        "Minimized exit lost the last normal position.");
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
                        if (resetCheck)
                        {
                            var origin = window.Screens.Primary!.WorkingArea.Position;
                            Assert(window.Position == origin && File.ReadAllText(positionPath) == $"{origin.X},{origin.Y}",
                                "Unreachable startup position was not repaired.");
                            window.Position = origin + new PixelPoint(35, 40);
                            window.WindowState = WindowState.Minimized;
                            Dispatcher.UIThread.Post(() =>
                            {
                                window.ResetWindowPosition();
                                Assert(window.WindowState == WindowState.Normal && window.IsVisible && window.Position == origin,
                                    "Reset did not restore the minimized window.");
                                window.Position = origin + new PixelPoint(60, 70);
                                window.WindowState = WindowState.Minimized;
                                Dispatcher.UIThread.Post(window.RequestExitFromSystemTray);
                            });
                            return;
                        }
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
                        Assert((bool)typeof(EncoderKeyboardStateTracker).GetField("_sessionNotificationsRegistered",
                            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!,
                            "Windows session notifications were not registered while the main window was hidden.");
                        var hookField = typeof(EncoderKeyboardStateTracker).GetField("_windowProcedureHook",
                            BindingFlags.Static | BindingFlags.NonPublic)!;
                        var keyboardHook = (Win32Properties.CustomWndProcHookCallback)hookField.GetValue(null)!;
                        using (var traceOutput = new StringWriter())
                        using (var traceListener = new TextWriterTraceListener(traceOutput))
                        {
                            Trace.Listeners.Add(traceListener);
                            try
                            {
                                var handled = false;
                                keyboardHook(handle, 0x02B1, new IntPtr(8), IntPtr.Zero, ref handled);
                                Assert((bool)typeof(EncoderKeyboardStateTracker).GetField("_isRegistered",
                                    BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!,
                                    "Keyboard input was not restored after a simulated Windows session unlock.");
                                Assert(ReferenceEquals(keyboardHook, hookField.GetValue(null)),
                                    "The keyboard window hook was replaced during session recovery.");
                                Trace.Flush();
                                Assert(traceOutput.ToString().Contains("Attempting to restore background keyboard input after Windows session change 8."),
                                    "The session recovery attempt was not logged.");

                                keyboardHook(handle, 0x0218, new IntPtr(0x0012), IntPtr.Zero, ref handled);
                                Assert((bool)typeof(EncoderKeyboardStateTracker).GetField("_isRegistered",
                                    BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!,
                                    "Keyboard input was not restored after a simulated power resume.");
                                Assert(ReferenceEquals(keyboardHook, hookField.GetValue(null)),
                                    "The keyboard window hook was replaced during power recovery.");
                                Trace.Flush();
                                Assert(traceOutput.ToString().Contains("Attempting to restore background keyboard input after Windows power resume 18."),
                                    "The power recovery attempt was not logged.");
                            }
                            finally
                            {
                                Trace.Listeners.Remove(traceListener);
                            }
                        }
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
