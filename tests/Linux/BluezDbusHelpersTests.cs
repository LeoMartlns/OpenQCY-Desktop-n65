using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Bluetooth.Linux;
using OpenQCY_Desktop.Device;
using OpenQCY_Desktop.Protocol;

namespace OpenQCY.Linux.Tests;

[TestClass]
public sealed class BluezDbusHelpersTests
{
    [TestMethod]
    public void ParseBluetoothAddressParsesColonDashAndRejectsInvalid()
    {
        Assert.AreEqual(0xAABBCCDDEEFFUL, BluezDbusHelpers.ParseBluetoothAddress("AA:BB:CC:DD:EE:FF"));
        Assert.AreEqual(0x010203040506UL, BluezDbusHelpers.ParseBluetoothAddress("01-02-03-04-05-06"));
        Assert.IsNull(BluezDbusHelpers.ParseBluetoothAddress(""));
        Assert.IsNull(BluezDbusHelpers.ParseBluetoothAddress("AA:BB:CC"));
        Assert.IsNull(BluezDbusHelpers.ParseBluetoothAddress("ZZ:BB:CC:DD:EE:FF"));
    }

    [TestMethod]
    public void GetCandidateAddressesPrioritizesBleForN65AndControlForN70()
    {
        var n65Alt = CreateDevice(QcyUuids.N65AlternateVendorId, ble: 0x112233445566UL, control: 0x665544332211UL, other: 0x001122334455UL);
        CollectionAssert.AreEqual(
            new[] { 0x112233445566UL, 0x665544332211UL, 0x001122334455UL },
            BluezDbusHelpers.GetCandidateAddresses(n65Alt));

        var n70 = CreateDevice(QcyUuids.N70BlackVendorId, ble: 0x112233445566UL, control: 0x665544332211UL, other: 0x001122334455UL);
        CollectionAssert.AreEqual(
            new[] { 0x665544332211UL, 0x112233445566UL, 0x001122334455UL },
            BluezDbusHelpers.GetCandidateAddresses(n70));
    }

    [TestMethod]
    public void GetCandidateServiceUuidsMatchesModelProtocol()
    {
        CollectionAssert.AreEqual(
            new[] { QcyUuids.JieliService, QcyUuids.MainService },
            BluezDbusHelpers.GetCandidateServiceUuids(QcyUuids.N65VendorId));

        CollectionAssert.AreEqual(
            new[] { QcyUuids.JieliService, QcyUuids.MainService },
            BluezDbusHelpers.GetCandidateServiceUuids(QcyUuids.N65AlternateVendorId));

        CollectionAssert.AreEqual(
            new[] { QcyUuids.MainService, QcyUuids.JieliService },
            BluezDbusHelpers.GetCandidateServiceUuids(QcyUuids.N70BlackVendorId));
    }

    [TestMethod]
    public void ParseCharacteristicFlagsRecognizesReadWriteWithoutResponseAndNotify()
    {
        var flags = BluezDbusHelpers.ParseCharacteristicFlags(["encrypt-read", "write-without-response", "notify"]);
        Assert.IsTrue(flags.CanRead);
        Assert.IsTrue(flags.CanWrite);
        Assert.IsTrue(flags.CanWriteWithoutResponse);
        Assert.IsTrue(flags.CanNotify);

        var writeOnly = BluezDbusHelpers.ParseCharacteristicFlags(["write"]);
        Assert.IsFalse(writeOnly.CanRead);
        Assert.IsTrue(writeOnly.CanWrite);
        Assert.IsFalse(writeOnly.CanWriteWithoutResponse);
        Assert.IsFalse(writeOnly.CanNotify);
    }

    [TestMethod]
    public void TryCreateFromAdvertisementParsesN65Vendor32891()
    {
        var payload = new byte[24];
        payload[0] = 0x80;
        payload[1] = 0x7B; // 32891 (0x807B)
        payload[5] = 0x80 | 90; // Left 90% charging
        payload[6] = 85;        // Right 85%
        payload[7] = 70;        // Case 70%

        var snapshot = new BluezDeviceSnapshot(
            ObjectPath: "/org/bluez/hci0/dev_11_22_33_44_55_66",
            Address: "11:22:33:44:55:66",
            Name: "QCY MeloBuds N65",
            Alias: "QCY MeloBuds N65",
            Paired: true,
            Connected: true,
            ServicesResolved: true,
            Rssi: -52,
            BatteryPercentage: 90,
            ManufacturerData: new Dictionary<ushort, byte[]> { [QcyUuids.CompanyId] = payload },
            AdvertisedServiceUuids: [QcyUuids.JieliService]);

        var info = BluezDbusHelpers.TryCreateFromAdvertisement(snapshot);
        Assert.IsNotNull(info);
        Assert.AreEqual(QcyUuids.N65AlternateVendorId, info.VendorId);
        Assert.AreEqual(0x112233445566UL, info.BluetoothAddress);
        Assert.AreEqual((byte)90, info.LeftBattery);
        Assert.IsTrue(info.LeftCharging);
        Assert.AreEqual((byte)85, info.RightBattery);
        Assert.AreEqual((byte)70, info.CaseBattery);
    }

