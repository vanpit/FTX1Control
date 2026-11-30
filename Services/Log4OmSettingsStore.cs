using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.Json;

namespace FTX1Control.Services;

internal sealed record Log4OmSettings(string Host, int Port,
    int ReceivePort = Log4OmSettingsStore.DefaultReceivePort, bool ReceiveEnabled = false,
    int DisplayTimeoutSeconds = Log4OmSettingsStore.DefaultDisplayTimeoutSeconds);

internal sealed class Log4OmSettingsStore
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 2241;
    public const int DefaultReceivePort = 2242;
    public const int DefaultDisplayTimeoutSeconds = 10;
    public const int MaximumDisplayTimeoutSeconds = 86400;
    private readonly string _path;

    public Log4OmSettingsStore(string path) => _path = path;

    public static Log4OmSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control",
        "log4om.json"));

    public Log4OmSettings? Load()
    {
        string json;
        try
        {
            json = File.ReadAllText(_path);
        }
        catch (FileNotFoundException)
        {
            return new Log4OmSettings(DefaultHost, DefaultPort);
        }
        catch (DirectoryNotFoundException)
        {
            return new Log4OmSettings(DefaultHost, DefaultPort);
        }

        var settings = JsonSerializer.Deserialize<Log4OmSettings>(json);
        if (settings is not null && !IsValid(settings))
        {
            throw new InvalidDataException("Invalid saved Log4OM settings.");
        }

        return settings;
    }

    public static bool IsValid(Log4OmSettings settings) =>
        ((settings.Host == "" && settings.Port == 0)
        || (!string.IsNullOrWhiteSpace(settings.Host)
            && settings.Host == settings.Host.Trim()
            && Uri.CheckHostName(settings.Host) != UriHostNameType.Unknown
            && settings.Port is >= 1 and <= 65535))
        && settings.ReceivePort is >= 1 and <= 65535
        && settings.DisplayTimeoutSeconds is >= 1 and <= MaximumDisplayTimeoutSeconds;

    public void Save(Log4OmSettings? settings)
    {
        if (settings is not null && !IsValid(settings))
        {
            throw new ArgumentException("Invalid Log4OM settings.", nameof(settings));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings));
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
                Trace.TraceError($"Unable to remove temporary Log4OM settings: {exception}");
            }
        }
    }
}
