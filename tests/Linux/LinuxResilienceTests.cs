using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Linux.Services;

namespace OpenQCY.Linux.Tests;

[TestClass]
public sealed class LinuxResilienceTests
{
    [TestMethod]
    public void ParseMainConfDetectsKernelDefault420msWhenCommentedOut()
    {
        const string sample = """
            [General]
            ControllerMode = dual

            [LE]
            #MinConnectionInterval=
            #MaxConnectionInterval=
            #ConnectionSupervisionTimeout=400
            """;

        var status = BluezConfigDiagnostics.ParseMainConf(sample);

        Assert.IsTrue(status.ConfigFileFound);
        Assert.IsNull(status.SupervisionTimeoutUnits);
        Assert.AreEqual(420, status.EffectiveTimeoutMs);
        Assert.IsTrue(status.IsLowSupervisionTimeout);
    }

    [TestMethod]
    public void ParseMainConfReadsLeSupervisionTimeoutIn10MsUnits()
    {
        const string sample = """
            [General]
            ConnectionSupervisionTimeout=500

            [LE]
            ConnectionSupervisionTimeout = 400 # 4 seconds
            """;

        var status = BluezConfigDiagnostics.ParseMainConf(sample);

        Assert.AreEqual(400, status.SupervisionTimeoutUnits);
        Assert.AreEqual(4000, status.EffectiveTimeoutMs);
        Assert.IsFalse(status.IsLowSupervisionTimeout);
    }

    [TestMethod]
    public void ParseMainConfIgnoresSettingOutsideLeSection()
    {
        const string sample = """
            [General]
            ConnectionSupervisionTimeout=400

            [GATT]
            Cache = always
            """;

        var status = BluezConfigDiagnostics.ParseMainConf(sample);

        Assert.IsNull(status.SupervisionTimeoutUnits);
        Assert.AreEqual(420, status.EffectiveTimeoutMs);
        Assert.IsTrue(status.IsLowSupervisionTimeout);
    }

    [TestMethod]
    public void ReconnectPolicyBacksOffAndPausesAfterThreeRapidUnexpectedDrops()
    {
        var policy = new LinuxReconnectPolicy();
        var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);

        policy.RecordConnected(t0);
        var d1 = policy.RecordDisconnect(t0.AddSeconds(2), isIntentionalRestart: false);
        Assert.IsTrue(d1.ShouldReconnect);
        Assert.IsFalse(d1.PausedDueToInstability);
        Assert.AreEqual(TimeSpan.FromSeconds(8), d1.Delays[0]);

        policy.RecordConnected(t0.AddSeconds(12));
        var d2 = policy.RecordDisconnect(t0.AddSeconds(14), isIntentionalRestart: false);
        Assert.IsTrue(d2.ShouldReconnect);
        Assert.IsFalse(d2.PausedDueToInstability);
        Assert.AreEqual(TimeSpan.FromSeconds(20), d2.Delays[0]);

        policy.RecordConnected(t0.AddSeconds(36));
        var d3 = policy.RecordDisconnect(t0.AddSeconds(40), isIntentionalRestart: false);
        Assert.IsFalse(d3.ShouldReconnect);
        Assert.IsTrue(d3.PausedDueToInstability);
        Assert.IsTrue(policy.IsAutoReconnectPaused);
        Assert.IsFalse(policy.CanRunBackgroundAutoReconnect(t0.AddMinutes(10)));

