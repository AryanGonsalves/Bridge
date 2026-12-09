using System.Text.Json;

namespace Bridge.Windows;

/// <summary>User settings, stored next to the identity in %LOCALAPPDATA%\Bridge\settings.json.</summary>
internal sealed class AppSettings
{
    public bool SyncClipboardToPhone { get; set; } = true;
    public bool SyncClipboardFromPhone { get; set; } = true;
    public bool AutoAcceptFiles { get; set; }
    public bool OpenLinksAutomatically { get; set; } = true;
    public bool ShowClipboardNotifications { get; set; }
    public string? SaveDirectory { get; set; }

    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bridge");

    public string EffectiveSaveDirectory => string.IsNullOrWhiteSpace(SaveDirectory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Bridge")
        : SaveDirectory;

    private static string FilePath => Path.Combine(DataDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Error("Could not read settings; using defaults", ex);
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Could not save settings", ex);
        }
    }
}

/// <summary>Plain text log at %LOCALAPPDATA%\Bridge\logs\bridge.log, rolled at 2 MB.</summary>
internal static class AppLog
{
    private static readonly object Gate = new();
    private static string LogPath => Path.Combine(AppSettings.DataDirectory, "logs", "bridge.log");

    public static void Info(string message) => Write("INFO", message);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}: {ex}");

    public static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                    File.Move(LogPath, LogPath + ".1", overwrite: true);
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}");
            }
        }
        catch (IOException)
        {
            // Logging must never take the app down.
        }
    }

    public static string Folder => Path.GetDirectoryName(LogPath)!;
}

/// <summary>Routes ASP.NET Core and Bridge.Net logs into <see cref="AppLog"/>.</summary>
internal sealed class AppLogProvider : Microsoft.Extensions.Logging.ILoggerProvider
{
    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Logger(categoryName);
    public void Dispose() { }

    private sealed class Logger(string category) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) =>
            logLevel >= (category.StartsWith("Microsoft", StringComparison.Ordinal)
                ? Microsoft.Extensions.Logging.LogLevel.Warning
                : Microsoft.Extensions.Logging.LogLevel.Information);

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            AppLog.Write(logLevel.ToString().ToUpperInvariant(), $"[{category}] {formatter(state, exception)}{(exception is null ? "" : " " + exception)}");
        }
    }
}