    [TestMethod]
    public void TryCreateFromKnownDeviceFallsBackToJieliService()
    {
        var snapshot = new BluezDeviceSnapshot(
            ObjectPath: "/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF",
            Address: "AA:BB:CC:DD:EE:FF",
            Name: "QCY MeloBuds N65",
            Alias: "QCY MeloBuds N65",
            Paired: true,
            Connected: true,
            ServicesResolved: true,
            Rssi: -60,
            BatteryPercentage: null,
            ManufacturerData: new Dictionary<ushort, byte[]>(),
            AdvertisedServiceUuids: []);

        var info = BluezDbusHelpers.TryCreateFromKnownDevice(snapshot, hasJieliService: true, hasMainService: false);
        Assert.IsNotNull(info);
        Assert.AreEqual(QcyUuids.N65VendorId, info.VendorId);
        Assert.AreEqual("QCY MeloBuds N65", info.Name);
        Assert.AreEqual(0xAABBCCDDEEFFUL, info.BluetoothAddress);
    }

    [TestMethod]
    public void IsGattDiscoveryReadyWaitsForServicesResolvedBeforeFallback()
    {
        var fallback = TimeSpan.FromSeconds(4);

        Assert.IsTrue(BluezDbusHelpers.IsGattDiscoveryReady(
            servicesResolved: true,
            hasCompleteTargetCharacteristics: false,
            elapsed: TimeSpan.Zero,
            fallbackAfter: fallback));

        Assert.IsFalse(BluezDbusHelpers.IsGattDiscoveryReady(
            servicesResolved: false,
            hasCompleteTargetCharacteristics: true,
            elapsed: TimeSpan.FromMilliseconds(500),
            fallbackAfter: fallback));

        Assert.IsTrue(BluezDbusHelpers.IsGattDiscoveryReady(
            servicesResolved: false,
            hasCompleteTargetCharacteristics: true,
            elapsed: TimeSpan.FromSeconds(4),
            fallbackAfter: fallback));

        Assert.IsFalse(BluezDbusHelpers.IsGattDiscoveryReady(
            servicesResolved: false,
            hasCompleteTargetCharacteristics: false,
            elapsed: TimeSpan.FromSeconds(10),
            fallbackAfter: fallback));
    }

    [TestMethod]
    public async Task QcyDeviceClientSupportsN65JieliGameModeOverCrossPlatformAbstraction()
    {
        var connection = new FakeJieliConnection("QCY MeloBuds N65", 0x112233445566UL);
        await using var client = await QcyDeviceClient.CreateAsync(connection);
        await client.RefreshAsync();

        Assert.IsTrue(client.State.IsConnected);
        Assert.IsTrue(client.IsJieli);
        Assert.AreEqual(QcyProtocolVariant.Jieli, client.State.ProtocolVariant);
        Assert.AreEqual((byte)88, client.State.Battery.Left);
        Assert.AreEqual((byte)84, client.State.Battery.Right);
        Assert.AreEqual((byte)95, client.State.Battery.Case);
        Assert.AreEqual(false, client.State.GameModeEnabled);

        await client.SetGameModeAsync(true);
        Assert.AreEqual(true, client.State.GameModeEnabled);
    }

    [TestMethod]
    public void IsClassicAudioOnlyDeviceIdentifiesPureBrEdrAudioAndExcludesBleCandidates()
    {
        var classicOnly = new BluezDeviceSnapshot(
            ObjectPath: "/org/bluez/hci0/dev_AA_AA_AA_AA_AA_AA",
            Address: "AA:AA:AA:AA:AA:AA",
            Name: "QCY MeloBuds N65",
            Alias: "QCY MeloBuds N65",
            Paired: true,
            Connected: true,
            ServicesResolved: false,
            Rssi: null,
            BatteryPercentage: 80,
            ManufacturerData: new Dictionary<ushort, byte[]>(),
            AdvertisedServiceUuids:
            [
                Guid.Parse("0000110b-0000-1000-8000-00805f9b34fb"),
                Guid.Parse("0000110e-0000-1000-8000-00805f9b34fb"),
                Guid.Parse("0000111e-0000-1000-8000-00805f9b34fb"),
            ]);

        Assert.IsTrue(BluezDbusHelpers.IsClassicAudioOnlyDevice(classicOnly, hasJieliService: false, hasMainService: false));
        Assert.IsFalse(BluezDbusHelpers.IsClassicAudioOnlyDevice(classicOnly, hasJieliService: true, hasMainService: false));
        Assert.IsFalse(BluezDbusHelpers.IsClassicAudioOnlyDevice(classicOnly, hasJieliService: false, hasMainService: true));

        var withMfgData = classicOnly with
        {
            ManufacturerData = new Dictionary<ushort, byte[]> { [QcyUuids.CompanyId] = new byte[24] },
        };
        Assert.IsFalse(BluezDbusHelpers.IsClassicAudioOnlyDevice(withMfgData, hasJieliService: false, hasMainService: false));

        var bleWithoutAudio = classicOnly with
        {
            Paired = false,
            AdvertisedServiceUuids = [],
        };
        Assert.IsFalse(BluezDbusHelpers.IsClassicAudioOnlyDevice(bleWithoutAudio, hasJieliService: false, hasMainService: false));
    }

