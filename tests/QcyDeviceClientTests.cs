using System.Diagnostics;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Device;
using OpenQCY_Desktop.Protocol;

namespace OpenQCY.Desktop.Tests;

[TestClass]
public sealed class QcyDeviceClientTests
{
    [TestMethod]
    public void CandidateOrderingPrefersBleAddressAndJieliServiceForN65()
    {
        var n65 = new BluetoothDeviceInfo(
            "n65",
            "QCY MeloBuds N65",
            BluetoothAddress: 0x112233445566,
            ControlAddress: 0xAABBCCDDEEFF,
            OtherAddress: 0x010203040506,
            VendorId: QcyUuids.N65VendorId,
            SignalStrength: -50,
            LeftBattery: 100,
            RightBattery: 100,
            CaseBattery: 100,
            LeftCharging: false,
            RightCharging: false,
            CaseCharging: false,
            LastSeen: DateTimeOffset.UtcNow);

        CollectionAssert.AreEqual(
            new ulong[] { 0x112233445566, 0xAABBCCDDEEFF, 0x010203040506 },
            WindowsBluetoothTransport.GetCandidateAddresses(n65));
        CollectionAssert.AreEqual(
            new[] { QcyUuids.JieliService, QcyUuids.MainService },
            WindowsBluetoothTransport.GetCandidateServiceUuids(QcyUuids.N65VendorId));
    }

    [TestMethod]
    public void CandidateOrderingPrefersControlAddressAndMainServiceForN70()
    {
        var n70 = new BluetoothDeviceInfo(
            "n70",
            "QCY MeloBuds N70",
            BluetoothAddress: 0x112233445566,
            ControlAddress: 0xAABBCCDDEEFF,
            OtherAddress: null,
            VendorId: QcyUuids.N70BlackVendorId,
            SignalStrength: -50,
            LeftBattery: 100,
            RightBattery: 100,
            CaseBattery: 100,
            LeftCharging: false,
            RightCharging: false,
            CaseCharging: false,
            LastSeen: DateTimeOffset.UtcNow);

        CollectionAssert.AreEqual(
            new ulong[] { 0xAABBCCDDEEFF, 0x112233445566 },
            WindowsBluetoothTransport.GetCandidateAddresses(n70));
        CollectionAssert.AreEqual(
            new[] { QcyUuids.MainService, QcyUuids.JieliService },
            WindowsBluetoothTransport.GetCandidateServiceUuids(QcyUuids.N70BlackVendorId));
    }

    [TestMethod]
    public async Task N65GameModeSendsExpectedFrameAndHandlesAck()
    {
        await using var connection = new FakeJieliConnection(disconnectImmediatelyOnGameMode: false);
        await using var client = await QcyDeviceClient.CreateAsync(connection);

        Assert.IsTrue(client.IsJieli);
        Assert.AreEqual("2.0.13", client.State.FirmwareVersion);
        Assert.IsFalse(client.State.GameModeEnabled);

        await client.SetGameModeAsync(true);

        Assert.IsTrue(client.State.GameModeEnabled);
        var lastWrite = connection.Writes[^1];
        Assert.AreEqual((byte)0x4A, lastWrite[8]);
        Assert.AreEqual((byte)0x02, lastWrite[9]);
        Assert.AreEqual((byte)0x01, lastWrite[10]);
        Assert.AreEqual((byte)0x00, lastWrite[11]);
    }

    [TestMethod]
    public async Task N65GameModeToleratesImmediateLinkRestartAfterWrite()
    {
        await using var connection = new FakeJieliConnection(disconnectImmediatelyOnGameMode: true);
        await using var client = await QcyDeviceClient.CreateAsync(connection);

        await client.SetGameModeAsync(true);

        Assert.IsTrue(client.State.GameModeEnabled);
        Assert.IsFalse(client.State.IsConnected);
    }

    [TestMethod]
    public async Task DisposeDuringInFlightCommandDoesNotThrowObjectDisposedException()
    {
        await using var connection = new FakeJieliConnection(disconnectImmediatelyOnGameMode: false, stallWrites: true);
        var client = await QcyDeviceClient.CreateAsync(connection);

        connection.StallNextWrite = true;
        var pendingTask = client.SetDynamicEqualizerAsync(true);
        await connection.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await client.DisposeAsync();

        try
        {
            await pendingTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
            Assert.Fail("DisposeAsync should cancel in-flight commands without leaking ObjectDisposedException.");
        }
    }

