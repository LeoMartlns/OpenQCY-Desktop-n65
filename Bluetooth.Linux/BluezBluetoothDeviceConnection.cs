using OpenQCY_Desktop.Bluetooth;
using Tmds.DBus.Protocol;

namespace OpenQCY_Desktop.Bluetooth.Linux;

internal sealed class BluezBluetoothDeviceConnection : IBluetoothDeviceConnection
{
    private const string BluezService = "org.bluez";
    private const string DeviceInterface = "org.bluez.Device1";
    private const string GattCharacteristicInterface = "org.bluez.GattCharacteristic1";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    private sealed record CharacteristicEntry(
        string Path,
        GattCharacteristicInfo Info,
        bool CanWriteWithoutResponse);

    private readonly Connection _connection;
    private readonly string _devicePath;
    private readonly Dictionary<Guid, CharacteristicEntry> _characteristics;
    private readonly Dictionary<Guid, IDisposable> _characteristicWatches = [];
    private readonly object _subscriptionLock = new();
    private IDisposable? _deviceWatch;
    private volatile bool _isConnected;
    private int _disposed;

    private BluezBluetoothDeviceConnection(
        Connection connection,
        string devicePath,
        string name,
        ulong bluetoothAddress,
        Guid serviceUuid,
        Dictionary<Guid, CharacteristicEntry> characteristics)
    {
        _connection = connection;
        _devicePath = devicePath;
        Name = string.IsNullOrWhiteSpace(name) ? "QCY device" : name;
        BluetoothAddress = bluetoothAddress;
        ServiceUuid = serviceUuid;
        _characteristics = characteristics;
        _isConnected = true;
    }

    public string Name { get; }
    public ulong BluetoothAddress { get; }
    public Guid ServiceUuid { get; }
    public bool IsConnected => _isConnected && Volatile.Read(ref _disposed) == 0;

    public IReadOnlyCollection<GattCharacteristicInfo> Characteristics =>
        _characteristics.Values.Select(entry => entry.Info).ToArray();

