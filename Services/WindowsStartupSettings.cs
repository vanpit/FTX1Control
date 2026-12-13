using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace FTX1Control.Services;

internal interface IStartupRegistry
{
    bool IsEnabled();
    void SetEnabled(bool enabled, string? command);
}

internal sealed class WindowsStartupRegistry : IStartupRegistry
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FTX1Control";
    private readonly string _keyPath;

    internal WindowsStartupRegistry(string keyPath = RunKey) => _keyPath = keyPath;

    public bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows startup is only available on Windows.");
        using var key = Registry.CurrentUser.OpenSubKey(_keyPath);
        return key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not null;
    }

    public void SetEnabled(bool enabled, string? command)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows startup is only available on Windows.");
        using var key = enabled
            ? Registry.CurrentUser.CreateSubKey(_keyPath, writable: true)
            : Registry.CurrentUser.OpenSubKey(_keyPath, writable: true);
        if (enabled)
            (key ?? throw new InvalidOperationException("Unable to open the Run registry key."))
                .SetValue(ValueName, command!, RegistryValueKind.String);
        else
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

public sealed class WindowsStartupSettings : INotifyPropertyChanged
{
    private readonly IStartupRegistry _registry;
    private readonly Func<string?> _executablePath;
    private bool _isEnabled;
    private bool _canEdit;
    private string _error = string.Empty;

    internal WindowsStartupSettings(IStartupRegistry registry, Func<string?> executablePath)
    {
        _registry = registry;
        _executablePath = executablePath;
        Refresh();
    }

    internal static WindowsStartupSettings CreateDefault() =>
        new(new WindowsStartupRegistry(), () => Environment.ProcessPath);

    public event PropertyChangedEventHandler? PropertyChanged;
    public bool CanEdit => _canEdit;
    public string Error => _error;
    public bool HasError => _error.Length != 0;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (!_canEdit)
                return;
            string error = string.Empty;
            try
            {
                string? command = null;
                if (value)
                {
                    var path = _executablePath();
                    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
                        || path.Contains('"') || Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Executable path is unavailable or invalid.");
                    command = $"\"{path}\"";
                }
                _registry.SetEnabled(value, command);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                Trace.TraceError($"Unable to change Windows startup: {exception}");
                error = exception.Message;
            }
            ReadState(error);
            // The checkbox may already contain the attempted value, even if the write failed.
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
        }
    }

    public void Refresh() => ReadState(string.Empty);

    private void ReadState(string previousError)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows startup is only available on Windows.");
            _isEnabled = _registry.IsEnabled();
            _canEdit = true;
            _error = previousError;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Trace.TraceError($"Unable to read Windows startup: {exception}");
            _canEdit = false;
            _error = previousError.Length == 0 ? exception.Message : $"{previousError} ({exception.Message})";
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanEdit)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Error)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasError)));
    }
}
