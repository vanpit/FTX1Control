using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;

namespace FTX1Control.Services;

internal sealed class SwrAlarmSettingsStore
{
    public const int DefaultTimeoutSeconds = 15;
    public const int MinimumTimeoutSeconds = 5;
    public const int MaximumTimeoutSeconds = 30;

    private readonly string _path;

    public SwrAlarmSettingsStore(string path) => _path = path;

    public static SwrAlarmSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control", "swr-alarm-timeout.txt"));

    public int Load()
    {
        string text;
        try { text = File.ReadAllText(_path); }
        catch (FileNotFoundException) { return DefaultTimeoutSeconds; }
        catch (DirectoryNotFoundException) { return DefaultTimeoutSeconds; }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            || seconds is < MinimumTimeoutSeconds or > MaximumTimeoutSeconds)
        {
            throw new InvalidDataException("Invalid saved SWR alarm timeout.");
        }

        return seconds;
    }

    public void Save(int seconds)
    {
        if (seconds is < MinimumTimeoutSeconds or > MaximumTimeoutSeconds)
            throw new ArgumentOutOfRangeException(nameof(seconds));

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, seconds.ToString(CultureInfo.InvariantCulture));
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError($"Unable to remove temporary SWR alarm settings: {exception}");
            }
        }
    }
}