        policy.ResetForUserAction();
        Assert.IsFalse(policy.IsAutoReconnectPaused);
        Assert.AreEqual(0, policy.ConsecutiveUnstableDrops);
    }

    [TestMethod]
    public void ReconnectPolicyDoesNotCountIntentionalRestartTowardInstability()
    {
        var policy = new LinuxReconnectPolicy();
        var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);

        policy.RecordConnected(t0);
        var decision = policy.RecordDisconnect(t0.AddSeconds(2), isIntentionalRestart: true);

        Assert.IsTrue(decision.ShouldReconnect);
        Assert.IsFalse(decision.PausedDueToInstability);
        Assert.AreEqual(3, decision.Delays.Length);
        Assert.AreEqual(0, policy.ConsecutiveUnstableDrops);
        Assert.IsFalse(policy.IsAutoReconnectPaused);
    }

    [TestMethod]
    public void ReconnectPolicyResetsConsecutiveDropsAfterStableConnection()
    {
        var policy = new LinuxReconnectPolicy();
        var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);

        policy.RecordConnected(t0);
        _ = policy.RecordDisconnect(t0.AddSeconds(3), isIntentionalRestart: false);
        Assert.AreEqual(1, policy.ConsecutiveUnstableDrops);

        policy.RecordConnected(t0.AddSeconds(15));
        var afterStable = policy.RecordDisconnect(t0.AddSeconds(120), isIntentionalRestart: false);

        Assert.IsTrue(afterStable.ShouldReconnect);
        Assert.AreEqual(1, policy.ConsecutiveUnstableDrops);
        Assert.AreEqual(TimeSpan.FromSeconds(8), afterStable.Delays[0]);
    }

    [TestMethod]
    public void ReconnectPolicyCountsHandshakeFailuresTowardPause()
    {
        var policy = new LinuxReconnectPolicy();
        var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);

        _ = policy.RecordHandshakeFailure(t0);
        _ = policy.RecordHandshakeFailure(t0.AddSeconds(10));
        var third = policy.RecordHandshakeFailure(t0.AddSeconds(32));

        Assert.IsTrue(third.PausedDueToInstability);
        Assert.IsTrue(policy.IsAutoReconnectPaused);
    }

    [TestMethod]
    public void ReconnectPolicyPausesOnDropsSpaced45SecondsApartWithinInstabilityWindow()
    {
        var policy = new LinuxReconnectPolicy();
        var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);

        policy.RecordConnected(t0);
        var d1 = policy.RecordDisconnect(t0.AddSeconds(45), isIntentionalRestart: false);
        Assert.IsTrue(d1.ShouldReconnect);
        Assert.IsFalse(d1.PausedDueToInstability);

        policy.RecordConnected(t0.AddSeconds(60));
        var d2 = policy.RecordDisconnect(t0.AddSeconds(105), isIntentionalRestart: false);
        Assert.IsTrue(d2.ShouldReconnect);
        Assert.IsFalse(d2.PausedDueToInstability);
        Assert.AreEqual(2, policy.ConsecutiveUnstableDrops);

        policy.RecordConnected(t0.AddSeconds(120));
        var d3 = policy.RecordDisconnect(t0.AddSeconds(165), isIntentionalRestart: false);
        Assert.IsFalse(d3.ShouldReconnect);
        Assert.IsTrue(d3.PausedDueToInstability);
        Assert.IsTrue(policy.IsAutoReconnectPaused);
    }

    [TestMethod]
    public void ReconnectPolicyTracksConnectFailuresWithCooldownAndPause()
    {
        var policy = new LinuxReconnectPolicy();
        var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);

        var f1 = policy.RecordConnectFailure(t0);
        Assert.IsFalse(f1.PausedDueToInstability);
        Assert.IsFalse(policy.CanRunBackgroundAutoReconnect(t0.AddSeconds(30)));
        Assert.IsTrue(policy.CanRunBackgroundAutoReconnect(t0.AddSeconds(60)));

        var f2 = policy.RecordConnectFailure(t0.AddSeconds(65));
        Assert.IsFalse(f2.PausedDueToInstability);
        Assert.IsFalse(policy.CanRunBackgroundAutoReconnect(t0.AddSeconds(95)));

        var f3 = policy.RecordConnectFailure(t0.AddSeconds(130));
        Assert.IsTrue(f3.PausedDueToInstability);
        Assert.IsFalse(f3.ShouldReconnect);
        Assert.IsTrue(policy.IsAutoReconnectPaused);
        Assert.IsFalse(policy.CanRunBackgroundAutoReconnect(t0.AddMinutes(10)));
    }

    [TestMethod]
    public void ReconnectPolicyStaysPausedAcrossOnDemandEventsUntilResetOrSustainedStability()
    {
        var policy = new LinuxReconnectPolicy();
        var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);

        _ = policy.RecordConnectFailure(t0);
        _ = policy.RecordConnectFailure(t0.AddSeconds(10));
        _ = policy.RecordConnectFailure(t0.AddSeconds(20));
        Assert.IsTrue(policy.IsAutoReconnectPaused);

        policy.RecordConnected(t0.AddMinutes(1));
        var d1 = policy.RecordDisconnect(t0.AddMinutes(1).AddSeconds(5), isIntentionalRestart: false);
        Assert.IsFalse(d1.ShouldReconnect);
        Assert.IsTrue(d1.PausedDueToInstability);
        Assert.IsTrue(policy.IsAutoReconnectPaused);

        policy.RecordConnected(t0.AddMinutes(2));
        var d2 = policy.RecordDisconnect(t0.AddMinutes(2).AddSeconds(5), isIntentionalRestart: true);
        Assert.IsFalse(d2.ShouldReconnect);
        Assert.IsTrue(d2.PausedDueToInstability);
        Assert.IsTrue(policy.IsAutoReconnectPaused);

        var h = policy.RecordHandshakeFailure(t0.AddMinutes(3));
        Assert.IsFalse(h.ShouldReconnect);
        Assert.IsTrue(h.PausedDueToInstability);

        var c = policy.RecordConnectFailure(t0.AddMinutes(4));
        Assert.IsFalse(c.ShouldReconnect);
        Assert.IsTrue(c.PausedDueToInstability);
    }

    [TestMethod]
    public void ReconnectPolicyClearsPauseAfterSustainedStability()
    {
        var policy = new LinuxReconnectPolicy();
        var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);

        _ = policy.RecordHandshakeFailure(t0);
        _ = policy.RecordHandshakeFailure(t0.AddSeconds(10));
        _ = policy.RecordHandshakeFailure(t0.AddSeconds(20));
        Assert.IsTrue(policy.IsAutoReconnectPaused);

        var connectedAt = t0.AddMinutes(1);
        policy.RecordConnected(connectedAt);
        Assert.IsFalse(policy.RecordSustainedStabilityIfElapsed(connectedAt.AddMinutes(2).AddSeconds(59)));
        Assert.IsTrue(policy.IsAutoReconnectPaused);

        Assert.IsTrue(policy.RecordSustainedStabilityIfElapsed(connectedAt.AddMinutes(3)));
        Assert.IsFalse(policy.IsAutoReconnectPaused);
        Assert.AreEqual(0, policy.ConsecutiveUnstableDrops);
        Assert.AreEqual(0, policy.RecentDropCount);
    }

    [TestMethod]
    public void BluezRecommendedFixCommandIsSingleLineAndTargetsLeSection()
    {
        var cmd = BluezConfigDiagnostics.RecommendedFixCommand;
        Assert.IsFalse(string.IsNullOrWhiteSpace(cmd));
        Assert.IsFalse(cmd.Contains('\n'));
        Assert.IsFalse(cmd.Contains('\r'));
        StringAssert.Contains(cmd, BluezConfigDiagnostics.DefaultMainConfPath);
        StringAssert.Contains(cmd, "ConnectionSupervisionTimeout=400");
        StringAssert.Contains(cmd, "[LE]");
        StringAssert.Contains(cmd, "sudo systemctl restart bluetooth");
    }

    [TestMethod]
    public void DiagnosticLogRedactsMacAddressesAndBluezDevicePaths()
    {
        var redacted = LinuxDiagnosticLog.RedactSensitiveData(
            "Connecting to AA:BB:CC:DD:EE:FF (/org/bluez/hci0/dev_11_22_33_44_55_66) alt 01-23-45-67-89-AB");

        Assert.AreEqual(
            "Connecting to XX:XX:XX:XX:XX:XX (/org/bluez/hci0/dev_XX_XX_XX_XX_XX_XX) alt XX:XX:XX:XX:XX:XX",
            redacted);
    }

    [TestMethod]
    public void DiagnosticLogWritesRedactedLinesToFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"openqcy-log-{Guid.NewGuid():N}");
        try
        {
            var log = new LinuxDiagnosticLog(tempDir);
            log.Info("Connected to 12:34:56:78:9A:BC");

            Assert.IsTrue(File.Exists(log.LogFilePath));
            var content = File.ReadAllText(log.LogFilePath);
            StringAssert.Contains(content, "XX:XX:XX:XX:XX:XX");
            Assert.IsFalse(content.Contains("12:34:56:78:9A:BC", StringComparison.OrdinalIgnoreCase));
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
