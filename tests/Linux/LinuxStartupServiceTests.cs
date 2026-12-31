using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Linux.Services;

namespace OpenQCY.Linux.Tests;

[TestClass]
public sealed class LinuxStartupServiceTests
{
    [TestMethod]
    public void BuildDesktopEntryGeneratesValidXdgAutostartFile()
    {
        var content = LinuxStartupService.BuildDesktopEntry("/usr/bin/openqcy-desktop");

        StringAssert.Contains(content, "[Desktop Entry]");
        StringAssert.Contains(content, "Exec=/usr/bin/openqcy-desktop --startup");
        StringAssert.Contains(content, "Icon=openqcy-desktop");
        StringAssert.Contains(content, "X-GNOME-Autostart-enabled=true");
    }

    [TestMethod]
    public void BuildDesktopEntryQuotesExecutablePathsContainingSpaces()
    {
        var content = LinuxStartupService.BuildDesktopEntry("/opt/OpenQCY Desktop/OpenQCY.Desktop");

        StringAssert.Contains(content, "Exec=\"/opt/OpenQCY Desktop/OpenQCY.Desktop\" --startup");
    }

    [TestMethod]
    public void BuildDesktopEntryRejectsControlCharacters()
    {
        Assert.Throws<ArgumentException>(() => LinuxStartupService.BuildDesktopEntry("/usr/bin/openqcy\n--bad"));
        Assert.Throws<ArgumentException>(() => LinuxStartupService.BuildDesktopEntry("/usr/bin/\"openqcy\""));
    }

    [TestMethod]
    public void IsStartupLaunchDetectsStartupFlagCaseInsensitively()
    {
        Assert.IsTrue(LinuxStartupService.IsStartupLaunch(["openqcy-desktop", "--startup"]));
        Assert.IsTrue(LinuxStartupService.IsStartupLaunch(["openqcy-desktop", "--STARTUP"]));
        Assert.IsFalse(LinuxStartupService.IsStartupLaunch(["openqcy-desktop"]));
        Assert.IsFalse(LinuxStartupService.IsStartupLaunch(["--startup"]));
    }

    [TestMethod]
    public void SetEnabledCreatesAndDeletesAutostartDesktopFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"openqcy-autostart-{Guid.NewGuid():N}");
        try
        {
            var service = new LinuxStartupService(tempDir, () => "/usr/bin/openqcy-desktop");
            Assert.IsFalse(service.IsEnabled);

            service.SetEnabled(true);
            Assert.IsTrue(service.IsEnabled);
            Assert.IsTrue(File.Exists(service.DesktopFilePath));
            StringAssert.Contains(File.ReadAllText(service.DesktopFilePath), "Exec=/usr/bin/openqcy-desktop --startup");

            service.SetEnabled(false);
            Assert.IsFalse(service.IsEnabled);
            Assert.IsFalse(File.Exists(service.DesktopFilePath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