    [TestMethod]
    public void IsBleOnlyDeviceRequiresUnpairedAndNoClassicAudioUuids()
    {
        var unpairedBle = new BluezDeviceSnapshot(
            ObjectPath: "/org/bluez/hci0/dev_BB_BB_BB_BB_BB_BB",
            Address: "BB:BB:BB:BB:BB:BB",
            Name: "QCY MeloBuds N65-APP",
            Alias: "QCY MeloBuds N65-APP",
            Paired: false,
            Connected: true,
            ServicesResolved: true,
            Rssi: -55,
            BatteryPercentage: null,
            ManufacturerData: new Dictionary<ushort, byte[]>(),
            AdvertisedServiceUuids: [QcyUuids.JieliService]);

        Assert.IsTrue(BluezDbusHelpers.IsBleOnlyDevice(unpairedBle));
        Assert.IsFalse(BluezDbusHelpers.IsBleOnlyDevice(unpairedBle with { Paired = true }));
        Assert.IsFalse(BluezDbusHelpers.IsBleOnlyDevice(unpairedBle with
        {
            AdvertisedServiceUuids = [QcyUuids.JieliService, Guid.Parse("0000110b-0000-1000-8000-00805f9b34fb")],
        }));
    }

    private static BluetoothDeviceInfo CreateDevice(ushort vendorId, ulong ble, ulong? control, ulong? other) =>
        new(
            "/org/bluez/hci0/dev_11_22_33_44_55_66",
            QcyUuids.ModelName(vendorId),
            ble,
            control,
            other,
            vendorId,
            -55,
            80,
            80,
            90,
            false,
            false,
            false,
            DateTimeOffset.UtcNow);

    private sealed class FakeJieliConnection(string name, ulong address) : IBluetoothDeviceConnection
    {
        private bool _gameMode;

        public string Name { get; } = name;
        public ulong BluetoothAddress { get; } = address;
        public Guid ServiceUuid => QcyUuids.JieliService;
        public bool IsConnected => true;

        public IReadOnlyCollection<GattCharacteristicInfo> Characteristics { get; } =
        [
            new GattCharacteristicInfo(QcyUuids.JieliCommand, false, true, false),
            new GattCharacteristicInfo(QcyUuids.JieliNotification, false, false, true),
        ];

        public event EventHandler? Disconnected
        {
            add { }
            remove { }
        }

        public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

        public Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
            Task.FromResult(Array.Empty<byte>());

        public Task WriteAsync(Guid characteristicUuid, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
        {
            var messages = QcyJieliFrame.Parse(value.Span);
            foreach (var message in messages)
            {
                foreach (var command in message.Commands)
                {
                    if (command.Opcode == 0xFE && command.Parameters.Length >= 1)
                    {
                        var requestedOpcode = command.Parameters[0];
                        byte[]? responseCommand = requestedOpcode switch
                        {
                            0x2F => [0x2F, 0x03, 88, 84, 95],
                            0x4A => [0x4A, 0x01, _gameMode ? (byte)0x01 : (byte)0x00],
                            _ => null,
                        };

                        byte[] body = responseCommand is not null
                            ? [0x00, message.Sequence, .. responseCommand]
                            : [0x00, message.Sequence];

                        EmitJieliResponse(body);
                    }
                    else if (command.Opcode == 0x4A && command.Parameters.Length >= 1)
                    {
                        _gameMode = command.Parameters[0] == 0x01;
                        EmitJieliResponse([0x00, message.Sequence]);
                    }
                    else
                    {
                        EmitJieliResponse([0x00, message.Sequence]);
                    }
                }
            }

            return Task.CompletedTask;
        }

        private void EmitJieliResponse(byte[] body)
        {
            var frame = new byte[body.Length + 8];
            frame[0] = 0xFE;
            frame[1] = 0xDC;
            frame[2] = 0xBA;
            frame[3] = 0x00;
            frame[4] = 0xFF;
            frame[5] = (byte)(body.Length >> 8);
            frame[6] = (byte)(body.Length & 0xFF);
            body.CopyTo(frame, 7);
            frame[^1] = 0xEF;

            ValueChanged?.Invoke(this, new GattValueChangedEventArgs(QcyUuids.JieliNotification, frame));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
