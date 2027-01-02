using OpenQCY_Desktop.Bluetooth;
using Tmds.DBus.Protocol;

namespace OpenQCY_Desktop.Bluetooth.Linux;

internal sealed class BluezBluetoothDeviceConnection : IBluetoothDeviceConnection, IExplicitDisconnectConnection
{
    private const string DeviceInterface = TmdsBluezDbusClient.DeviceInterface;
    private const string GattServiceInterface = TmdsBluezDbusClient.GattServiceInterface;
    private const string GattCharacteristicInterface = TmdsBluezDbusClient.GattCharacteristicInterface;

    private sealed record CharacteristicEntry(
        string Path,
        GattCharacteristicInfo Info,
        bool CanWriteWithoutResponse);

    private readonly IBluezDbusSession _session;
    private readonly string _devicePath;
    private readonly string? _servicePath;
    private readonly bool _allowBleDisconnectOnDispose;
    private readonly Dictionary<Guid, CharacteristicEntry> _characteristics;
    private readonly HashSet<string> _characteristicPaths;
    private readonly Dictionary<Guid, IDisposable> _characteristicWatches = [];
    private readonly object _subscriptionLock = new();
    private IDisposable? _deviceWatch;
    private IDisposable? _interfacesRemovedWatch;
    private int _isConnected;
    private volatile bool _disconnectOnDispose;
    private int _disposed;

    private BluezBluetoothDeviceConnection(
        IBluezDbusSession session,
        string devicePath,
        string? servicePath,
        string name,
        ulong bluetoothAddress,
        Guid serviceUuid,
        Dictionary<Guid, CharacteristicEntry> characteristics,
        bool allowBleDisconnectOnDispose)
    {
        _session = session;
        _devicePath = devicePath;
        _servicePath = servicePath;
        _allowBleDisconnectOnDispose = allowBleDisconnectOnDispose;
        _disconnectOnDispose = allowBleDisconnectOnDispose;
        Name = string.IsNullOrWhiteSpace(name) ? "QCY device" : name;
        BluetoothAddress = bluetoothAddress;
        ServiceUuid = serviceUuid;
        _characteristics = characteristics;
        _characteristicPaths = characteristics.Values
            .Select(entry => entry.Path)
            .ToHashSet(StringComparer.Ordinal);
        _isConnected = 1;
    }

    public string Name { get; }
    public ulong BluetoothAddress { get; }
    public Guid ServiceUuid { get; }
    public bool IsConnected => Volatile.Read(ref _isConnected) != 0 && Volatile.Read(ref _disposed) == 0;

    public IReadOnlyCollection<GattCharacteristicInfo> Characteristics =>
        _characteristics.Values.Select(entry => entry.Info).ToArray();

    public event EventHandler? Disconnected;
    public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    public void ConfirmHandshake() => _disconnectOnDispose = false;

    public void RequestDisconnectOnDispose()
    {
        if (_allowBleDisconnectOnDispose)
        {
            _disconnectOnDispose = true;
        }
    }

    public static async Task<BluezBluetoothDeviceConnection> CreateAsync(
        IBluezDbusSession session,
        string devicePath,
        string name,
        ulong bluetoothAddress,
        Guid serviceUuid,
        IEnumerable<BluezCharacteristicSnapshot> characteristics,
        CancellationToken cancellationToken,
        string? servicePath = null,
        bool allowBleDisconnectOnDispose = false)
    {
        var entries = new Dictionary<Guid, CharacteristicEntry>();
        foreach (var item in characteristics)
        {
            var (canRead, canWrite, canWriteWithoutResponse, canNotify) =
                BluezDbusHelpers.ParseCharacteristicFlags(item.Flags);
            entries[item.Uuid] = new CharacteristicEntry(
                item.ObjectPath,
                new GattCharacteristicInfo(item.Uuid, canRead, canWrite, canNotify),
                canWriteWithoutResponse);
        }

        var deviceConnection = new BluezBluetoothDeviceConnection(
            session,
            devicePath,
            servicePath,
            name,
            bluetoothAddress,
            serviceUuid,
            entries,
            allowBleDisconnectOnDispose);

        try
        {
            await deviceConnection.AttachDeviceWatchAsync(cancellationToken);
            var stillConnected = await session.GetDeviceConnectedPropertyAsync(devicePath, cancellationToken);
            if (!stillConnected)
            {
                throw new InvalidOperationException("Device disconnected before GATT monitoring started.");
            }

            return deviceConnection;
        }
        catch
        {
            Interlocked.Exchange(ref deviceConnection._isConnected, 0);
            deviceConnection.DisposeWatches();
            throw;
        }
    }

