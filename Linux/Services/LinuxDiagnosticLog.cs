using System.Text.RegularExpressions;

namespace OpenQCY_Desktop.Linux.Services;

public sealed partial class LinuxDiagnosticLog
{
    private const long MaxLogBytes = 512 * 1024;
    private readonly object _sync = new();
    private readonly string _logFilePath;

    public LinuxDiagnosticLog(string? directory = null)
    {
        var baseDir = directory ?? GetDefaultLogDirectory();
        _logFilePath = Path.Combine(baseDir, "app.log");
    }

    public string LogFilePath => _logFilePath;

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message}: {exception.GetType().Name}: {exception.Message}");

    public void Write(string level, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var sanitized = RedactSensitiveData(message);
        var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{level}] {sanitized}{Environment.NewLine}";

        lock (_sync)
        {
            try
            {
                var dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length >= MaxLogBytes)
                {
                    var backupPath = _logFilePath + ".1";
                    File.Move(_logFilePath, backupPath, overwrite: true);
                }

                File.AppendAllText(_logFilePath, line);
            }
            catch
            {
                // Diagnostic logging must never break the application.
            }
        }
    }

    public static string RedactSensitiveData(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var redacted = MacAddressRegex().Replace(text, "XX:XX:XX:XX:XX:XX");
        return BluezDevicePathMacRegex().Replace(redacted, "dev_XX_XX_XX_XX_XX_XX");
    }

    private static string GetDefaultLogDirectory()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = string.IsNullOrWhiteSpace(configHome)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
            : configHome;
        return Path.Combine(baseDir, "openqcy-desktop");
    }

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex MacAddressRegex();

    [GeneratedRegex(@"dev_(?:[0-9A-Fa-f]{2}_){5}[0-9A-Fa-f]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex BluezDevicePathMacRegex();
}
