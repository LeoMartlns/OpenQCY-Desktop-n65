using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Bluetooth.Linux;
using OpenQCY_Desktop.Device;
using OpenQCY_Desktop.Linux.Services;
using OpenQCY_Desktop.Linux.ViewModels;
using OpenQCY_Desktop.Protocol;
using OpenQCY_Desktop.Services;
using Tmds.DBus.Protocol;

namespace OpenQCY.Linux.Tests;

[TestClass]
public sealed class Gate2RegressionTests
{
    private const ulong BleAddress = 0xBBBBBBBBBBBBUL;
    private const ulong AudioAddress = 0xAAAAAAAAAAAAUL;
    private const ulong OtherAddress = 0xCCCCCCCCCCCCUL;
    private const string AdapterPath = "/org/bluez/hci0";
    private const string BleDevicePath = "/org/bluez/hci0/dev_BB_BB_BB_BB_BB_BB";
    private const string OtherDevicePath = "/org/bluez/hci0/dev_CC_CC_CC_CC_CC_CC";
    private const string JieliServicePath = BleDevicePath + "/service0010";
    private const string JieliCmdCharPath = JieliServicePath + "/char0011";
    private const string JieliNotifyCharPath = JieliServicePath + "/char0012";

    [TestMethod]
    public async Task Issue2TimelineLoopSimulation_DropsAtCapturedIntervalsAndA2dpConnected_PausesCleanlyWithoutLoop()
    {
        using var env = new TestEnv();
        var now = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var transport = new SimN65Transport
        {
            SystemBattery = new BluetoothBatteryInfo("QCY MeloBuds N65", 80, IsConnected: true),
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = BleAddress,
            KnownControlAddress = AudioAddress,
            SelectedNoiseMode = "Transparency",
            AutoApplyEnabled = true,
        });
        vm.UtcNow = () => now;
        vm.SetBluezConfigForTest(BluezConfigDiagnostics.ParseMainConf("[LE]\n#ConnectionSupervisionTimeout=400\n"));

        transport.DropOnNoiseSet = true;
        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.IsTrue(vm.IsReconnecting);
        Assert.AreEqual(1, vm.ConsecutiveUnstableDrops);
        vm.CancelPendingReconnectForTest();

        transport.DropOnNoiseSet = false;
        now = now.AddSeconds(18);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        Assert.IsTrue(vm.IsDeviceConnected);

        now = now.AddSeconds(3);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        Assert.AreEqual(2, vm.ConsecutiveUnstableDrops);
        Assert.IsTrue(vm.IsReconnecting);
        vm.CancelPendingReconnectForTest();

