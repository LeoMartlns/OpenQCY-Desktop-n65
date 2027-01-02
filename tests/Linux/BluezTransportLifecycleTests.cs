using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Bluetooth.Linux;
using OpenQCY_Desktop.Protocol;
using Tmds.DBus.Protocol;

namespace OpenQCY.Linux.Tests;

[TestClass]
public sealed class BluezTransportLifecycleTests
{
    private const ulong BleAddress = 0xBBBBBBBBBBBBUL;
    private const ulong AudioAddress = 0xAAAAAAAAAAAAUL;
    private const ulong OtherAddress = 0xCCCCCCCCCCCCUL;

    private const string AdapterPath = "/org/bluez/hci0";
    private const string BleDevicePath = "/org/bluez/hci0/dev_BB_BB_BB_BB_BB_BB";
    private const string AudioDevicePath = "/org/bluez/hci0/dev_AA_AA_AA_AA_AA_AA";
    private const string OtherDevicePath = "/org/bluez/hci0/dev_CC_CC_CC_CC_CC_CC";

    private const string JieliServicePath = BleDevicePath + "/service0010";
    private const string JieliCmdCharPath = JieliServicePath + "/char0011";
    private const string JieliNotifyCharPath = JieliServicePath + "/char0012";

    private static readonly Guid AudioSinkUuid = Guid.Parse("0000110b-0000-1000-8000-00805f9b34fb");
    private static readonly Guid AvrcpUuid = Guid.Parse("0000110e-0000-1000-8000-00805f9b34fb");
    private static readonly Guid HfpUuid = Guid.Parse("0000111e-0000-1000-8000-00805f9b34fb");

    [TestMethod]
    public async Task FindPairedQcyDevicesSkipsN65ClassicAudioOnlyDevice()
    {
        var dbus = new FakeBluezDbusClient
        {
            SnapshotProvider = _ => new ManagedObjectsSnapshot(
                [new BluezAdapterSnapshot(AdapterPath, true, false)],
                [CreateClassicAudioDevice(AudioDevicePath, "AA:AA:AA:AA:AA:AA", "QCY MeloBuds N65", connected: true)],
                [],
                []),
        };

        await using var transport = CreateFastTransport(dbus);
        var devices = await transport.FindPairedQcyDevicesAsync();

        Assert.AreEqual(0, devices.Count);
    }

    [TestMethod]
    public async Task FindPairedQcyDevicesPreservesSingleDualModeN70WithoutCachedA001()
    {
        var dbus = new FakeBluezDbusClient
        {
            SnapshotProvider = _ => new ManagedObjectsSnapshot(
                [new BluezAdapterSnapshot(AdapterPath, true, false)],
                [CreateClassicAudioDevice(AudioDevicePath, "AA:AA:AA:AA:AA:AA", "QCY MeloBuds N70", connected: true)],
                [],
                []),
        };

        await using var transport = CreateFastTransport(dbus);
        var devices = await transport.FindPairedQcyDevicesAsync();

        Assert.AreEqual(1, devices.Count);
        Assert.AreEqual(AudioAddress, devices[0].BluetoothAddress);
        Assert.AreEqual(QcyUuids.N70BlackVendorId, devices[0].VendorId);
    }

    [TestMethod]
    public async Task FindPairedQcyDevicesSkipsClassicAudioDeviceWhenBleCandidateExists()
    {
        var dbus = new FakeBluezDbusClient
        {
            SnapshotProvider = _ => new ManagedObjectsSnapshot(
                [new BluezAdapterSnapshot(AdapterPath, true, false)],
                [
                    CreateClassicAudioDevice(AudioDevicePath, "AA:AA:AA:AA:AA:AA", "QCY MeloBuds N70", connected: true),
                    CreateN70BleDevice(BleDevicePath, "BB:BB:BB:BB:BB:BB", paired: true, connected: false, servicesResolved: false),
                ],
                [new BluezServiceSnapshot(JieliServicePath, BleDevicePath, QcyUuids.MainService)],
                []),
        };

        await using var transport = CreateFastTransport(dbus);
        var devices = await transport.FindPairedQcyDevicesAsync();

        Assert.AreEqual(1, devices.Count);
        Assert.AreEqual(BleAddress, devices[0].BluetoothAddress);
    }