    public event EventHandler? Disconnected;
    public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    public static async Task<BluezBluetoothDeviceConnection> CreateAsync(
        Connection connection,
        string devicePath,
        string name,
        ulong bluetoothAddress,
        Guid serviceUuid,
        IEnumerable<BluezCharacteristicSnapshot> characteristics,
        CancellationToken cancellationToken)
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
            connection,
            devicePath,
            name,
            bluetoothAddress,
            serviceUuid,
            entries);

        await deviceConnection.AttachDeviceWatchAsync(cancellationToken);
        return deviceConnection;
    }

    public async Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default)
    {
        var entry = GetCharacteristic(characteristicUuid);
        var message = BuildReadMessage(_connection, entry.Path);
        var callTask = _connection.CallMethodAsync(
            message,
            static (Message reply, object? _) => reply.GetBodyReader().ReadArrayOfByte(),
            null);
        return await callTask.WaitAsync(cancellationToken);
    }

    public async Task WriteAsync(
        Guid characteristicUuid,
        ReadOnlyMemory<byte> value,
        CancellationToken cancellationToken = default)
    {
        var entry = GetCharacteristic(characteristicUuid);
        var message = BuildWriteMessage(_connection, entry.Path, value.Span, entry.CanWriteWithoutResponse);
        var callTask = _connection.CallMethodAsync(message);
        await callTask.WaitAsync(cancellationToken);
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
        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Sender = BluezService,
            Interface = PropertiesInterface,
            Member = "PropertiesChanged",
            Path = entry.Path,
        };

        var watch = await _connection.AddMatchAsync(
            rule,
            static (Message message, object? _) => ReadPropertiesChanged(message),
            (Exception? exception, (string InterfaceName, Dictionary<string, VariantValue> Changed) value, object? _, object? _) =>
            {
                if (exception is null &&
                    value.InterfaceName == GattCharacteristicInterface &&
                    value.Changed.TryGetValue("Value", out var val) &&
                    val.Type == VariantValueType.Array &&
                    val.ItemType == VariantValueType.Byte)
                {
                    var bytes = val.GetArray<byte>();
                    ValueChanged?.Invoke(this, new GattValueChangedEventArgs(characteristicUuid, bytes));
                }
            },
            ObserverFlags.None,
            null,
            null,
            false).AsTask().WaitAsync(cancellationToken);

        try
        {
            var startMessage = BuildSimpleCall(_connection, entry.Path, GattCharacteristicInterface, "StartNotify");
            try
            {
                await _connection.CallMethodAsync(startMessage).WaitAsync(cancellationToken);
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
        catch
        {
            watch.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _isConnected = false;
        _deviceWatch?.Dispose();
        _deviceWatch = null;

        KeyValuePair<Guid, IDisposable>[] watches;
        lock (_subscriptionLock)
        {
            watches = _characteristicWatches.ToArray();
            _characteristicWatches.Clear();
        }

        foreach (var (uuid, watch) in watches)
        {
            watch.Dispose();
            if (_characteristics.TryGetValue(uuid, out var entry))
            {
                try
                {
                    var stopMessage = BuildSimpleCall(_connection, entry.Path, GattCharacteristicInterface, "StopNotify");
                    await _connection.CallMethodAsync(stopMessage)
                        .WaitAsync(TimeSpan.FromSeconds(1.5));
                }
                catch
                {
                    // Earbuds may have already disconnected or restarted.
                }
            }
        }

        // Deliberately do not call Device1.Disconnect() so active A2DP audio streams are never interrupted.
    }

    private static MessageBuffer BuildReadMessage(Connection connection, string path)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: path,
            @interface: GattCharacteristicInterface,
            member: "ReadValue",
            signature: "a{sv}",
            flags: MessageFlags.None);
        writer.WriteDictionary(new Dictionary<string, VariantValue>());
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildWriteMessage(
        Connection connection,
        string path,
        ReadOnlySpan<byte> value,
        bool writeWithoutResponse)
    {
        var options = new Dictionary<string, VariantValue>
        {
            ["type"] = VariantValue.String(writeWithoutResponse ? "command" : "request"),
        };
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: path,
            @interface: GattCharacteristicInterface,
            member: "WriteValue",
            signature: "aya{sv}",
            flags: MessageFlags.None);
        writer.WriteArray(value);
        writer.WriteDictionary(options);
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildSimpleCall(
        Connection connection,
        string path,
        string @interface,
        string member)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: path,
            @interface: @interface,
            member: member,
            signature: null,
            flags: MessageFlags.None);
        return writer.CreateMessage();
    }

    private async Task AttachDeviceWatchAsync(CancellationToken cancellationToken)
    {
        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Sender = BluezService,
            Interface = PropertiesInterface,
            Member = "PropertiesChanged",
            Path = _devicePath,
        };

        _deviceWatch = await _connection.AddMatchAsync(
            rule,
            static (Message message, object? _) => ReadPropertiesChanged(message),
            (Exception? exception, (string InterfaceName, Dictionary<string, VariantValue> Changed) value, object? _, object? _) =>
            {
                if (exception is not null)
                {
                    var wasConnected = _isConnected;
                    _isConnected = false;
                    if (wasConnected && Volatile.Read(ref _disposed) == 0)
                    {
                        Disconnected?.Invoke(this, EventArgs.Empty);
                    }

                    return;
                }

                if (value.InterfaceName == DeviceInterface &&
                    value.Changed.TryGetValue("Connected", out var connectedVal) &&
                    connectedVal.Type == VariantValueType.Bool &&
                    !connectedVal.GetBool())
                {
                    var wasConnected = _isConnected;
                    _isConnected = false;
                    if (wasConnected && Volatile.Read(ref _disposed) == 0)
                    {
                        Disconnected?.Invoke(this, EventArgs.Empty);
                    }
                }
            },
            ObserverFlags.None,
            null,
            null,
            false).AsTask().WaitAsync(cancellationToken);
    }

    private CharacteristicEntry GetCharacteristic(Guid uuid)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _characteristics.TryGetValue(uuid, out var entry)
            ? entry
            : throw new NotSupportedException($"The earbuds did not expose characteristic {uuid:D}.");
    }

    internal static (string InterfaceName, Dictionary<string, VariantValue> Changed) ReadPropertiesChanged(Message message)
    {
        var reader = message.GetBodyReader();
        var iface = reader.ReadString();
        var changed = reader.ReadDictionaryOfStringToVariantValue();
        return (iface, changed);
    }
}