        now = now.AddSeconds(7);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        now = now.AddSeconds(4);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        Assert.IsTrue(vm.IsAutoReconnectPaused);
        Assert.IsFalse(vm.IsReconnecting);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);

        var connectsAtPause = transport.ConnectCount;
        for (var i = 0; i < 20; i++)
        {
            now = now.AddSeconds(30);
            await vm.RunBatteryRefreshTickAsync();
        }

        Assert.AreEqual(connectsAtPause, transport.ConnectCount);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task AsyncDispatch_StandbyOnDemand_Drop_UserDiscover_ThenDisconnect_MaintainsConsistentState()
    {
        using var env = new TestEnv();
        var now = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var transport = new SimN65Transport
        {
            FailConnectAsync = true,
            SystemBattery = new BluetoothBatteryInfo("QCY MeloBuds N65", 85, IsConnected: true),
        };
        var queued = new Queue<Action>();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = BleAddress,
            GameModeEnabled = false,
            AutoApplyEnabled = false,
        }, dispatchToUi: action =>
        {
            lock (queued) queued.Enqueue(action);
        });
        vm.UtcNow = () => now;

        for (var i = 0; i < 3; i++)
        {
            await vm.RunBatteryRefreshTickAsync();
            now = now.AddSeconds(65);
        }

        Assert.IsTrue(vm.IsAutoReconnectPaused);

        // Standby on-demand connect via ApplyProfileCommand
        transport.FailConnectAsync = false;
        await vm.ApplyProfileCommand.ExecuteAsync(null);
        FlushQueue(queued);
        Assert.IsTrue(vm.IsDeviceConnected);
        Assert.IsTrue(vm.IsAutoReconnectPaused);

        // Immediate unexpected drop -> queued async dispatch
        now = now.AddSeconds(2);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        FlushQueue(queued);
        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.IsFalse(vm.IsReconnecting);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);

        // Explicit user DiscoverDevicesCommand resets pause and connects
        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        FlushQueue(queued);
        Assert.IsFalse(vm.IsAutoReconnectPaused);
        Assert.IsTrue(vm.IsDeviceConnected);

        // Explicit user DisconnectDeviceCommand disconnects cleanly
        await vm.DisconnectDeviceCommand.ExecuteAsync(null);
        FlushQueue(queued);
        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.IsTrue(transport.LatestConnection!.DisconnectedOnDispose);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task BluezConnectionConcurrency_StressTest_MarkDisconnectedDisposeAndOperations()
    {
        for (var i = 0; i < 40; i++)
        {
            var session = new FakeDbusSession
            {
                GetConnectedPropertyHandler = (_, _) => Task.FromResult(true),
                OnRead = async (_, ct) =>
                {
                    await Task.Delay(1, ct);
                    throw new DBusException("org.bluez.Error.NotConnected", "Not Connected");
                },
                OnWrite = async (_, _, _, ct) =>
                {
                    await Task.Delay(1, ct);
                    throw new BluezDisconnectedException("Disconnected");
                },
            };

            var conn = await BluezBluetoothDeviceConnection.CreateAsync(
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
                allowBleDisconnectOnDispose: true);

            var disconnectedCount = 0;
            conn.Disconnected += (_, _) => Interlocked.Increment(ref disconnectedCount);

            await conn.SubscribeAsync(QcyUuids.JieliNotification);

            var t1 = Task.Run(() => session.EmitDevicePropertiesChanged(new BluezDevicePropertiesChange(false, false)));
            var t2 = Task.Run(() => session.EmitInterfacesRemoved(BleDevicePath, ["org.bluez.Device1"]));
            var t3 = Task.Run(async () =>
            {
                try { await conn.ReadAsync(QcyUuids.JieliCommand); }
                catch (Exception ex) when (ex is DBusException or ObjectDisposedException) { }
            });
            var t4 = Task.Run(async () =>
            {
                try { await conn.WriteAsync(QcyUuids.JieliCommand, new byte[] { 1 }); }
                catch (Exception ex) when (ex is BluezDisconnectedException or ObjectDisposedException) { }
            });
            var t5 = Task.Run(async () =>
            {
                await Task.Delay(i % 3);
                await conn.DisposeAsync();
            });

            await Task.WhenAll(t1, t2, t3, t4, t5);
            Assert.IsLessThanOrEqualTo(1, disconnectedCount);
            Assert.IsFalse(conn.IsConnected);
        }
    }

    // --- REGRESSION TESTS FOR REPRODUCED BUGS ---

    [TestMethod]
    public async Task BugRepro1_ManualDisconnectDuringInFlightConnect_DoesNotLeaveDeviceConnected()
    {
        using var env = new TestEnv();
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowConnectFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new SimN65Transport
        {
            OnConnectHook = async ct =>
            {
                connectEntered.TrySetResult();
                await allowConnectFinish.Task.WaitAsync(ct);
            },
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = BleAddress,
            AutoApplyEnabled = false,
        });

        var discoverTask = vm.DiscoverDevicesCommand.ExecuteAsync(null);
        await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await vm.DisconnectDeviceCommand.ExecuteAsync(null);
        allowConnectFinish.TrySetResult();
        await discoverTask;

        Assert.IsFalse(vm.IsDeviceConnected, "Device must not end up connected after DisconnectDeviceCommand completed.");
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task BugRepro2_StandbyOnDemand_DropDuringNoiseSet_DoesNotClobberStandbyStatus()
    {
        using var env = new TestEnv();
        var now = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var transport = new SimN65Transport
        {
            FailConnectAsync = true,
            SystemBattery = new BluetoothBatteryInfo("QCY MeloBuds N65", 85, IsConnected: true),
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = BleAddress,
            SelectedNoiseMode = "Noise cancellation",
            AutoApplyEnabled = false,
        });
        vm.UtcNow = () => now;

        for (var i = 0; i < 3; i++)
        {
            await vm.RunBatteryRefreshTickAsync();
            now = now.AddSeconds(65);
        }

        Assert.IsTrue(vm.IsAutoReconnectPaused);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);

        transport.FailConnectAsync = false;
        transport.DropOnNoiseSet = true;
        vm.SelectedNoiseMode = vm.Text.NoiseModeLabel("Transparency");

        await WaitUntilAsync(() => vm.SaveStatus.Contains("Not confirmed", StringComparison.OrdinalIgnoreCase));

        Assert.IsFalse(vm.IsDeviceConnected);
        Assert.IsFalse(vm.IsReconnecting);
        Assert.AreEqual("Standby (on-demand)", vm.ConnectionStatus);
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task BugRepro3a_BleDropBeforeServicesResolved_DuringInitialDiscover_DoesNotImmediatelyScanAndHammerConnect()
    {
        using var env = new TestEnv();
        var transport = new SimN65Transport
        {
            FailConnectWithMessage = "BB:BB:BB:BB:BB:BB: BLE link dropped before GATT services resolved",
        };
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = BleAddress,
            AutoApplyEnabled = false,
        });

        await vm.DiscoverDevicesCommand.ExecuteAsync(null);

        Assert.AreEqual(0, transport.ScanCount, "Should NOT launch active BLE scan right after a live BLE link drop.");
        Assert.AreEqual(1, transport.ConnectCount, "Should NOT hammer ConnectAsync twice in the same pass.");
        Assert.IsTrue(vm.IsReconnecting, "Should schedule 8s backoff retry after live BLE drop.");
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task BugRepro3b_BleDropBeforeServicesResolved_DuringScheduled8sRetry_Schedules20sBackoff()
    {
        using var env = new TestEnv();
        var now = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var transport = new SimN65Transport();
        var vm = env.CreateViewModel(transport, new DeviceProfile
        {
            ProfileVersion = 4,
            Language = AppLanguage.English,
            IsN65Model = true,
            KnownBluetoothAddress = BleAddress,
            AutoApplyEnabled = false,
        });
        vm.UtcNow = () => now;

        await vm.DiscoverDevicesCommand.ExecuteAsync(null);
        now = now.AddSeconds(5);
        transport.LatestConnection!.SimulateUnexpectedDrop();
        vm.CancelPendingReconnectForTest();

        transport.FailConnectWithMessage = "BB:BB:BB:BB:BB:BB: BLE link dropped before GATT services resolved";
        now = now.AddSeconds(8);
        await vm.DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);

        Assert.AreEqual(2, vm.ConsecutiveUnstableDrops);
        Assert.IsFalse(vm.IsAutoReconnectPaused);
        Assert.IsTrue(vm.IsReconnecting, "20s backoff retry should be scheduled after 8s retry failed.");
        await vm.ShutdownAsync();
    }

    [TestMethod]
    public async Task BugRepro4a_BluezTransport_ConnectAsync_ReFetchesSessionAcrossCandidateFallbackAfterReset()
    {
        var dbus = new FakeDbusClient();
        var s1 = dbus.CurrentSession;
        s1.OnConnectDevice = (_, _) =>
        {
            if (s1.Disposed)
            {
                throw new ObjectDisposedException("S1 already disposed");
            }

            throw new BluezDisconnectedException("D-Bus disconnected");
        };

        var s2 = new FakeDbusSession
        {
            GetConnectedPropertyHandler = (_, _) => Task.FromResult(true),
            OnConnectDevice = (path, _) =>
            {
                if (path == BleDevicePath)
                {
                    throw new DBusException("org.bluez.Error.Failed", "le-connection-abort-by-local");
                }

                return Task.CompletedTask;
            },
        };
        dbus.SessionFactory = () => s2;
        dbus.SnapshotProvider = _ => new ManagedObjectsSnapshot(
            [new BluezAdapterSnapshot(AdapterPath, true, false)],
            [
                new BluezDeviceSnapshot(BleDevicePath, "BB:BB:BB:BB:BB:BB", "QCY MeloBuds N65-APP", "QCY MeloBuds N65-APP", false, false, false, -55, null, new Dictionary<ushort, byte[]>(), [QcyUuids.JieliService]),
                new BluezDeviceSnapshot(OtherDevicePath, "CC:CC:CC:CC:CC:CC", "QCY MeloBuds N65-APP", "QCY MeloBuds N65-APP", false, false, false, -55, null, new Dictionary<ushort, byte[]>(), [QcyUuids.JieliService]),
            ],
            [new BluezServiceSnapshot(OtherDevicePath + "/service0010", OtherDevicePath, QcyUuids.JieliService)],
            [
                new BluezCharacteristicSnapshot(OtherDevicePath + "/service0010/char0011", OtherDevicePath + "/service0010", QcyUuids.JieliCommand, ["write-without-response"]),
                new BluezCharacteristicSnapshot(OtherDevicePath + "/service0010/char0012", OtherDevicePath + "/service0010", QcyUuids.JieliNotification, ["notify"]),
            ]);

        await using var transport = new BluezBluetoothTransport(
            dbus,
            servicesResolvedTimeout: TimeSpan.FromMilliseconds(200),
            servicesResolvedFallbackAfter: TimeSpan.FromMilliseconds(50),
            servicesResolvedPollInterval: TimeSpan.FromMilliseconds(10),
            servicesResolvedSettleDelay: TimeSpan.Zero);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            transport.ConnectAsync(new BluetoothDeviceInfo(BleDevicePath, "QCY N65", BleAddress, null, OtherAddress, QcyUuids.N65VendorId, -55, 90, 90, 100, false, false, false, DateTimeOffset.UtcNow)));

        Assert.IsFalse(ex.Message.Contains("ObjectDisposedException", StringComparison.OrdinalIgnoreCase) ||
                       ex.Message.Contains("S1 already disposed", StringComparison.OrdinalIgnoreCase),
            $"Fallback candidate used disposed session S1: {ex.Message}");
    }

    [TestMethod]
    public async Task BugRepro4b_BluezTransport_ScanForQcyDevices_UsesFreshSessionInFinallyAfterReset()
    {
        var dbus = new FakeDbusClient();
        var s1 = dbus.CurrentSession;
        var s2 = new FakeDbusSession();
        dbus.SessionFactory = () => s2;

        var getObjectsCalls = 0;
        dbus.SnapshotProvider = _ =>
        {
            getObjectsCalls++;
            if (getObjectsCalls == 2)
            {
                // Simulate TmdsBluezDbusClient.GetManagedObjectsAsync resetting S1 -> S2 on DisconnectedException
                dbus.ResetSessionAsync(s1, CancellationToken.None).GetAwaiter().GetResult();
            }

            return new ManagedObjectsSnapshot([new BluezAdapterSnapshot(AdapterPath, true, false)], [], [], []);
        };

        await using var transport = new BluezBluetoothTransport(
            dbus,
            scanStepDelay: TimeSpan.FromMilliseconds(10),
            stopDiscoveryPollInterval: TimeSpan.FromMilliseconds(10));

        await transport.ScanForQcyDevicesAsync(TimeSpan.FromMilliseconds(25));

        Assert.AreEqual(1, s2.StopDiscoveryCalls.Count, "finally should call StopDiscovery on the fresh session S2, not disposed S1.");
        Assert.AreEqual(1, s2.ClearFilterCalls.Count, "finally should call ClearDiscoveryFilter on the fresh session S2, not disposed S1.");
    }

    private static void FlushQueue(Queue<Action> queued)
    {
        while (true)
        {
            Action? next;
            lock (queued)
            {
                if (queued.Count == 0) break;
                next = queued.Dequeue();
            }

            next();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }

        Assert.Fail("Condition timed out.");
    }

    private sealed class TestEnv : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"openqcy-gate2r-{Guid.NewGuid():N}");

        public LinuxMainViewModel CreateViewModel(
            IBluetoothTransport transport,
            DeviceProfile profile,
            Action<Action>? dispatchToUi = null)
        {
            Directory.CreateDirectory(_root);
            var store = new ProfileStore(Path.Combine(_root, "profile.json"));
            store.Save(profile);
            var startup = new LinuxStartupService(Path.Combine(_root, "autostart"), () => "/usr/bin/openqcy-desktop");
            var log = new LinuxDiagnosticLog(Path.Combine(_root, "logs"));
            return new LinuxMainViewModel(transport, store, startup, log, dispatchToUi ?? (action => action()));
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        }
    }

    private sealed class SimN65Transport : IBluetoothTransport
    {
        public int ConnectCount { get; private set; }
        public int ScanCount { get; private set; }
        public SimN65Connection? LatestConnection { get; private set; }
        public BluetoothBatteryInfo? SystemBattery { get; set; }
        public bool FailConnectAsync { get; set; }
        public string? FailConnectWithMessage { get; set; }
        public bool DropOnNoiseSet { get; set; }
        public Func<CancellationToken, Task>? OnConnectHook { get; set; }

        public Task<BluetoothBatteryInfo?> FindWindowsBatteryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(SystemBattery);

        public Task<IReadOnlyList<BluetoothDeviceInfo>> FindPairedQcyDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BluetoothDeviceInfo>>(
            [
                new BluetoothDeviceInfo(BleDevicePath, "QCY MeloBuds N65", BleAddress, AudioAddress, null, QcyUuids.N65VendorId, -50, 90, 90, 100, false, false, false, DateTimeOffset.UtcNow),
            ]);

        public Task<IReadOnlyList<BluetoothDeviceInfo>> ScanForQcyDevicesAsync(TimeSpan duration, CancellationToken cancellationToken = default)
        {
            ScanCount++;
            return FindPairedQcyDevicesAsync(cancellationToken);
        }

        public async Task<IBluetoothDeviceConnection> ConnectAsync(BluetoothDeviceInfo device, CancellationToken cancellationToken = default)
        {
            ConnectCount++;
            if (OnConnectHook is not null)
            {
                await OnConnectHook(cancellationToken);
            }

            if (FailConnectWithMessage is not null)
            {
                throw new InvalidOperationException(FailConnectWithMessage);
            }

            if (FailConnectAsync)
            {
                throw new InvalidOperationException("No QCY control address was found in BlueZ.");
            }

            LatestConnection = new SimN65Connection(this);
            return LatestConnection;
        }
    }

    private sealed class SimN65Connection(SimN65Transport owner) : IBluetoothDeviceConnection, IExplicitDisconnectConnection
    {
        private bool _disconnectOnDispose;
        public bool DisconnectedOnDispose { get; private set; }
        public string Name => "QCY MeloBuds N65";
        public ulong BluetoothAddress => BleAddress;
        public Guid ServiceUuid => QcyUuids.JieliService;
        public bool IsConnected { get; private set; } = true;
        public IReadOnlyCollection<GattCharacteristicInfo> Characteristics { get; } =
        [
            new(QcyUuids.JieliCommand, false, true, false),
            new(QcyUuids.JieliNotification, false, false, true),
        ];

        public event EventHandler? Disconnected;
        public event EventHandler<GattValueChangedEventArgs>? ValueChanged;
        public void ConfirmHandshake() => _disconnectOnDispose = false;
        public void RequestDisconnectOnDispose() => _disconnectOnDispose = true;

        public void SimulateUnexpectedDrop()
        {
            if (!IsConnected) return;
            IsConnected = false;
            Disconnected?.Invoke(this, EventArgs.Empty);
        }

        public Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) => Task.FromResult(Array.Empty<byte>());
        public Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task WriteAsync(Guid characteristicUuid, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
        {
            var msg = QcyJieliFrame.Parse(value.Span)[0];
            var cmd = msg.Commands[0];
            if (cmd.Opcode == 0xFE && cmd.Parameters.Length >= 1)
            {
                byte[]? payload = cmd.Parameters[0] switch
                {
                    0x30 => [0x30, 0x03, 0x02, 0x00, 0x0D],
                    0x2F => [0x2F, 0x03, 95, 90, 100],
                    0x17 => [0x17, 0x03, 0x02, 0x00, 0x00],
                    0x4A => [0x4A, 0x02, 0x00, 0x00],
                    0x23 => [0x23, 0x01, 0x01],
                    0x27 => [0x27, 0x01, 0x00],
                    0x16 => [0x16, 0x01, 50],
                    0x2B => [0x2B, 0x04, 0x01, 0x06, 0x02, 0x05],
                    0x22 => [0x22, 0x03, 0x01, 0x88, 0xFA],
                    _ => null,
                };
                if (payload is not null) Emit(msg.Sequence, payload);
                return Task.CompletedTask;
            }

            if (cmd.Opcode == 0x17 && owner.DropOnNoiseSet)
            {
                SimulateUnexpectedDrop();
                throw new InvalidOperationException("BLE link dropped (0x08).");
            }

            Emit(msg.Sequence, []);
            return Task.CompletedTask;
        }

        private void Emit(byte seq, byte[] payload)
        {
            var len = payload.Length + 2;
            var frame = new byte[len + 8];
            frame[0] = 0xFE; frame[1] = 0xDC; frame[2] = 0xBA; frame[3] = 0x00; frame[4] = 0xFF;
            frame[5] = (byte)(len >> 8); frame[6] = (byte)len; frame[7] = 0x00; frame[8] = seq;
            payload.CopyTo(frame.AsSpan(9));
            frame[^1] = 0xEF;
            _ = Task.Run(() => ValueChanged?.Invoke(this, new GattValueChangedEventArgs(QcyUuids.JieliNotification, frame)));
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            if (_disconnectOnDispose) DisconnectedOnDispose = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeDbusClient : IBluezDbusClient
    {
        public FakeDbusSession CurrentSession { get; private set; } = new();
        public Func<FakeDbusSession>? SessionFactory { get; set; }
        public Func<CancellationToken, ManagedObjectsSnapshot>? SnapshotProvider { get; set; }

        public Task<IBluezDbusSession> GetSessionAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IBluezDbusSession>(CurrentSession);

        public Task ResetSessionAsync(IBluezDbusSession failedSession, CancellationToken cancellationToken)
        {
            if (ReferenceEquals(CurrentSession, failedSession))
            {
                failedSession.Dispose();
                CurrentSession = SessionFactory?.Invoke() ?? new FakeDbusSession();
            }

            return Task.CompletedTask;
        }

        public Task<ManagedObjectsSnapshot> GetManagedObjectsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(SnapshotProvider?.Invoke(cancellationToken) ?? new ManagedObjectsSnapshot([], [], [], []));

        public ValueTask DisposeAsync() { CurrentSession.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class FakeWatch : IDisposable { public void Dispose() { } }

    private sealed class FakeDbusSession : IBluezDbusSession
    {
        private readonly List<Action<BluezDevicePropertiesChange>> _propHandlers = [];
        private readonly List<Action<string, IReadOnlyList<string>>> _ifaceHandlers = [];
        public bool Disposed { get; private set; }
        public List<string> StopDiscoveryCalls { get; } = [];
        public List<string> ClearFilterCalls { get; } = [];
        public Func<string, CancellationToken, Task>? OnConnectDevice { get; set; }
        public Func<string, CancellationToken, Task<bool>>? GetConnectedPropertyHandler { get; set; }
        public Func<string, CancellationToken, Task<byte[]>>? OnRead { get; set; }
        public Func<string, ReadOnlyMemory<byte>, bool, CancellationToken, Task>? OnWrite { get; set; }

        public Task ConnectDeviceAsync(string devicePath, CancellationToken cancellationToken) =>
            OnConnectDevice?.Invoke(devicePath, cancellationToken) ?? Task.CompletedTask;
        public Task DisconnectDeviceAsync(string devicePath, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetLeDiscoveryFilterAsync(string adapterPath, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ClearDiscoveryFilterAsync(string adapterPath, CancellationToken cancellationToken)
        {
            ClearFilterCalls.Add(adapterPath);
            return Task.CompletedTask;
        }
        public Task StartDiscoveryAsync(string adapterPath, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopDiscoveryAsync(string adapterPath, CancellationToken cancellationToken)
        {
            StopDiscoveryCalls.Add(adapterPath);
            return Task.CompletedTask;
        }
        public Task<bool> GetDeviceConnectedPropertyAsync(string devicePath, CancellationToken cancellationToken) =>
            GetConnectedPropertyHandler?.Invoke(devicePath, cancellationToken) ?? Task.FromResult(true);
        public Task<byte[]> ReadCharacteristicAsync(string characteristicPath, CancellationToken cancellationToken) =>
            OnRead?.Invoke(characteristicPath, cancellationToken) ?? Task.FromResult(Array.Empty<byte>());
        public Task WriteCharacteristicAsync(string characteristicPath, ReadOnlyMemory<byte> value, bool writeWithoutResponse, CancellationToken cancellationToken) =>
            OnWrite?.Invoke(characteristicPath, value, writeWithoutResponse, cancellationToken) ?? Task.CompletedTask;
        public Task StartNotifyAsync(string characteristicPath, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopNotifyAsync(string characteristicPath, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IDisposable> WatchCharacteristicValueChangedAsync(string characteristicPath, Action<byte[]> onValueChanged, CancellationToken cancellationToken) =>
            Task.FromResult<IDisposable>(new FakeWatch());
        public Task<IDisposable> WatchDevicePropertiesChangedAsync(string devicePath, Action<BluezDevicePropertiesChange> onChanged, Action<Exception> onError, CancellationToken cancellationToken)
        {
            lock (_propHandlers) _propHandlers.Add(onChanged);
            return Task.FromResult<IDisposable>(new FakeWatch());
        }
        public Task<IDisposable> WatchInterfacesRemovedAsync(Action<string, IReadOnlyList<string>> onInterfacesRemoved, Action<Exception> onError, CancellationToken cancellationToken)
        {
            lock (_ifaceHandlers) _ifaceHandlers.Add(onInterfacesRemoved);
            return Task.FromResult<IDisposable>(new FakeWatch());
        }
        public void EmitDevicePropertiesChanged(BluezDevicePropertiesChange change)
        {
            Action<BluezDevicePropertiesChange>[] copy;
            lock (_propHandlers) copy = [.. _propHandlers];
            foreach (var h in copy) h(change);
        }
        public void EmitInterfacesRemoved(string path, IReadOnlyList<string> ifaces)
        {
            Action<string, IReadOnlyList<string>>[] copy;
            lock (_ifaceHandlers) copy = [.. _ifaceHandlers];
            foreach (var h in copy) h(path, ifaces);
        }
        public void Dispose() => Disposed = true;
    }
}
