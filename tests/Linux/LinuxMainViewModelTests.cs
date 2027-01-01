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

        public LinuxMainViewModel CreateViewModel(IBluetoothTransport transport, DeviceProfile? initialProfile = null)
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
                dispatchToUi: action => action());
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

        public int ConnectCount { get; private set; }
        public FakeN65Connection? LatestConnection { get; private set; }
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
            Task.FromResult<BluetoothBatteryInfo?>(null);

        public Task<IReadOnlyList<BluetoothDeviceInfo>> FindPairedQcyDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BluetoothDeviceInfo>>(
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
            LatestConnection = new FakeN65Connection(this);
            return Task.FromResult<IBluetoothDeviceConnection>(LatestConnection);
        }
    }

    private sealed class FakeN65Connection(FakeN65Transport owner) : IBluetoothDeviceConnection
    {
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

        public Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
            Task.FromResult(Array.Empty<byte>());

        public Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async Task WriteAsync(
            Guid characteristicUuid,
            ReadOnlyMemory<byte> value,
            CancellationToken cancellationToken = default)
        {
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

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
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
