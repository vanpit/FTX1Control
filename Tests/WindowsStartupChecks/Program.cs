using System;
using System.Collections.Generic;
using System.IO;
using FTX1Control.Services;
using Microsoft.Win32;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("These checks require Windows.");
    return 1;
}

var keyPath = @"Software\FTX1ControlTests\Startup-" + Guid.NewGuid().ToString("N");
try
{
    var registry = new WindowsStartupRegistry(keyPath);
    const string executable = @"C:\Program Files\FTX1 Control\FTX1Control.exe";
    var settings = new WindowsStartupSettings(registry, () => executable);
    Check(!settings.IsEnabled && settings.CanEdit, "missing entry defaults to disabled");
    settings.IsEnabled = false;
    using (var missing = Registry.CurrentUser.OpenSubKey(keyPath))
        Check(missing is null, "disabling does not create a key");

    using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
        key.SetValue("OtherApplication", "keep");
    settings.IsEnabled = true;
    using (var key = Registry.CurrentUser.OpenSubKey(keyPath)!)
    {
        Check((string?)key.GetValue("FTX1Control") == "\"" + executable + "\"", "executable is quoted");
        Check(key.GetValueKind("FTX1Control") == RegistryValueKind.String, "entry uses REG_SZ");
    }
    Check(settings.IsEnabled && !settings.HasError, "enabled reflects the registry");
    settings.IsEnabled = false;
    using (var key = Registry.CurrentUser.OpenSubKey(keyPath)!)
    {
        Check(key.GetValue("FTX1Control") is null, "entry removed");
        Check((string?)key.GetValue("OtherApplication") == "keep", "other entries preserved");
    }
    using (var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: true)!)
        key.SetValue("FTX1Control", "\"C:\\old location\\FTX1Control.exe\"");
    settings.Refresh();
    Check(settings.IsEnabled, "refresh detects external registry changes");

    var fake = new FakeRegistry();
    var state = new WindowsStartupSettings(fake, () => executable);
    var notifications = new List<string?>();
    state.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
    fake.FailWrite = true;
    state.IsEnabled = true;
    Check(!state.IsEnabled && state.CanEdit && state.HasError, "failed write restores registry state and reports error");
    Check(notifications.Contains(nameof(state.IsEnabled)), "failed write notifies checkbox to revert");
    fake.FailWrite = false;
    state.IsEnabled = true;
    Check(state.IsEnabled && !state.HasError, "successful retry clears error");
    fake.FailRead = true;
    state.Refresh();
    Check(!state.CanEdit && state.HasError, "failed read disables editing and reports error");
    fake.FailRead = false;
    state.Refresh();
    Check(state.CanEdit && state.IsEnabled && !state.HasError, "refresh recovers after read failure");
    var invalid = new WindowsStartupSettings(new FakeRegistry(), () => @"C:\Program Files\dotnet\dotnet.exe");
    invalid.IsEnabled = true;
    Check(!invalid.IsEnabled && invalid.HasError, "dotnet host is never registered as the application");
    var relative = new WindowsStartupSettings(new FakeRegistry(), () => @"relative\app.exe");
    relative.IsEnabled = true;
    Check(!relative.IsEnabled && relative.HasError, "relative executable paths are rejected");
    var quoted = new WindowsStartupSettings(new FakeRegistry(), () => "C:\\invalid\"path\\app.exe");
    quoted.IsEnabled = true;
    Check(!quoted.IsEnabled && quoted.HasError, "embedded quotes are rejected");
    Console.WriteLine("Windows startup checks passed.");
    return 0;
}
finally
{
    Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new Exception("FAIL: " + message);
}

sealed class FakeRegistry : IStartupRegistry
{
    public bool Enabled;
    public bool FailRead;
    public bool FailWrite;
    public bool IsEnabled() => FailRead ? throw new IOException("read failed") : Enabled;
    public void SetEnabled(bool enabled, string? command)
    {
        if (FailWrite) throw new UnauthorizedAccessException("write failed");
        Enabled = enabled;
    }
}