    public async Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default)
    {
        var entry = GetCharacteristic(characteristicUuid);
        try
        {
            return await _session.ReadCharacteristicAsync(entry.Path, cancellationToken);
        }
        catch (Exception ex) when (IsDisconnectIndicatingException(ex))
        {
            MarkDisconnected();
            throw;
        }
    }

    public async Task WriteAsync(
        Guid characteristicUuid,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken = default)
    {
        var entry = GetCharacteristic(characteristicUuid);
        try
        {
            await _session.WriteCharacteristicAsync(
                entry.Path,
                value,
                entry.CanWriteWithoutResponse,
                cancellationToken);
        }
        catch (Exception ex) when (IsDisconnectIndicatingException(ex))
        {
            MarkDisconnected();
            throw;
        }
    }

    public async Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default)
    {
        var entry = GetCharacteristic(characteristicUuid);
        lock (_subscriptionLock)
        {
            if (_characteristicWatches.ContainsKey(characteristicUuid))
            {
                return;
            }
        }

        // Attach the D-Bus signal watch BEFORE StartNotify so the earliest push cannot be missed.
        IDisposable watch;
        try
        {
            watch = await _session.WatchCharacteristicValueChangedAsync(
                entry.Path,
                bytes => ValueChanged?.Invoke(this, new GattValueChangedEventArgs(characteristicUuid, bytes)),
                cancellationToken);
        }
        catch (Exception ex) when (IsDisconnectIndicatingException(ex))
        {
            MarkDisconnected();
            throw;
        }

        try
        {
            try
            {
                await _session.StartNotifyAsync(entry.Path, cancellationToken);
            }
            catch (DBusException exception) when (
                exception.Message.Contains("Already notifying", StringComparison.OrdinalIgnoreCase) ||
                exception.ErrorName.Contains("InProgress", StringComparison.OrdinalIgnoreCase))
            {
            }

            lock (_subscriptionLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    watch.Dispose();
                    return;
                }

                _characteristicWatches[characteristicUuid] = watch;
            }
        }
        catch (Exception ex)
        {
            watch.Dispose();
            if (IsDisconnectIndicatingException(ex))
            {
                MarkDisconnected();
            }

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var wasConnected = Interlocked.Exchange(ref _isConnected, 0) != 0;
        DisposeWatches();

        KeyValuePair<Guid, IDisposable>[] watches;
        lock (_subscriptionLock)
        {
            watches = _characteristicWatches.ToArray();
            _characteristicWatches.Clear();
        }

        foreach (var (uuid, watch) in watches)
        {
            watch.Dispose();
            if (wasConnected && _characteristics.TryGetValue(uuid, out var entry))
            {
                try
                {
                    await _session.StopNotifyAsync(entry.Path, CancellationToken.None);
                }
                catch
                {
                    // Earbuds may have already disconnected or restarted.
                }
            }
        }

        if (_allowBleDisconnectOnDispose && _disconnectOnDispose)
        {
            try
            {
                await _session.DisconnectDeviceAsync(_devicePath, CancellationToken.None);
            }
            catch
            {
                // Best-effort cleanup for unpaired BLE-only devices.
            }
        }
    }

    private async Task AttachDeviceWatchAsync(CancellationToken cancellationToken)
    {
        _deviceWatch = await _session.WatchDevicePropertiesChangedAsync(
            _devicePath,
            change =>
            {
                if (change.Connected == false)
                {
                    MarkDisconnected();
                }
                else if (change.ServicesResolved == false)
                {
                    _ = VerifyConnectedAfterServicesUnresolvedAsync();
                }
            },
            _ => MarkDisconnected(),
            cancellationToken);

        _interfacesRemovedWatch = await _session.WatchInterfacesRemovedAsync(
            (objectPath, removedInterfaces) =>
            {
                if (string.Equals(objectPath, _devicePath, StringComparison.Ordinal) &&
                    (removedInterfaces.Count == 0 ||
                     removedInterfaces.Any(iface => string.Equals(iface, DeviceInterface, StringComparison.Ordinal))))
                {
                    MarkDisconnected();
                    return;
                }

                if (_servicePath is not null &&
                    string.Equals(objectPath, _servicePath, StringComparison.Ordinal) &&
                    (removedInterfaces.Count == 0 ||
                     removedInterfaces.Any(iface => string.Equals(iface, GattServiceInterface, StringComparison.Ordinal))))
                {
                    MarkDisconnected();
                    return;
                }

                if (_characteristicPaths.Contains(objectPath) &&
                    (removedInterfaces.Count == 0 ||
                     removedInterfaces.Any(iface => string.Equals(iface, GattCharacteristicInterface, StringComparison.Ordinal))))
                {
                    MarkDisconnected();
                }
            },
            _ => MarkDisconnected(),
            cancellationToken);
    }

    private async Task VerifyConnectedAfterServicesUnresolvedAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _isConnected) == 0)
        {
            return;
        }

        try
        {
            var stillConnected = await _session
                .GetDeviceConnectedPropertyAsync(_devicePath, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            if (!stillConnected)
            {
                MarkDisconnected();
            }
        }
        catch (Exception ex) when (IsDisconnectIndicatingException(ex) || ex is TimeoutException)
        {
            MarkDisconnected();
        }
        catch
        {
        }
    }

    private void MarkDisconnected()
    {
        var wasConnected = Interlocked.Exchange(ref _isConnected, 0) != 0;
        if (wasConnected && Volatile.Read(ref _disposed) == 0)
        {
            Disconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    private void DisposeWatches()
    {
        _deviceWatch?.Dispose();
        _deviceWatch = null;
        _interfacesRemovedWatch?.Dispose();
        _interfacesRemovedWatch = null;
    }

    private CharacteristicEntry GetCharacteristic(Guid uuid)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _characteristics.TryGetValue(uuid, out var entry)
            ? entry
            : throw new NotSupportedException($"The earbuds did not expose characteristic {uuid:D}.");
    }

    internal static bool IsDisconnectIndicatingException(Exception exception)
    {
        if (exception is DisconnectedException or BluezDisconnectedException)
        {
            return true;
        }

        if (exception is DBusException dbusException)
        {
            return dbusException.ErrorName.Contains("NotConnected", StringComparison.OrdinalIgnoreCase) ||
                   dbusException.ErrorName.Contains("UnknownObject", StringComparison.OrdinalIgnoreCase) ||
                   dbusException.ErrorName.Contains("DoesNotExist", StringComparison.OrdinalIgnoreCase) ||
                   dbusException.Message.Contains("Not Connected", StringComparison.OrdinalIgnoreCase) ||
                   dbusException.Message.Contains("not connected", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
