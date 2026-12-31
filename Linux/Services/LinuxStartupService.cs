namespace OpenQCY_Desktop.Linux.Services;

public sealed class LinuxStartupService
{
    public const string StartupArgument = "--startup";
    private const string DesktopFileName = "openqcy-desktop.desktop";

    private readonly string _autostartDirectory;
    private readonly Func<string> _executablePathProvider;

    public LinuxStartupService(string? autostartDirectory = null, Func<string>? executablePathProvider = null)
    {
        _autostartDirectory = autostartDirectory ?? GetDefaultAutostartDirectory();
        _executablePathProvider = executablePathProvider ?? ResolveExecutablePath;
    }

    public string DesktopFilePath => Path.Combine(_autostartDirectory, DesktopFileName);

    public bool IsEnabled => File.Exists(DesktopFilePath);

    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            Directory.CreateDirectory(_autostartDirectory);
            File.WriteAllText(DesktopFilePath, BuildDesktopEntry(_executablePathProvider()));
        }
        else if (File.Exists(DesktopFilePath))
        {
            File.Delete(DesktopFilePath);
        }
    }

    public static bool IsStartupLaunch(IReadOnlyList<string> commandLineArguments) =>
        commandLineArguments
            .Skip(1)
            .Any(argument => string.Equals(argument, StartupArgument, StringComparison.OrdinalIgnoreCase));

    public static string BuildDesktopEntry(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (executablePath.Contains('"') || executablePath.Contains('\n') || executablePath.Contains('\r'))
        {
            throw new ArgumentException("The application path contains unsupported characters.", nameof(executablePath));
        }

        var execCommand = executablePath.Contains(' ')
            ? $"\"{executablePath}\" {StartupArgument}"
            : $"{executablePath} {StartupArgument}";

        return $"""
            [Desktop Entry]
            Type=Application
            Name=OpenQCY Desktop
            Comment=Open-source controller for QCY MeloBuds earbuds
            Exec={execCommand}
            Icon=openqcy-desktop
            Terminal=false
            Categories=Audio;AudioVideo;Utility;Settings;
            X-GNOME-Autostart-enabled=true
            """;
    }

    private static string GetDefaultAutostartDirectory()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = string.IsNullOrWhiteSpace(configHome)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
            : configHome;
        return Path.Combine(baseDir, "autostart");
    }

    private static string ResolveExecutablePath()
    {
        const string packagedLauncher = "/usr/bin/openqcy-desktop";
        if (File.Exists(packagedLauncher))
        {
            return packagedLauncher;
        }

        return Environment.ProcessPath
            ?? throw new InvalidOperationException("The OpenQCY Desktop executable path is unavailable.");
    }
}