    [TestMethod]
    public async Task CreateAsyncConfirmsHandshakeOnlyOnSuccess()
    {
        await using var okConnection = new FakeJieliConnection(disconnectImmediatelyOnGameMode: false);
        await using var client = await QcyDeviceClient.CreateAsync(okConnection);
        Assert.IsTrue(okConnection.HandshakeConfirmed);

        await using var failConnection = new FakeJieliConnection(
            disconnectImmediatelyOnGameMode: false,
            failSubscribe: true);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => QcyDeviceClient.CreateAsync(failConnection));
        Assert.IsFalse(failConnection.HandshakeConfirmed);
        Assert.IsTrue(failConnection.Disposed);
    }

    [TestMethod]
    public async Task SendAndAwaitAsyncFastFailsWhenConnectionOrStateIsDisconnected()
    {
        // Case 1: _connection.IsConnected becomes false before Disconnected event arrives
        await using var conn1 = new FakeJieliConnection(disconnectImmediatelyOnGameMode: false);
        await using var client1 = await QcyDeviceClient.CreateAsync(conn1);
        var writesBefore1 = conn1.Writes.Count;
        conn1.ForceConnectionConnected(false);

        var sw1 = Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidOperationException>(() => client1.SetDynamicEqualizerAsync(true));
        sw1.Stop();
        Assert.IsLessThan(500, sw1.ElapsedMilliseconds, $"Expected fast-fail, took {sw1.ElapsedMilliseconds}ms");
        Assert.AreEqual(writesBefore1, conn1.Writes.Count);

        // Also verify acceptDisconnectAfterWrite (SetGameModeAsync) does NOT mask a pre-write dead link
        await Assert.ThrowsAsync<InvalidOperationException>(() => client1.SetGameModeAsync(true));
        Assert.AreEqual(writesBefore1, conn1.Writes.Count);

        // Case 2: State.IsConnected is false (Disconnected event fired)
        await using var conn2 = new FakeJieliConnection(disconnectImmediatelyOnGameMode: false);
        await using var client2 = await QcyDeviceClient.CreateAsync(conn2);
        var writesBefore2 = conn2.Writes.Count;
        conn2.SimulateDisconnect();
        Assert.IsFalse(client2.State.IsConnected);

        var sw2 = Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidOperationException>(() => client2.RefreshBatteryAsync());
        sw2.Stop();
        Assert.IsLessThan(500, sw2.ElapsedMilliseconds, $"Expected fast-fail, took {sw2.ElapsedMilliseconds}ms");
        Assert.AreEqual(writesBefore2, conn2.Writes.Count);
    }

    private sealed class FakeJieliConnection(
        bool disconnectImmediatelyOnGameMode,
        bool stallWrites = false,
        bool failSubscribe = false) : IBluetoothDeviceConnection, IExplicitDisconnectConnection
    {
        public List<byte[]> Writes { get; } = [];
        public bool StallNextWrite { get; set; }
        public bool HandshakeConfirmed { get; private set; }
        public bool DisconnectRequestedOnDispose { get; private set; }
        public bool Disposed { get; private set; }
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => "QCY MeloBuds N65";
        public ulong BluetoothAddress => 0x112233445566;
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
            failSubscribe
                ? Task.FromException(new InvalidOperationException("Simulated subscribe failure"))
                : Task.CompletedTask;

        public void ConfirmHandshake() => HandshakeConfirmed = true;
        public void RequestDisconnectOnDispose() => DisconnectRequestedOnDispose = true;
        public void ForceConnectionConnected(bool connected) => IsConnected = connected;
        public void SimulateDisconnect()
        {
            IsConnected = false;
            Disconnected?.Invoke(this, EventArgs.Empty);
        }

        public async Task WriteAsync(
            Guid characteristicUuid,
            ReadOnlyMemory<byte> value,
            CancellationToken cancellationToken = default)
        {
            var bytes = value.ToArray();
            Writes.Add(bytes);

            if (stallWrites && StallNextWrite)
            {
                WriteStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return;
            }

            if (bytes.Length < 10)
            {
                return;
            }

            var sequence = bytes[7];
            var opcode = bytes[8];

            if (opcode == 0xFE && bytes.Length >= 11)
            {
                var queried = bytes[10];
                byte[]? payload = queried switch
                {
                    0x30 => [0x30, 0x03, 0x02, 0x00, 0x0D],
                    0x2F => [0x2F, 0x03, 100, 95, 80],
                    0x17 => [0x17, 0x03, 0x02, 0x00, 0x00],
                    0x4A => [0x4A, 0x02, 0x00, 0x00],
                    0x23 => [0x23, 0x01, 0x00],
                    0x27 => [0x27, 0x01, 0x00],
                    0x16 => [0x16, 0x01, 50],
                    0x2B => [0x2B, 0x04, 0x01, 0x06, 0x02, 0x05],
                    0x22 => [0x22, 0x03, 0x01, 0x88, 0xFA],
                    _ => null,
                };

                if (payload is not null)
                {
                    EmitResponse(sequence, payload);
                }

                return;
            }

            if (opcode == 0x4A && disconnectImmediatelyOnGameMode)
            {
                IsConnected = false;
                _ = Task.Run(() => Disconnected?.Invoke(this, EventArgs.Empty));
                return;
            }

            EmitResponse(sequence, []);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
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
            frame[7] = 0x00; // status OK
            frame[8] = sequence;
            qcyPayload.CopyTo(frame.AsSpan(9));
            frame[^1] = 0xEF;
            _ = Task.Run(() => ValueChanged?.Invoke(this, new GattValueChangedEventArgs(QcyUuids.JieliNotification, frame)));
        }
    }
}
