using System;
using System.Diagnostics;
using System.IO;
using System.Security;

namespace FTX1Control.Services;

internal sealed class CloseAfterPowerOffSettingsStore
{
    private readonly string _path;

    public CloseAfterPowerOffSettingsStore(string path) => _path = path;

    public static CloseAfterPowerOffSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control",
        "close-after-power-off.txt"));

    public bool Load()
    {
        string text;
        try
        {
            text = File.ReadAllText(_path);
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }

        if (!bool.TryParse(text, out var value))
        {
            throw new InvalidDataException("Invalid saved close-after-power-off setting.");
        }

        return value;
    }

    public void Save(bool value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, value.ToString());
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError($"Unable to remove temporary close-after-power-off settings: {exception}");
            }
        }
    }
}