    [TestMethod]
    public async Task ConnectAsyncExcludesN65ClassicAudioControlAddressWithoutStalling()
    {
        var dbus = new FakeBluezDbusClient
        {
            SnapshotProvider = _ => new ManagedObjectsSnapshot(
                [new BluezAdapterSnapshot(AdapterPath, true, false)],
                [CreateClassicAudioDevice(AudioDevicePath, "AA:AA:AA:AA:AA:AA", "QCY MeloBuds N65", connected: true)],
                [],
                []),
        };

        var n65Info = CreateN65DeviceInfo(BleAddress, AudioAddress, null);
        await using var transport = CreateFastTransport(
            dbus,
            servicesResolvedTimeout: TimeSpan.FromSeconds(5));

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => transport.ConnectAsync(n65Info));
        sw.Stop();

        Assert.IsLessThan(1000, sw.ElapsedMilliseconds, $"Expected fast failure, took {sw.ElapsedMilliseconds}ms");
        Assert.AreEqual(0, dbus.CurrentSession.ConnectCalls.Count);
        StringAssert.Contains(ex.Message, "skipped classic BR/EDR audio device");
    }

    [TestMethod]
    public async Task ConnectAsyncAbortsRemainingFallbacksWhenLiveBleDropsBeforeServicesResolved()
    {
        var getObjectsCount = 0;
        var dbus = new FakeBluezDbusClient
        {
            SnapshotProvider = _ =>
            {
                getObjectsCount++;
                var bleConnected = getObjectsCount == 1 ? false : false;
                return new ManagedObjectsSnapshot(
                    [new BluezAdapterSnapshot(AdapterPath, true, false)],
                    [
                        CreateN65BleDevice(BleDevicePath, "BB:BB:BB:BB:BB:BB", paired: false, connected: bleConnected, servicesResolved: false),
                        CreateN65BleDevice(OtherDevicePath, "CC:CC:CC:CC:CC:CC", paired: false, connected: false, servicesResolved: false),
                    ],
                    [],
                    []);
            },
        };

        var n65Info = CreateN65DeviceInfo(BleAddress, AudioAddress, OtherAddress);
        await using var transport = CreateFastTransport(dbus);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => transport.ConnectAsync(n65Info));

        StringAssert.Contains(ex.Message, "BLE link dropped before GATT services resolved");
        Assert.AreEqual(true, ex.Data["AttemptedLiveBleHandshake"]);
        CollectionAssert.AreEqual(new[] { BleDevicePath }, dbus.CurrentSession.ConnectCalls);
    }

    [TestMethod]
    public async Task WaitForServicesResolvedExitsImmediatelyForSoleClassicAudioOnlyCandidate()
    {
        var dbus = new FakeBluezDbusClient
        {
            SnapshotProvider = _ => new ManagedObjectsSnapshot(
                [new BluezAdapterSnapshot(AdapterPath, true, false)],
                [CreateClassicAudioDevice(AudioDevicePath, "AA:AA:AA:AA:AA:AA", "QCY MeloBuds N70", connected: true, servicesResolved: false)],
                [],
                []),
        };

        var n70Info = CreateN70DeviceInfo(AudioAddress, null);
        await using var transport = CreateFastTransport(
            dbus,
            servicesResolvedTimeout: TimeSpan.FromSeconds(5));

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => transport.ConnectAsync(n70Info));
        sw.Stop();

        Assert.IsLessThan(1000, sw.ElapsedMilliseconds, $"WaitForServicesResolvedAsync stalled for {sw.ElapsedMilliseconds}ms");
        StringAssert.Contains(ex.Message, "A001/A002 GATT service not found");
    }

    [TestMethod]
    public async Task ConnectDeviceAsyncRecoversFromDisconnectedExceptionAndPassesFreshSession()
    {
        var bleConnected = false;
        var dbus = new FakeBluezDbusClient();
        var firstSession = dbus.CurrentSession;
        firstSession.OnConnectDevice = (_, _) =>
        {
            throw new BluezDisconnectedException("D-Bus connection closed");
        };

        dbus.SessionFactory = () =>
        {
            var next = new FakeBluezDbusSession
            {
                OnConnectDevice = (_, _) =>
                {
                    bleConnected = true;
                    return Task.CompletedTask;
                },
                GetConnectedPropertyHandler = (_, _) => Task.FromResult(true),
            };
            return next;
        };

        dbus.SnapshotProvider = _ => CreateConnectedN65Snapshot(paired: false, connected: bleConnected, servicesResolved: bleConnected);

        await using var transport = CreateFastTransport(dbus);
        await using var connection = await transport.ConnectAsync(CreateN65DeviceInfo(BleAddress, null, null));

        Assert.IsTrue(firstSession.Disposed);
        Assert.AreNotSame(firstSession, dbus.CurrentSession);
        Assert.AreEqual(1, dbus.ResetCount);
        Assert.IsTrue(connection.IsConnected);

        await connection.SubscribeAsync(QcyUuids.JieliNotification);
        CollectionAssert.AreEqual(new[] { JieliNotifyCharPath }, dbus.CurrentSession.StartNotifyCalls);
    }

    [TestMethod]
    public async Task ConnectDeviceAsyncHandlesInProgressWithinBudgetAndSucceedsWhenConnected()
    {
        var attempts = 0;
        var connected = false;
        var dbus = new FakeBluezDbusClient();
        dbus.CurrentSession.OnConnectDevice = (_, _) =>
        {
            attempts++;
            if (attempts <= 2)
            {
                throw new DBusException("org.bluez.Error.InProgress", "In Progress");
            }

            connected = true;
            return Task.CompletedTask;
        };
        dbus.CurrentSession.GetConnectedPropertyHandler = (_, _) =>
        {
            if (attempts >= 2)
            {
                connected = true;
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        };
        dbus.SnapshotProvider = _ => CreateConnectedN65Snapshot(paired: false, connected: connected, servicesResolved: connected);

        await using var transport = CreateFastTransport(
            dbus,
            connectInProgressBudget: TimeSpan.FromMilliseconds(500),
            connectInProgressPollInterval: TimeSpan.FromMilliseconds(15));

        await using var connection = await transport.ConnectAsync(CreateN65DeviceInfo(BleAddress, null, null));

        Assert.IsTrue(connection.IsConnected);
        Assert.AreEqual(2, attempts);
    }

    [TestMethod]
    public async Task ConnectDeviceAsyncFailsAfterInProgressBudgetExhausted()
    {
        var attempts = 0;
        var dbus = new FakeBluezDbusClient();
        dbus.CurrentSession.OnConnectDevice = (_, _) =>
        {
            attempts++;
            throw new DBusException("org.bluez.Error.InProgress", "In Progress");
        };
        dbus.CurrentSession.GetConnectedPropertyHandler = (_, _) => Task.FromResult(false);
        dbus.SnapshotProvider = _ => CreateConnectedN65Snapshot(paired: false, connected: false, servicesResolved: false);

        await using var transport = CreateFastTransport(
            dbus,
            connectInProgressBudget: TimeSpan.FromMilliseconds(90),
            connectInProgressPollInterval: TimeSpan.FromMilliseconds(20));

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => transport.ConnectAsync(CreateN65DeviceInfo(BleAddress, null, null)));

        StringAssert.Contains(ex.Message, "In Progress");
        Assert.IsGreaterThanOrEqualTo(1, attempts);
    }

    [TestMethod]
    public async Task ScanForQcyDevicesClearsDiscoveryFilterInFinallyOnCompletionAndCancellation()
    {
        var dbus = new FakeBluezDbusClient
        {
            SnapshotProvider = _ => new ManagedObjectsSnapshot(
                [new BluezAdapterSnapshot(AdapterPath, true, false)],
                [],
                [],
                []),
        };

        await using var transport = CreateFastTransport(dbus);
        var result = await transport.ScanForQcyDevicesAsync(TimeSpan.FromMilliseconds(30));

        Assert.AreEqual(0, result.Count);
        Assert.AreEqual(1, dbus.CurrentSession.SetLeFilterCalls.Count);
        Assert.AreEqual(1, dbus.CurrentSession.ClearFilterCalls.Count);

        using var cts = new CancellationTokenSource();
        dbus.CurrentSession.OnStartDiscovery = (_, _) =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => transport.ScanForQcyDevicesAsync(TimeSpan.FromSeconds(2), cts.Token));

        Assert.AreEqual(2, dbus.CurrentSession.ClearFilterCalls.Count);
    }

    [TestMethod]
    public async Task PostAttachConnectedFalseThrowsDisposesWatchesAndAbortsFallbacks()
    {
        var dbus = new FakeBluezDbusClient
        {
            SnapshotProvider = _ => new ManagedObjectsSnapshot(
                [new BluezAdapterSnapshot(AdapterPath, true, false)],
                [
                    CreateN65BleDevice(BleDevicePath, "BB:BB:BB:BB:BB:BB", paired: false, connected: true, servicesResolved: true),
                    CreateN65BleDevice(OtherDevicePath, "CC:CC:CC:CC:CC:CC", paired: false, connected: false, servicesResolved: false),
                ],
                [new BluezServiceSnapshot(JieliServicePath, BleDevicePath, QcyUuids.JieliService)],
                [
                    new BluezCharacteristicSnapshot(JieliCmdCharPath, JieliServicePath, QcyUuids.JieliCommand, ["write-without-response"]),
                    new BluezCharacteristicSnapshot(JieliNotifyCharPath, JieliServicePath, QcyUuids.JieliNotification, ["notify"]),
                ]),
        };

        // Post-attach check reports Connected == false
        dbus.CurrentSession.GetConnectedPropertyHandler = (_, _) => Task.FromResult(false);

        await using var transport = CreateFastTransport(dbus);
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => transport.ConnectAsync(CreateN65DeviceInfo(BleAddress, null, OtherAddress)));

        StringAssert.Contains(ex.Message, "Device disconnected before GATT monitoring started.");
        Assert.AreEqual(true, ex.Data["AttemptedLiveBleHandshake"]);
        Assert.AreEqual(0, dbus.CurrentSession.ConnectCalls.Count); // OtherAddress was NOT tried
        Assert.IsTrue(dbus.CurrentSession.DevicePropertiesWatches.All(w => w.Disposed));
        Assert.IsTrue(dbus.CurrentSession.InterfacesRemovedWatches.All(w => w.Disposed));
    }

    [TestMethod]
    public async Task InterfacesRemovedOnDeviceServiceOrCharacteristicMarksDisconnected()
    {
        foreach (var (removedPath, removedIface) in new[]
        {
            (BleDevicePath, "org.bluez.Device1"),
            (JieliServicePath, "org.bluez.GattService1"),
            (JieliNotifyCharPath, "org.bluez.GattCharacteristic1"),
        })
        {
            var session = CreateConnectedSession();
            await using var conn = await CreateConnectionAsync(session, allowBleDisconnectOnDispose: false);
            var disconnectedCount = 0;
            conn.Disconnected += (_, _) => disconnectedCount++;

            session.EmitInterfacesRemoved(removedPath, [removedIface]);

            Assert.IsFalse(conn.IsConnected, $"Expected disconnect for {removedPath}");
            Assert.AreEqual(1, disconnectedCount, $"Expected single Disconnected event for {removedPath}");
        }
    }

    [TestMethod]
    public async Task ServicesResolvedFalseVerifiesConnectedPropertyBeforeMarkingDisconnected()
    {
        var session = CreateConnectedSession();
        var connectedProperty = true;
        var propertyQueried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.GetConnectedPropertyHandler = (_, _) =>
        {
            propertyQueried.TrySetResult();
            return Task.FromResult(connectedProperty);
        };

        await using var conn = await CreateConnectionAsync(session, allowBleDisconnectOnDispose: false);
        var disconnectedCount = 0;
        conn.Disconnected += (_, _) => disconnectedCount++;

        // Transient GATT Service Changed: ServicesResolved=false while Connected=true
        session.EmitDevicePropertiesChanged(new BluezDevicePropertiesChange(Connected: null, ServicesResolved: false));
        await propertyQueried.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(30);

        Assert.IsTrue(conn.IsConnected);
        Assert.AreEqual(0, disconnectedCount);

        // Actual drop: ServicesResolved=false and Connected=false
        connectedProperty = false;
        var secondQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.GetConnectedPropertyHandler = (_, _) =>
        {
            secondQuery.TrySetResult();
            return Task.FromResult(false);
        };

        session.EmitDevicePropertiesChanged(new BluezDevicePropertiesChange(Connected: null, ServicesResolved: false));
        await secondQuery.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(30);

        Assert.IsFalse(conn.IsConnected);
        Assert.AreEqual(1, disconnectedCount);
    }

    [TestMethod]
    public async Task ReadWriteSubscribePropagateDisconnectOnBluezDisconnectErrors()
    {
        var exceptions = new Exception[]
        {
            new DBusException("org.bluez.Error.NotConnected", "Not Connected"),
            new DBusException("org.freedesktop.DBus.Error.UnknownObject", "Unknown object"),
            new DBusException("org.bluez.Error.DoesNotExist", "Does Not Exist"),
            new BluezDisconnectedException("Disconnected"),
        };

        foreach (var failure in exceptions)
        {
            // ReadAsync
            var readSession = CreateConnectedSession();
            readSession.OnRead = (_, _) => throw failure;
            await using (var conn = await CreateConnectionAsync(readSession, allowBleDisconnectOnDispose: false))
            {
                var count = 0;
                conn.Disconnected += (_, _) => count++;
                await Assert.ThrowsAsync<Exception>(() => conn.ReadAsync(QcyUuids.JieliCommand));
                Assert.IsFalse(conn.IsConnected);
                Assert.AreEqual(1, count);
            }

            // WriteAsync
            var writeSession = CreateConnectedSession();
            writeSession.OnWrite = (_, _, _, _) => throw failure;
            await using (var conn = await CreateConnectionAsync(writeSession, allowBleDisconnectOnDispose: false))
            {
                var count = 0;
                conn.Disconnected += (_, _) => count++;
                await Assert.ThrowsAsync<Exception>(() => conn.WriteAsync(QcyUuids.JieliCommand, new byte[] { 1 }));
                Assert.IsFalse(conn.IsConnected);
                Assert.AreEqual(1, count);
            }

            // SubscribeAsync
            var subSession = CreateConnectedSession();
            subSession.OnStartNotify = (_, _) => throw failure;
            await using (var conn = await CreateConnectionAsync(subSession, allowBleDisconnectOnDispose: false))
            {
                var count = 0;
                conn.Disconnected += (_, _) => count++;
                await Assert.ThrowsAsync<Exception>(() => conn.SubscribeAsync(QcyUuids.JieliNotification));
                Assert.IsFalse(conn.IsConnected);
                Assert.AreEqual(1, count);
            }
        }
    }

    [TestMethod]
    public async Task DisposeAsyncSkipsStopNotifyWhenAlreadyDisconnectedAndCallsWhenConnected()
    {
        var disconnectedSession = CreateConnectedSession();
        var conn1 = await CreateConnectionAsync(disconnectedSession, allowBleDisconnectOnDispose: false);
        await conn1.SubscribeAsync(QcyUuids.JieliNotification);
        disconnectedSession.EmitDevicePropertiesChanged(new BluezDevicePropertiesChange(Connected: false, ServicesResolved: null));
        Assert.IsFalse(conn1.IsConnected);

        await conn1.DisposeAsync();
        Assert.AreEqual(0, disconnectedSession.StopNotifyCalls.Count);

        var connectedSession = CreateConnectedSession();
        var conn2 = await CreateConnectionAsync(connectedSession, allowBleDisconnectOnDispose: false);
        await conn2.SubscribeAsync(QcyUuids.JieliNotification);
        Assert.IsTrue(conn2.IsConnected);

        await conn2.DisposeAsync();
        CollectionAssert.AreEqual(new[] { JieliNotifyCharPath }, connectedSession.StopNotifyCalls);
    }

    [TestMethod]
    public async Task ExplicitDisconnectCallsDeviceDisconnectStrictlyForUnpairedBleOnlyDevices()
    {
        // 1. Unpaired BLE-only before ConfirmHandshake (failed handshake) -> calls Disconnect
        var s1 = CreateConnectedSession();
        var c1 = await CreateConnectionAsync(s1, allowBleDisconnectOnDispose: true);
        await c1.DisposeAsync();
        CollectionAssert.AreEqual(new[] { BleDevicePath }, s1.DisconnectCalls);

        // 2. Unpaired BLE-only after ConfirmHandshake (normal standby/drop) -> does NOT call Disconnect
        var s2 = CreateConnectedSession();
        var c2 = await CreateConnectionAsync(s2, allowBleDisconnectOnDispose: true);
        c2.ConfirmHandshake();
        await c2.DisposeAsync();
        Assert.AreEqual(0, s2.DisconnectCalls.Count);

        // 3. Unpaired BLE-only after ConfirmHandshake + RequestDisconnectOnDispose (user disconnect) -> calls Disconnect
        var s3 = CreateConnectedSession();
        var c3 = await CreateConnectionAsync(s3, allowBleDisconnectOnDispose: true);
        c3.ConfirmHandshake();
        c3.RequestDisconnectOnDispose();
        await c3.DisposeAsync();
        CollectionAssert.AreEqual(new[] { BleDevicePath }, s3.DisconnectCalls);

        // 4. Paired or audio-capable device (allowBleDisconnectOnDispose = false) -> NEVER calls Disconnect even with RequestDisconnectOnDispose
        var s4 = CreateConnectedSession();
        var c4 = await CreateConnectionAsync(s4, allowBleDisconnectOnDispose: false);
        c4.RequestDisconnectOnDispose();
        await c4.DisposeAsync();
        Assert.AreEqual(0, s4.DisconnectCalls.Count);
    }

    [TestMethod]
    public async Task ConnectAsyncOnlyAllowsBleDisconnectOnDisposeForUnpairedBleOnlyDevice()
    {
        var dbus = new FakeBluezDbusClient();
        // Paired device -> must NOT call Device1.Disconnect on dispose
        dbus.SnapshotProvider = _ => CreateConnectedN65Snapshot(paired: true, connected: true, servicesResolved: true);
        await using var transport = CreateFastTransport(dbus);

        var connPaired = await transport.ConnectAsync(CreateN65DeviceInfo(BleAddress, null, null));
        ((IExplicitDisconnectConnection)connPaired).RequestDisconnectOnDispose();
        await connPaired.DisposeAsync();
        Assert.AreEqual(0, dbus.CurrentSession.DisconnectCalls.Count);

        // Unpaired BLE-only device -> DOES call Device1.Disconnect when handshake unconfirmed or requested
        dbus.SnapshotProvider = _ => CreateConnectedN65Snapshot(paired: false, connected: true, servicesResolved: true);
        var connUnpaired = await transport.ConnectAsync(CreateN65DeviceInfo(BleAddress, null, null));
        await connUnpaired.DisposeAsync();
        CollectionAssert.AreEqual(new[] { BleDevicePath }, dbus.CurrentSession.DisconnectCalls);
    }

    private static BluezBluetoothTransport CreateFastTransport(
        FakeBluezDbusClient dbus,
        TimeSpan? servicesResolvedTimeout = null,
        TimeSpan? connectInProgressBudget = null,
        TimeSpan? connectInProgressPollInterval = null) =>
        new(
            dbus,
            servicesResolvedTimeout: servicesResolvedTimeout ?? TimeSpan.FromMilliseconds(300),
            servicesResolvedFallbackAfter: TimeSpan.FromMilliseconds(100),
            servicesResolvedPollInterval: TimeSpan.FromMilliseconds(10),
            servicesResolvedSettleDelay: TimeSpan.Zero,
            connectInProgressBudget: connectInProgressBudget ?? TimeSpan.FromMilliseconds(300),
            connectInProgressPollInterval: connectInProgressPollInterval ?? TimeSpan.FromMilliseconds(15),
            scanStepDelay: TimeSpan.FromMilliseconds(10),
            stopDiscoveryPollInterval: TimeSpan.FromMilliseconds(10));

    private static FakeBluezDbusSession CreateConnectedSession() =>
        new()
        {
            GetConnectedPropertyHandler = (_, _) => Task.FromResult(true),
        };

    private static Task<BluezBluetoothDeviceConnection> CreateConnectionAsync(
        FakeBluezDbusSession session,
        bool allowBleDisconnectOnDispose) =>
        BluezBluetoothDeviceConnection.CreateAsync(
            session,
            BleDevicePath,
            "QCY MeloBuds N65-APP",
            BleAddress,
            QcyUuids.JieliService,
            [
                new BluezCharacteristicSnapshot(JieliCmdCharPath, JieliServicePath, QcyUuids.JieliCommand, ["read", "write-without-response"]),
                new BluezCharacteristicSnapshot(JieliNotifyCharPath, JieliServicePath, QcyUuids.JieliNotification, ["notify"]),
            ],
            CancellationToken.None,
            JieliServicePath,
            allowBleDisconnectOnDispose);

    private static ManagedObjectsSnapshot CreateConnectedN65Snapshot(bool paired, bool connected, bool servicesResolved) =>
        new(
            [new BluezAdapterSnapshot(AdapterPath, true, false)],
            [CreateN65BleDevice(BleDevicePath, "BB:BB:BB:BB:BB:BB", paired, connected, servicesResolved)],
            servicesResolved
                ? [new BluezServiceSnapshot(JieliServicePath, BleDevicePath, QcyUuids.JieliService)]
                : [],
            servicesResolved
                ? [
                    new BluezCharacteristicSnapshot(JieliCmdCharPath, JieliServicePath, QcyUuids.JieliCommand, ["write-without-response"]),
                    new BluezCharacteristicSnapshot(JieliNotifyCharPath, JieliServicePath, QcyUuids.JieliNotification, ["notify"]),
                ]
                : []);

    private static BluezDeviceSnapshot CreateClassicAudioDevice(
        string path,
        string address,
        string name,
        bool connected,
        bool servicesResolved = false) =>
        new(
            path,
            address,
            name,
            name,
            Paired: true,
            Connected: connected,
            ServicesResolved: servicesResolved,
            Rssi: null,
            BatteryPercentage: 80,
            ManufacturerData: new Dictionary<ushort, byte[]>(),
            AdvertisedServiceUuids: [AudioSinkUuid, AvrcpUuid, HfpUuid]);

    private static BluezDeviceSnapshot CreateN65BleDevice(
        string path,
        string address,
        bool paired,
        bool connected,
        bool servicesResolved) =>
        new(
            path,
            address,
            "QCY MeloBuds N65-APP",
            "QCY MeloBuds N65-APP",
            Paired: paired,
            Connected: connected,
            ServicesResolved: servicesResolved,
            Rssi: -55,
            BatteryPercentage: null,
            ManufacturerData: new Dictionary<ushort, byte[]>(),
            AdvertisedServiceUuids: [QcyUuids.JieliService]);

    private static BluezDeviceSnapshot CreateN70BleDevice(
        string path,
        string address,
        bool paired,
        bool connected,
        bool servicesResolved) =>
        new(
            path,
            address,
            "QCY MeloBuds N70",
            "QCY MeloBuds N70",
            Paired: paired,
            Connected: connected,
            ServicesResolved: servicesResolved,
            Rssi: -55,
            BatteryPercentage: null,
            ManufacturerData: new Dictionary<ushort, byte[]>(),
            AdvertisedServiceUuids: [QcyUuids.MainService]);

    private static BluetoothDeviceInfo CreateN65DeviceInfo(ulong ble, ulong? control, ulong? other) =>
        new(
            BleDevicePath,
            "QCY MeloBuds N65",
            ble,
            control,
            other,
            QcyUuids.N65VendorId,
            -55,
            90,
            90,
            100,
            false,
            false,
            false,
            DateTimeOffset.UtcNow);

    private static BluetoothDeviceInfo CreateN70DeviceInfo(ulong ble, ulong? control) =>
        new(
            AudioDevicePath,
            "QCY MeloBuds N70",
            ble,
            control,
            null,
            QcyUuids.N70BlackVendorId,
            -55,
            90,
            90,
            100,
            false,
            false,
            false,
            DateTimeOffset.UtcNow);

    private sealed class FakeBluezDbusClient : IBluezDbusClient
    {
        public FakeBluezDbusSession CurrentSession { get; private set; } = new();
        public Func<FakeBluezDbusSession>? SessionFactory { get; set; }
        public Func<CancellationToken, ManagedObjectsSnapshot>? SnapshotProvider { get; set; }
        public int ResetCount { get; private set; }

        public Task<IBluezDbusSession> GetSessionAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IBluezDbusSession>(CurrentSession);

        public Task ResetSessionAsync(IBluezDbusSession failedSession, CancellationToken cancellationToken)
        {
            if (ReferenceEquals(CurrentSession, failedSession))
            {
                ResetCount++;
                failedSession.Dispose();
                CurrentSession = SessionFactory?.Invoke() ?? new FakeBluezDbusSession();
            }

            return Task.CompletedTask;
        }

        public Task<ManagedObjectsSnapshot> GetManagedObjectsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(SnapshotProvider?.Invoke(cancellationToken) ?? new ManagedObjectsSnapshot([], [], [], []));

        public ValueTask DisposeAsync()
        {
            CurrentSession.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeWatch : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeBluezDbusSession : IBluezDbusSession
    {
        private readonly List<Action<BluezDevicePropertiesChange>> _devicePropHandlers = [];
        private readonly List<Action<string, IReadOnlyList<string>>> _interfacesRemovedHandlers = [];

        public bool Disposed { get; private set; }
        public List<string> ConnectCalls { get; } = [];
        public List<string> DisconnectCalls { get; } = [];
        public List<string> SetLeFilterCalls { get; } = [];
        public List<string> ClearFilterCalls { get; } = [];
        public List<string> StartNotifyCalls { get; } = [];
        public List<string> StopNotifyCalls { get; } = [];
        public List<FakeWatch> DevicePropertiesWatches { get; } = [];
        public List<FakeWatch> InterfacesRemovedWatches { get; } = [];

        public Func<string, CancellationToken, Task>? OnConnectDevice { get; set; }
        public Func<string, CancellationToken, Task>? OnStartDiscovery { get; set; }
        public Func<string, CancellationToken, Task<bool>>? GetConnectedPropertyHandler { get; set; }
        public Func<string, CancellationToken, Task<byte[]>>? OnRead { get; set; }
        public Func<string, ReadOnlyMemory<byte>, bool, CancellationToken, Task>? OnWrite { get; set; }
        public Func<string, CancellationToken, Task>? OnStartNotify { get; set; }

        public Task ConnectDeviceAsync(string devicePath, CancellationToken cancellationToken)
        {
            ConnectCalls.Add(devicePath);
            return OnConnectDevice?.Invoke(devicePath, cancellationToken) ?? Task.CompletedTask;
        }

        public Task DisconnectDeviceAsync(string devicePath, CancellationToken cancellationToken)
        {
            DisconnectCalls.Add(devicePath);
            return Task.CompletedTask;
        }

        public Task SetLeDiscoveryFilterAsync(string adapterPath, CancellationToken cancellationToken)
        {
            SetLeFilterCalls.Add(adapterPath);
            return Task.CompletedTask;
        }

        public Task ClearDiscoveryFilterAsync(string adapterPath, CancellationToken cancellationToken)
        {
            ClearFilterCalls.Add(adapterPath);
            return Task.CompletedTask;
        }

        public Task StartDiscoveryAsync(string adapterPath, CancellationToken cancellationToken) =>
            OnStartDiscovery?.Invoke(adapterPath, cancellationToken) ?? Task.CompletedTask;

        public Task StopDiscoveryAsync(string adapterPath, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<bool> GetDeviceConnectedPropertyAsync(string devicePath, CancellationToken cancellationToken) =>
            GetConnectedPropertyHandler?.Invoke(devicePath, cancellationToken) ?? Task.FromResult(true);

        public Task<byte[]> ReadCharacteristicAsync(string characteristicPath, CancellationToken cancellationToken) =>
            OnRead?.Invoke(characteristicPath, cancellationToken) ?? Task.FromResult(Array.Empty<byte>());

        public Task WriteCharacteristicAsync(
            string characteristicPath,
            ReadOnlyMemory<byte> value,
            bool writeWithoutResponse,
            CancellationToken cancellationToken) =>
            OnWrite?.Invoke(characteristicPath, value, writeWithoutResponse, cancellationToken) ?? Task.CompletedTask;

        public Task StartNotifyAsync(string characteristicPath, CancellationToken cancellationToken)
        {
            StartNotifyCalls.Add(characteristicPath);
            return OnStartNotify?.Invoke(characteristicPath, cancellationToken) ?? Task.CompletedTask;
        }

        public Task StopNotifyAsync(string characteristicPath, CancellationToken cancellationToken)
        {
            StopNotifyCalls.Add(characteristicPath);
            return Task.CompletedTask;
        }

        public Task<IDisposable> WatchCharacteristicValueChangedAsync(
            string characteristicPath,
            Action<byte[]> onValueChanged,
            CancellationToken cancellationToken) =>
            Task.FromResult<IDisposable>(new FakeWatch());

        public Task<IDisposable> WatchDevicePropertiesChangedAsync(
            string devicePath,
            Action<BluezDevicePropertiesChange> onChanged,
            Action<Exception> onError,
            CancellationToken cancellationToken)
        {
            var watch = new FakeWatch();
            DevicePropertiesWatches.Add(watch);
            _devicePropHandlers.Add(onChanged);
            return Task.FromResult<IDisposable>(watch);
        }

        public Task<IDisposable> WatchInterfacesRemovedAsync(
            Action<string, IReadOnlyList<string>> onInterfacesRemoved,
            Action<Exception> onError,
            CancellationToken cancellationToken)
        {
            var watch = new FakeWatch();
            InterfacesRemovedWatches.Add(watch);
            _interfacesRemovedHandlers.Add(onInterfacesRemoved);
            return Task.FromResult<IDisposable>(watch);
        }

        public void EmitDevicePropertiesChanged(BluezDevicePropertiesChange change)
        {
            foreach (var handler in _devicePropHandlers.ToArray())
            {
                handler(change);
            }
        }

        public void EmitInterfacesRemoved(string objectPath, IReadOnlyList<string> interfaces)
        {
            foreach (var handler in _interfacesRemovedHandlers.ToArray())
            {
                handler(objectPath, interfaces);
            }
        }

        public void Dispose() => Disposed = true;
    }
}
