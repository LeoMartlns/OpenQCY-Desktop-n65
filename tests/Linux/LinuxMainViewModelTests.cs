using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Linux.Services;
using OpenQCY_Desktop.Linux.ViewModels;
using OpenQCY_Desktop.Protocol;
using OpenQCY_Desktop.Services;

namespace OpenQCY.Linux.Tests;

[TestClass]
public sealed class LinuxMainViewModelTests
{
    [TestMethod]
    public void ConstructorPreservesSavedProfileAcrossRestarts()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            SelectedNoiseMode = "Transparency",
            GameModeEnabled = true,
            ChannelBalance = 62,
            N65EqualizerCurves =
            [
                new SavedEqualizerCurve
                {
                    Name = "MySavedCurve",
                    Bands = [new SavedEqualizerBand { Frequency = 100, Gain = 3.5, Q = 1.0, Type = 2 }],
                },
            ],
        });

        Assert.IsFalse(vm.Text.IsPortuguese);
        Assert.IsTrue(vm.IsN65Model);
        Assert.AreEqual("Transparency", vm.SelectedNoiseMode);
        Assert.IsTrue(vm.GameModeEnabled);
        Assert.AreEqual(62, vm.ChannelBalance);
        CollectionAssert.Contains(vm.SavedEqualizerCurves, "MySavedCurve");
    }

    [TestMethod]
    public async Task StandbyOnDemandNoiseModeReconnectsAndConfirmsWithoutSelfCanceling()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            SelectedNoiseMode = "Noise cancellation",
        });

        Assert.IsFalse(vm.IsDeviceConnected);
        vm.SelectedNoiseMode = vm.Text.NoiseModeLabel("Transparency");

        await WaitUntilAsync(() =>
            transport.LatestConnection is not null &&
            vm.IsDeviceConnected &&
            vm.SaveStatus.Contains("confirmed by the earbuds", StringComparison.OrdinalIgnoreCase));

        Assert.AreEqual(1, transport.ConnectCount);
        Assert.AreEqual(QcyNoiseMode.Transparency, transport.CurrentNoiseMode);
        Assert.AreEqual("Transparency", vm.SelectedNoiseMode);
    }

    [TestMethod]
    public async Task StandbyOnDemandChannelBalanceReconnectsAndAppliesValue()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            ChannelBalance = 50,
        });

        vm.ChannelBalance = 75;

        await WaitUntilAsync(() =>
            vm.IsDeviceConnected &&
            transport.CurrentChannelBalance == 75 &&
            vm.SaveStatus.Contains("Channel balance confirmed", StringComparison.OrdinalIgnoreCase));

        Assert.AreEqual(1, transport.ConnectCount);
        Assert.AreEqual((byte)75, transport.CurrentChannelBalance);
        Assert.AreEqual(75, vm.ChannelBalance);
    }

    [TestMethod]
    public async Task StandbyOnDemandCustomEqualizerPreservesUserBandsAcrossReconnect()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport
        {
            CurrentEqualizerPreset = QcyN65Equalizer.CustomPreset,
            CurrentCustomBands = QcyN65Equalizer.FactoryTuning.Bands.ToArray(),
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            SelectedEqualizerPreset = "Custom",
        });

        vm.CustomEqualizerBands[0].Gain = 5.5;

        await WaitUntilAsync(() =>
            vm.IsDeviceConnected &&
            vm.SaveStatus.Contains("Custom equalizer confirmed", StringComparison.OrdinalIgnoreCase));

        Assert.AreEqual(1, transport.ConnectCount);
        Assert.AreEqual(5.5, transport.CurrentCustomBands[0].Gain, 0.11);
        Assert.AreEqual(5.5, vm.CustomEqualizerBands[0].Gain, 0.11);
    }

    [TestMethod]
    public async Task StandbyOnDemandApplyProfileSnapshotsProfileBeforeReconnect()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport
        {
            CurrentNoiseMode = QcyNoiseMode.NoiseCancellation,
            CurrentChannelBalance = 50,
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            SelectedNoiseMode = "Normal",
            ChannelBalance = 35,
            AutoApplyEnabled = false,
        });

        await vm.ApplyProfileCommand.ExecuteAsync(null);

        Assert.IsTrue(vm.IsDeviceConnected);
        Assert.AreEqual(QcyNoiseMode.Normal, transport.CurrentNoiseMode);
        Assert.AreEqual((byte)35, transport.CurrentChannelBalance);
        StringAssert.Contains(vm.SaveStatus, "Profile applied and confirmed");
    }

    [TestMethod]
    public async Task StandbyOnDemandGameModeKeepsUiToggleOnAndHandlesRestart()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport
        {
            DisconnectOnGameMode = true,
            CurrentGameMode = false,
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            GameModeEnabled = false,
        });

        vm.GameModeEnabled = true;

        await WaitUntilAsync(() =>
            transport.ConnectCount == 1 &&
            transport.GameModeWrites.Count == 1 &&
            vm.SaveStatus.Contains("Game mode sent", StringComparison.OrdinalIgnoreCase));

        Assert.IsTrue(vm.GameModeEnabled);
        Assert.IsTrue(transport.GameModeWrites[0]);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public void N70LoadProfileWithNonZeroEqBandsPreservesSelectedPreset()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = false,
            SelectedEqualizerPreset = "Pop",
            EqBands = [3, -2, 1.5, 0, 0, 2, -1, 0, 1, 2],
        });

        Assert.AreEqual("Pop", vm.SelectedEqualizerPreset);
        Assert.AreEqual(3, vm.EqBand1);
        Assert.AreEqual(-2, vm.EqBand2);
    }

    [TestMethod]
    public async Task RapidChannelBalanceChangesDoNotRevertSliderOrReportCanceledError()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            ChannelBalance = 50,
            AutoApplyEnabled = false,
        });

        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        Assert.IsTrue(vm.IsDeviceConnected);

        transport.StallNextBalanceWrite = true;
        vm.ChannelBalance = 30;
        await transport.BalanceWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Supersede the in-flight write with a newer slider value.
        transport.StallNextBalanceWrite = false;
        vm.ChannelBalance = 80;

        await WaitUntilAsync(() =>
            transport.CurrentChannelBalance == 80 &&
            vm.SaveStatus.Contains("Channel balance confirmed", StringComparison.OrdinalIgnoreCase));

        Assert.AreEqual(80, vm.ChannelBalance);
        Assert.IsFalse(vm.SaveStatus.Contains("canceled", StringComparison.OrdinalIgnoreCase));
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public void LanguageSwitchPreservesIdenticalLabelsAndUpdatesDisconnectedCapabilityStatus()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            SelectedNoiseMode = "Normal",
            SelectedEqualizerPreset = "Pop",
        });

        var notifiedProperties = new List<string>();
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null)
            {
                notifiedProperties.Add(args.PropertyName);
            }
        };

        vm.SelectedLanguageOption = "Português (Brasil)";

        Assert.IsTrue(vm.Text.IsPortuguese);
        Assert.AreEqual("Normal", vm.SelectedNoiseMode);
        Assert.AreEqual("Pop", vm.SelectedEqualizerPreset);
        Assert.AreEqual("Português (Brasil)", vm.SelectedLanguageOption);
        Assert.AreEqual("Disponibilidade verificada ao conectar", vm.EqualizerCapabilityStatus);
        CollectionAssert.Contains(notifiedProperties, nameof(LinuxMainViewModel.SelectedLanguageOption));
        CollectionAssert.Contains(notifiedProperties, nameof(LinuxMainViewModel.SelectedNoiseMode));
        CollectionAssert.Contains(notifiedProperties, nameof(LinuxMainViewModel.SelectedEqualizerPreset));
    }

    [TestMethod]
    public async Task ManualDisconnectClosesConnectionAndClearsConnectedState()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            AutoApplyEnabled = false,
        });

        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        Assert.IsTrue(vm.IsDeviceConnected);

        await vm.DisconnectDeviceCommand.ExecuteAsync(null);
        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.AreEqual("Control connection closed", vm.DiscoveryStatus);
        Assert.IsTrue(transport.LatestConnection!.RequestDisconnectOnDisposeCalled);
        Assert.IsTrue(transport.LatestConnection.DisconnectedOnDispose);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task DiscoverDeduplicatesRememberedDeviceAndStopsAfterFirstLiveHandshakeDrop()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport
        {
            DropDuringHandshake = true,
            PairedDevicesOverride =
            [
                new BluetoothDeviceInfo(
                    "/org/bluez/hci0/dev_11_22_33_44_55_66",
                    "QCY MeloBuds N65",
                    FakeN65Transport.DeviceAddress,
                    null,
                    null,
                    QcyUuids.N65VendorId,
                    -50,
                    90,
                    90,
                    100,
                    false,
                    false,
                    false,
                    DateTimeOffset.UtcNow),
                new BluetoothDeviceInfo(
                    "/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF",
                    "QCY MeloBuds N65",
                    FakeN65Transport.AudioAddress,
                    null,
                    null,
                    QcyUuids.N65VendorId,
                    -50,
                    90,
                    90,
                    100,
                    false,
                    false,
                    false,
                    DateTimeOffset.UtcNow),
            ],
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            KnownControlAddress = FakeN65Transport.AudioAddress,
        });

        await vm.DiscoverDevicesCommand.ExecuteAsync(null);

        Assert.AreEqual(1, transport.ConnectCount);
        Assert.AreEqual(FakeN65Transport.DeviceAddress, transport.ConnectCandidates[0].BluetoothAddress);
        Assert.AreEqual(FakeN65Transport.AudioAddress, transport.ConnectCandidates[0].ControlAddress);
        Assert.IsTrue(vm.IsReconnecting);
        StringAssert.Contains(vm.DiscoveryStatus, "waiting 8s before retrying");
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task ScheduledRetryFailureSchedules20sBackoffAndThirdFailurePausesAndClearsVerification()
    {
        using var env = new TestEnvironment();
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var transport = new FakeN65Transport
        {
            CurrentGameMode = false,
            DisconnectOnGameMode = true,
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            GameModeEnabled = false,
            AutoApplyEnabled = false,
        });
        vm.UtcNow = () => now;

        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        Assert.IsTrue(vm.IsDeviceConnected);

        // Set _pendingRestartVerification via GameMode toggle, then have subsequent reconnect handshakes fail 3 times.
        transport.DropDuringHandshake = true;
        vm.GameModeEnabled = true;
        await WaitUntilAsync(() => vm.HasPendingRestartVerification && !vm.IsDeviceConnected && vm.IsReconnecting);
        vm.CancelPendingReconnectForTest(); // Stop real timer so we invoke scheduled retry deterministically.

        now = now.AddSeconds(5);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        Assert.AreEqual(2, transport.ConnectCount);
        Assert.IsTrue(vm.IsReconnecting);
        StringAssert.Contains(vm.DiscoveryStatus, "waiting 8s before retrying");

        now = now.AddSeconds(8);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        Assert.AreEqual(3, transport.ConnectCount);
        Assert.IsTrue(vm.IsReconnecting);
        StringAssert.Contains(vm.DiscoveryStatus, "waiting 20s before retrying");

        now = now.AddSeconds(20);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        Assert.AreEqual(4, transport.ConnectCount);
        Assert.IsFalse(vm.IsReconnecting);
        Assert.IsTrue(vm.IsAutoReconnectPaused);
        Assert.IsFalse(vm.HasPendingRestartVerification);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task DropsSpaced45SecondsApartTriggerInstabilityPauseInsteadOfLooping()
    {
        using var env = new TestEnvironment();
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            AutoApplyEnabled = false,
        });
        vm.UtcNow = () => now;

        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        now = now.AddSeconds(45);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        Assert.AreEqual(1, vm.ConsecutiveUnstableDrops);
        Assert.IsFalse(vm.IsAutoReconnectPaused);

        now = now.AddSeconds(15);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        now = now.AddSeconds(45);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        Assert.AreEqual(2, vm.ConsecutiveUnstableDrops);
        Assert.IsFalse(vm.IsAutoReconnectPaused);

        now = now.AddSeconds(15);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        now = now.AddSeconds(45);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        Assert.IsTrue(vm.IsAutoReconnectPaused);
        Assert.IsFalse(vm.IsReconnecting);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task RepeatedConnectFailuresRateLimitAndPauseBatteryRefreshWhileA2dpConnected()
    {
        using var env = new TestEnvironment();
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var transport = new FakeN65Transport
        {
            FailConnectAsync = true,
            SystemBattery = new BluetoothBatteryInfo("QCY MeloBuds N65", 85, IsConnected: true),
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
        });
        vm.UtcNow = () => now;

        await vm.RunBatteryRefreshTickAsync();
        Assert.AreEqual(1, transport.ConnectCount);
        Assert.IsFalse(vm.IsAutoReconnectPaused);

        now = now.AddSeconds(30);
        await vm.RunBatteryRefreshTickAsync();
        Assert.AreEqual(1, transport.ConnectCount);

        now = now.AddSeconds(30);
        await vm.RunBatteryRefreshTickAsync();
        Assert.AreEqual(2, transport.ConnectCount);

        now = now.AddSeconds(30);
        await vm.RunBatteryRefreshTickAsync();
        Assert.AreEqual(2, transport.ConnectCount);

        now = now.AddSeconds(30);
        await vm.RunBatteryRefreshTickAsync();
        Assert.AreEqual(3, transport.ConnectCount);
        Assert.IsTrue(vm.IsAutoReconnectPaused);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);

        now = now.AddMinutes(5);
        await vm.RunBatteryRefreshTickAsync();
        Assert.AreEqual(3, transport.ConnectCount);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task StandbyOnDemandActionWhilePausedDoesNotRearmAutoReconnectUntilExplicitRefresh()
    {
        using var env = new TestEnvironment();
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var transport = new FakeN65Transport
        {
            FailConnectAsync = true,
            SystemBattery = new BluetoothBatteryInfo("QCY MeloBuds N65", 85, IsConnected: true),
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            SelectedNoiseMode = "Noise cancellation",
            AutoApplyEnabled = false,
        });
        vm.UtcNow = () => now;

        // Trigger instability pause via 3 connect failures.
        for (var i = 0; i < 3; i++)
        {
            await vm.RunBatteryRefreshTickAsync();
            now = now.AddSeconds(65);
        }

        Assert.IsTrue(vm.IsAutoReconnectPaused);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);

        // User changes noise mode while paused -> connects on demand without resetting pause.
        transport.FailConnectAsync = false;
        vm.SelectedNoiseMode = vm.Text.NoiseModeLabel("Transparency");
        await WaitUntilAsync(() =>
            vm.IsDeviceConnected &&
            vm.SaveStatus.Contains("confirmed by the earbuds", StringComparison.OrdinalIgnoreCase));

        Assert.IsTrue(vm.IsAutoReconnectPaused);
        var connectsAfterAction = transport.ConnectCount;

        // Subsequent drop returns directly to Standby (on-demand) with zero reconnect timers.
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.IsFalse(vm.IsReconnecting);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);

        now = now.AddMinutes(3);
        await vm.RunBatteryRefreshTickAsync();
        Assert.AreEqual(connectsAfterAction, transport.ConnectCount);

        // Explicit Connect / refresh resets pause and re-enables auto-reconnect on future drops.
        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        Assert.IsFalse(vm.IsAutoReconnectPaused);
        Assert.IsTrue(vm.IsDeviceConnected);

        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        Assert.IsTrue(vm.IsReconnecting);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task UnexpectedDisconnectDuringApplyProfileIsHandledOnceWithoutCancelingReconnect()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport
        {
            CurrentNoiseMode = QcyNoiseMode.NoiseCancellation,
            DropOnNoiseSet = true,
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            SelectedNoiseMode = "Transparency",
            AutoApplyEnabled = true,
        });

        await vm.DiscoverDevicesCommand.ExecuteAsync(null);

        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.IsTrue(vm.IsReconnecting);
        Assert.AreEqual(1, vm.ConsecutiveUnstableDrops);
        StringAssert.Contains(vm.DiscoveryStatus, "reconnecting in 8s");
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task IntentionalRestartDisconnectDuringApplyProfilePreservesIntentionalClassification()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport
        {
            CurrentGameMode = false,
            DropBeforeGameModeWrite = true,
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            GameModeEnabled = true,
            AutoApplyEnabled = true,
        });

        await vm.DiscoverDevicesCommand.ExecuteAsync(null);

        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.IsTrue(vm.IsReconnecting);
        Assert.AreEqual(0, vm.ConsecutiveUnstableDrops);
        StringAssert.Contains(vm.DiscoveryStatus, "restarted the connection");
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task BatteryRefreshZombieRecoveryAndSustainedStabilityClearsPause()
    {
        using var env = new TestEnvironment();
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            AutoApplyEnabled = false,
        });
        vm.UtcNow = () => now;

        // First trigger pause via 2 zombie drops + 1 normal drop.
        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        Assert.IsTrue(vm.IsDeviceConnected);
        transport.DropOnBatteryRefresh = true;
        now = now.AddSeconds(65);
        await vm.RunBatteryRefreshTickAsync();
        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.IsTrue(vm.IsReconnecting);
        Assert.AreEqual(1, vm.ConsecutiveUnstableDrops);
        vm.CancelPendingReconnectForTest();

        // Second & third drops pause auto-reconnect.
        transport.DropOnBatteryRefresh = false;
        now = now.AddSeconds(10);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        vm.CancelPendingReconnectForTest();

        now = now.AddSeconds(10);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        Assert.IsTrue(vm.IsAutoReconnectPaused);

        // User resets, accumulates 1 unstable drop, reconnects and stays connected >= 3 minutes -> sustained stability clears drop history.
        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        Assert.AreEqual(1, vm.ConsecutiveUnstableDrops);
        vm.CancelPendingReconnectForTest();

        now = now.AddSeconds(10);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        Assert.AreEqual(1, vm.ConsecutiveUnstableDrops);

        now = now.AddMinutes(3).AddSeconds(5);
        await vm.RunBatteryRefreshTickAsync();
        Assert.IsFalse(vm.IsAutoReconnectPaused);
        Assert.AreEqual(0, vm.ConsecutiveUnstableDrops);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task BluezDiagnosticsPropertiesAndCopyCommandUpdateWithConfigAndLanguage()
    {
        using var env = new TestEnvironment();
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
        });

        string? copied = null;
        vm.CopyToClipboardAsync = text =>
        {
            copied = text;
            return Task.CompletedTask;
        };

        vm.SetBluezConfigForTest(new BluezLeConfigStatus(true, null, 420, true));
        Assert.IsTrue(vm.IsLowBluezSupervisionTimeout);
        StringAssert.Contains(vm.BluezTimeoutDiagnosticText, "420 ms");
        Assert.AreEqual(BluezConfigDiagnostics.RecommendedFixCommand, vm.BluezRecommendedFixCommand);

        await vm.CopyBluezFixCommand.ExecuteAsync(null);
        Assert.AreEqual(BluezConfigDiagnostics.RecommendedFixCommand, copied);
        StringAssert.Contains(vm.SaveStatus, "copied");

        vm.SelectedLanguageOption = "Português (Brasil)";
        StringAssert.Contains(vm.BluezTimeoutDiagnosticText, "420 ms");
        StringAssert.Contains(vm.BluezTimeoutDiagnosticText, "Timeout de supervisão BLE");

        vm.SetBluezConfigForTest(new BluezLeConfigStatus(true, 400, 4000, false));
        Assert.IsFalse(vm.IsLowBluezSupervisionTimeout);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task StandbyOnDemandCapabilitiesStayEnabledAfterPauseViaApplyProfileAndBatteryRefresh()
    {
        using var env = new TestEnvironment();
        var now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero);
        var transport = new FakeN65Transport
        {
            CurrentNoiseMode = QcyNoiseMode.NoiseCancellation,
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
            SelectedNoiseMode = "Transparency",
            AutoApplyEnabled = true,
        });
        vm.UtcNow = () => now;

        // Path A: 2 drops followed by 3rd drop during ApplyProfileToDeviceAsync -> DiscoverDevicesCoreInnerAsync catch.
        transport.DropOnNoiseSet = false;
        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        vm.CancelPendingReconnectForTest();

        now = now.AddSeconds(10);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        vm.CancelPendingReconnectForTest();
        Assert.AreEqual(2, vm.ConsecutiveUnstableDrops);

        transport.CurrentNoiseMode = QcyNoiseMode.NoiseCancellation;
        transport.DropOnNoiseSet = true;
        now = now.AddSeconds(10);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: false, allowActiveScan: false);

        Assert.IsTrue(vm.IsAutoReconnectPaused);
        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);
        Assert.IsTrue(vm.EqualizerSupported);
        Assert.IsTrue(vm.EqualizerPresetsSupported);
        Assert.IsTrue(vm.KeyFunctionsSupported);
        StringAssert.Contains(vm.EqualizerCapabilityStatus, "Standby (on-demand)");

        // Path B: 2 drops followed by 3rd drop via RunBatteryRefreshTickAsync.
        transport.DropOnNoiseSet = false;
        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        vm.CancelPendingReconnectForTest();

        now = now.AddSeconds(10);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        vm.CancelPendingReconnectForTest();

        now = now.AddSeconds(10);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        transport.DropOnBatteryRefresh = true;
        now = now.AddSeconds(65);
        await vm.RunBatteryRefreshTickAsync();

        Assert.IsTrue(vm.IsAutoReconnectPaused);
        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);
        Assert.IsTrue(vm.EqualizerSupported);
        Assert.IsTrue(vm.EqualizerPresetsSupported);
        Assert.IsTrue(vm.KeyFunctionsSupported);
        StringAssert.Contains(vm.EqualizerCapabilityStatus, "Standby (on-demand)");
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task QueuedHandleDeviceStateDuringDisposeAsyncDoesNotOverwriteStandbyStatus()
    {
        using var env = new TestEnvironment();
        var now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero);
        var queued = new Queue<Action>();
        var transport = new FakeN65Transport();
        var vm = env.CreateViewModel(
            transport,
            new DeviceProfile
            {
                ProfileVersion = 4,
                Language = AppLanguage.English,
                IsN65Model = true,
                KnownBluetoothAddress = FakeN65Transport.DeviceAddress,
                AutoApplyEnabled = false,
            },
            dispatchToUi: action =>
            {
                lock (queued)
                {
                    queued.Enqueue(action);
                }
            });
        vm.UtcNow = () => now;

        void FlushUiQueue()
        {
            while (true)
            {
                Action? next;
                lock (queued)
                {
                    if (queued.Count == 0)
                    {
                        break;
                    }

                    next = queued.Dequeue();
                }

                next();
            }
        }

        // Accumulate 2 drops first.
        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        FlushUiQueue();
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        FlushUiQueue();
        vm.CancelPendingReconnectForTest();

        now = now.AddSeconds(10);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        FlushUiQueue();
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        FlushUiQueue();
        vm.CancelPendingReconnectForTest();

        // On 3rd connection, drop during BatteryRefreshAsync so StateChanged is queued asynchronously,
        // and flush that queued HandleDeviceState while DisconnectCoreAsync is inside DisposeAsync().
        now = now.AddSeconds(10);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        FlushUiQueue();

        var disposeInvoked = false;
        transport.DropOnBatteryRefresh = true;
        transport.OnDisposeHook = () =>
        {
            disposeInvoked = true;
            FlushUiQueue();
            return ValueTask.CompletedTask;
        };

        now = now.AddSeconds(65);
        await vm.RunBatteryRefreshTickAsync();
        FlushUiQueue();

        Assert.IsTrue(disposeInvoked);
        Assert.IsTrue(vm.IsAutoReconnectPaused);
        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);
        Assert.IsTrue(vm.EqualizerSupported);
        await vm.ShutdownAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail("Condition was not met before timeout.");
    }

    private sealed class TestEnvironment : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"openqcy-vmtest-{Guid.NewGuid():N}");

        public LinuxMainViewModel CreateViewModel(
            IBluetoothTransport transport,
            DeviceProfile? initialProfile = null,
            Action<Action>? dispatchToUi = null)
        {
            Directory.CreateDirectory(_root);
            var profileStore = new ProfileStore(Path.Combine(_root, "profile.json"));
            if (initialProfile is not null)
            {
                profileStore.Save(initialProfile);
            }

            var startupService = new LinuxStartupService(
                autostartDirectory: Path.Combine(_root, "autostart"),
                executablePathProvider: () => "/usr/bin/openqcy-desktop");
            var log = new LinuxDiagnosticLog(Path.Combine(_root, "logs"));

            return new LinuxMainViewModel(
                transport: transport,
                profileStore: profileStore,
                startupService: startupService,
                diagnosticLog: log,
                dispatchToUi: dispatchToUi ?? (action => action()));
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class FakeN65Transport : IBluetoothTransport
    {
        public const ulong DeviceAddress = 0x112233445566UL;
        public const ulong AudioAddress = 0xAABBCCDDEEFFUL;

        public int ConnectCount { get; private set; }
        public List<BluetoothDeviceInfo> ConnectCandidates { get; } = [];
        public FakeN65Connection? LatestConnection { get; private set; }
        public IReadOnlyList<BluetoothDeviceInfo>? PairedDevicesOverride { get; set; }
        public BluetoothBatteryInfo? SystemBattery { get; set; }
        public bool FailConnectAsync { get; set; }
        public bool DropDuringHandshake { get; set; }
        public bool DropOnNoiseSet { get; set; }
        public bool DropBeforeGameModeWrite { get; set; }
        public bool DropOnBatteryRefresh { get; set; }
        public Func<ValueTask>? OnDisposeHook { get; set; }
        public QcyNoiseMode CurrentNoiseMode { get; set; } = QcyNoiseMode.NoiseCancellation;
        public byte CurrentChannelBalance { get; set; } = 50;
        public bool CurrentGameMode { get; set; }
        public bool DisconnectOnGameMode { get; set; }
        public byte CurrentEqualizerPreset { get; set; } = 0x01;
        public QcyEqualizerBand[] CurrentCustomBands { get; set; } = QcyN65Equalizer.FactoryTuning.Bands.ToArray();
        public List<bool> GameModeWrites { get; } = [];
        public bool StallNextBalanceWrite { get; set; }
        public TaskCompletionSource BalanceWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BluetoothBatteryInfo?> FindWindowsBatteryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(SystemBattery);

        public Task<IReadOnlyList<BluetoothDeviceInfo>> FindPairedQcyDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(PairedDevicesOverride ??
            [
                new BluetoothDeviceInfo(
                    "/org/bluez/hci0/dev_11_22_33_44_55_66",
                    "QCY MeloBuds N65",
                    DeviceAddress,
                    null,
                    null,
                    QcyUuids.N65VendorId,
                    -50,
                    90,
                    90,
                    100,
                    false,
                    false,
                    false,
                    DateTimeOffset.UtcNow),
            ]);

        public Task<IReadOnlyList<BluetoothDeviceInfo>> ScanForQcyDevicesAsync(
            TimeSpan duration,
            CancellationToken cancellationToken = default) =>
            FindPairedQcyDevicesAsync(cancellationToken);

        public Task<IBluetoothDeviceConnection> ConnectAsync(
            BluetoothDeviceInfo device,
            CancellationToken cancellationToken = default)
        {
            ConnectCount++;
            ConnectCandidates.Add(device);
            if (FailConnectAsync)
            {
                throw new InvalidOperationException("No QCY control address was found in BlueZ.");
            }

            LatestConnection = new FakeN65Connection(this);
            return Task.FromResult<IBluetoothDeviceConnection>(LatestConnection);
        }
    }

    private sealed class FakeN65Connection(FakeN65Transport owner) : IBluetoothDeviceConnection, IExplicitDisconnectConnection
    {
        private bool _disconnectOnDispose;
        public bool ConfirmHandshakeCalled { get; private set; }
        public bool RequestDisconnectOnDisposeCalled { get; private set; }
        public bool DisconnectedOnDispose { get; private set; }
        public bool HandshakeCompleted { get; private set; }

        public string Name => "QCY MeloBuds N65";
        public ulong BluetoothAddress => FakeN65Transport.DeviceAddress;
        public Guid ServiceUuid => QcyUuids.JieliService;
        public bool IsConnected { get; private set; } = true;

        public IReadOnlyCollection<GattCharacteristicInfo> Characteristics { get; } =
        [
            new(QcyUuids.JieliCommand, CanRead: false, CanWrite: true, CanNotify: false),
            new(QcyUuids.JieliNotification, CanRead: false, CanWrite: false, CanNotify: true),
        ];

        public event EventHandler? Disconnected;
        public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

        public void ConfirmHandshake()
        {
            ConfirmHandshakeCalled = true;
            HandshakeCompleted = true;
            _disconnectOnDispose = false;
        }

        public void RequestDisconnectOnDispose()
        {
            RequestDisconnectOnDisposeCalled = true;
            _disconnectOnDispose = true;
        }

        public void SimulateUnexpectedDrop()
        {
            if (!IsConnected)
            {
                return;
            }

            IsConnected = false;
            Disconnected?.Invoke(this, EventArgs.Empty);
        }

        public Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
            Task.FromResult(Array.Empty<byte>());

        public Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async Task WriteAsync(
            Guid characteristicUuid,
            ReadOnlyMemory<byte> value,
            CancellationToken cancellationToken = default)
        {
            if (owner.DropDuringHandshake && !HandshakeCompleted)
            {
                SimulateUnexpectedDrop();
                throw new InvalidOperationException("BLE link dropped during handshake.");
            }

            var bytes = value.ToArray();
            var parsedMessages = QcyJieliFrame.Parse(bytes);
            if (parsedMessages.Count == 0 || parsedMessages[0].Commands.Count == 0)
            {
                return;
            }

            var message = parsedMessages[0];
            var sequence = message.Sequence;
            var command = message.Commands[0];
            var opcode = command.Opcode;
            var parameters = command.Parameters;

            if (opcode == 0xFE && parameters.Length >= 1)
            {
                var queried = parameters[0];
                if (queried == 0x2F && HandshakeCompleted && owner.DropOnBatteryRefresh)
                {
                    SimulateUnexpectedDrop();
                    throw new InvalidOperationException("BLE link dropped during battery refresh.");
                }

                byte[]? payload = queried switch
                {
                    0x30 => [0x30, 0x03, 0x02, 0x00, 0x0D],
                    0x2F => [0x2F, 0x03, 95, 90, 100],
                    0x17 => BuildNoisePayload(owner.CurrentNoiseMode),
                    0x4A => [0x4A, 0x02, (byte)(owner.CurrentGameMode ? 1 : 0), 0x00],
                    0x23 => [0x23, 0x01, 0x01],
                    0x27 => [0x27, 0x01, 0x00],
                    0x16 => [0x16, 0x01, owner.CurrentChannelBalance],
                    0x2B => [0x2B, 0x04, 0x01, 0x06, 0x02, 0x05],
                    0x22 => BuildEqualizerPayload(),
                    _ => null,
                };

                if (payload is not null)
                {
                    EmitResponse(sequence, payload);
                }

                return;
            }

            switch (opcode)
            {
                case 0x17 when QcyNoiseControlState.Parse(parameters) is { } parsedNoise:
                    if (owner.DropOnNoiseSet)
                    {
                        SimulateUnexpectedDrop();
                        throw new InvalidOperationException("BLE link dropped while setting noise mode.");
                    }

                    owner.CurrentNoiseMode = parsedNoise.Mode;
                    EmitResponse(sequence, BuildNoisePayload(owner.CurrentNoiseMode));
                    return;

                case 0x16 when parameters.Length >= 1:
                    if (owner.StallNextBalanceWrite)
                    {
                        owner.BalanceWriteStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        return;
                    }

                    owner.CurrentChannelBalance = parameters[0];
                    EmitResponse(sequence, [0x16, 0x01, owner.CurrentChannelBalance]);
                    return;

                case 0x22 when parameters.Length >= 1:
                    var parsedEq = QcyEqualizerState.ParseV2(parameters);
                    if (parsedEq is not null)
                    {
                        owner.CurrentEqualizerPreset = parsedEq.PresetIndex;
                        if (parsedEq.Bands.Count > 0)
                        {
                            owner.CurrentCustomBands = parsedEq.Bands.ToArray();
                        }
                    }
                    else
                    {
                        owner.CurrentEqualizerPreset = parameters[0];
                    }

                    EmitResponse(sequence, BuildEqualizerPayload());
                    return;

                case 0x4A when parameters.Length >= 1:
                    if (owner.DropBeforeGameModeWrite)
                    {
                        SimulateUnexpectedDrop();
                        throw new InvalidOperationException("BLE link dropped before game mode write completed.");
                    }

                    var enabled = parameters[0] == 0x01;
                    owner.CurrentGameMode = enabled;
                    owner.GameModeWrites.Add(enabled);
                    if (owner.DisconnectOnGameMode)
                    {
                        IsConnected = false;
                        _ = Task.Run(() => Disconnected?.Invoke(this, EventArgs.Empty));
                        return;
                    }

                    EmitResponse(sequence, [0x4A, 0x02, parameters[0], 0x00]);
                    return;

                default:
                    EmitResponse(sequence, []);
                    return;
            }
        }

        public async ValueTask DisposeAsync()
        {
            IsConnected = false;
            if (_disconnectOnDispose)
            {
                DisconnectedOnDispose = true;
            }

            if (owner.OnDisposeHook is not null)
            {
                await owner.OnDisposeHook();
            }
        }

        private static byte[] BuildNoisePayload(QcyNoiseMode mode) =>
            QcyPacket.Pack(0x17, QcyNoiseControlState.Create(mode).ToParameters())[2..];

        private byte[] BuildEqualizerPayload()
        {
            if (owner.CurrentEqualizerPreset == QcyN65Equalizer.CustomPreset)
            {
                return QcyN65Equalizer.BuildCustom(owner.CurrentCustomBands)[2..];
            }

            return QcyN65Equalizer.SetPreset(owner.CurrentEqualizerPreset)[2..];
        }

        private void EmitResponse(byte sequence, byte[] qcyPayload)
        {
            var length = qcyPayload.Length + 2;
            var frame = new byte[length + 8];
            frame[0] = 0xFE;
            frame[1] = 0xDC;
            frame[2] = 0xBA;
            frame[3] = 0x00;
            frame[4] = 0xFF;
            frame[5] = (byte)(length >> 8);
            frame[6] = (byte)length;
            frame[7] = 0x00;
            frame[8] = sequence;
            qcyPayload.CopyTo(frame.AsSpan(9));
            frame[^1] = 0xEF;
            _ = Task.Run(() => ValueChanged?.Invoke(this, new GattValueChangedEventArgs(QcyUuids.JieliNotification, frame)));
        }
    }
}
