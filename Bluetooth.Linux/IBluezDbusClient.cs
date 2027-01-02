using OpenQCY_Desktop.Protocol;
using Tmds.DBus.Protocol;

namespace OpenQCY_Desktop.Bluetooth.Linux;

internal sealed record BluezAdapterSnapshot(string ObjectPath, bool Powered, bool Discovering);

internal sealed record ManagedObjectsSnapshot(
    IReadOnlyList<BluezAdapterSnapshot> PoweredAdapters,
    IReadOnlyList<BluezDeviceSnapshot> Devices,
    IReadOnlyList<BluezServiceSnapshot> Services,
    IReadOnlyList<BluezCharacteristicSnapshot> Characteristics);

internal sealed record BluezDevicePropertiesChange(bool? Connected, bool? ServicesResolved);

internal sealed class BluezDisconnectedException : Exception
{
    public BluezDisconnectedException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

internal interface IBluezDbusSession : IDisposable
{
    Task ConnectDeviceAsync(string devicePath, CancellationToken cancellationToken);
    Task DisconnectDeviceAsync(string devicePath, CancellationToken cancellationToken);
    Task SetLeDiscoveryFilterAsync(string adapterPath, CancellationToken cancellationToken);
    Task ClearDiscoveryFilterAsync(string adapterPath, CancellationToken cancellationToken);
    Task StartDiscoveryAsync(string adapterPath, CancellationToken cancellationToken);
    Task StopDiscoveryAsync(string adapterPath, CancellationToken cancellationToken);
    Task<bool> GetDeviceConnectedPropertyAsync(string devicePath, CancellationToken cancellationToken);
    Task<byte[]> ReadCharacteristicAsync(string characteristicPath, CancellationToken cancellationToken);
    Task WriteCharacteristicAsync(
        string characteristicPath,
        ReadOnlyMemory<byte> value,
        bool writeWithoutResponse,
        CancellationToken cancellationToken);
    Task StartNotifyAsync(string characteristicPath, CancellationToken cancellationToken);
    Task StopNotifyAsync(string characteristicPath, CancellationToken cancellationToken);
    Task<IDisposable> WatchCharacteristicValueChangedAsync(
        string characteristicPath,
        Action<byte[]> onValueChanged,
        CancellationToken cancellationToken);
    Task<IDisposable> WatchDevicePropertiesChangedAsync(
        string devicePath,
        Action<BluezDevicePropertiesChange> onChanged,
        Action<Exception> onError,
        CancellationToken cancellationToken);
    Task<IDisposable> WatchInterfacesRemovedAsync(
        Action<string, IReadOnlyList<string>> onInterfacesRemoved,
        Action<Exception> onError,
        CancellationToken cancellationToken);
}

internal interface IBluezDbusClient : IAsyncDisposable
{
    Task<IBluezDbusSession> GetSessionAsync(CancellationToken cancellationToken);
    Task ResetSessionAsync(IBluezDbusSession failedSession, CancellationToken cancellationToken);
    Task<ManagedObjectsSnapshot> GetManagedObjectsAsync(CancellationToken cancellationToken);
}

internal sealed class TmdsBluezDbusClient : IBluezDbusClient
{
    internal const string BluezService = "org.bluez";
    internal const string ObjectManagerInterface = "org.freedesktop.DBus.ObjectManager";
    internal const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    internal const string AdapterInterface = "org.bluez.Adapter1";
    internal const string DeviceInterface = "org.bluez.Device1";
    internal const string BatteryInterface = "org.bluez.Battery1";
    internal const string GattServiceInterface = "org.bluez.GattService1";
    internal const string GattCharacteristicInterface = "org.bluez.GattCharacteristic1";

    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private TmdsBluezDbusSession? _session;
    private int _disposed;

    public async Task<IBluezDbusSession> GetSessionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_session is { } existing)
        {
            return existing;
        }

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_session is { } current)
            {
                return current;
            }

            var address = Address.System
                ?? throw new InvalidOperationException("Linux system D-Bus address is unavailable.");
            var connection = new Connection(address);
            await connection.ConnectAsync().AsTask().WaitAsync(cancellationToken);
            _session = new TmdsBluezDbusSession(connection);
            return _session;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task ResetSessionAsync(IBluezDbusSession failedSession, CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (ReferenceEquals(_session, failedSession))
            {
                _session = null;
                try
                {
                    failedSession.Dispose();
                }
                catch
                {
                }
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<ManagedObjectsSnapshot> GetManagedObjectsAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var session = (TmdsBluezDbusSession)await GetSessionAsync(cancellationToken);
            try
            {
                return await session.GetManagedObjectsAsync(cancellationToken);
            }
            catch (BluezDisconnectedException) when (attempt == 0)
            {
                await ResetSessionAsync(session, cancellationToken);
            }
            catch (DisconnectedException) when (attempt == 0)
            {
                await ResetSessionAsync(session, cancellationToken);
            }
        }

        throw new InvalidOperationException("Linux system D-Bus connection was lost.");
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            _session?.Dispose();
        }
        catch
        {
        }

        _session = null;
        _connectionLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class TmdsBluezDbusSession(Connection connection) : IBluezDbusSession
    {
        private readonly Connection _connection = connection;

        public async Task<ManagedObjectsSnapshot> GetManagedObjectsAsync(CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildSimpleCall(_connection, "/", ObjectManagerInterface, "GetManagedObjects");
                return await _connection.CallMethodAsync(
                        message,
                        static (Message reply, object? _) => ParseManagedObjects(reply),
                        null)
                    .WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task ConnectDeviceAsync(string devicePath, CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildSimpleCall(_connection, devicePath, DeviceInterface, "Connect");
                await _connection.CallMethodAsync(message)
                    .WaitAsync(TimeSpan.FromSeconds(12), cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task DisconnectDeviceAsync(string devicePath, CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildSimpleCall(_connection, devicePath, DeviceInterface, "Disconnect");
                await _connection.CallMethodAsync(message)
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task SetLeDiscoveryFilterAsync(string adapterPath, CancellationToken cancellationToken)
        {
            try
            {
                var filter = new Dictionary<string, VariantValue>
                {
                    ["Transport"] = VariantValue.String("le"),
                    ["DuplicateData"] = VariantValue.Bool(true),
                };
                var message = BuildDiscoveryFilterCall(_connection, adapterPath, filter);
                await _connection.CallMethodAsync(message).WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task ClearDiscoveryFilterAsync(string adapterPath, CancellationToken cancellationToken)
        {
            try
            {
                var emptyFilter = new Dictionary<string, VariantValue>();
                var message = BuildDiscoveryFilterCall(_connection, adapterPath, emptyFilter);
                await _connection.CallMethodAsync(message).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task StartDiscoveryAsync(string adapterPath, CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildSimpleCall(_connection, adapterPath, AdapterInterface, "StartDiscovery");
                await _connection.CallMethodAsync(message).WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task StopDiscoveryAsync(string adapterPath, CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildSimpleCall(_connection, adapterPath, AdapterInterface, "StopDiscovery");
                await _connection.CallMethodAsync(message).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task<bool> GetDeviceConnectedPropertyAsync(string devicePath, CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildPropertiesGetMessage(_connection, devicePath, DeviceInterface, "Connected");
                return await _connection.CallMethodAsync(
                        message,
                        static (Message reply, object? _) =>
                        {
                            var val = reply.GetBodyReader().ReadVariantValue();
                            if (val.Type == VariantValueType.Variant)
                            {
                                val = val.GetVariantValue();
                            }

                            return val.Type == VariantValueType.Bool && val.GetBool();
                        },
                        null)
                    .WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task<byte[]> ReadCharacteristicAsync(string characteristicPath, CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildReadMessage(_connection, characteristicPath);
                return await _connection.CallMethodAsync(
                        message,
                        static (Message reply, object? _) => reply.GetBodyReader().ReadArrayOfByte(),
                        null)
                    .WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task WriteCharacteristicAsync(
            string characteristicPath,
            ReadOnlyMemory<byte> value,
            bool writeWithoutResponse,
            CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildWriteMessage(_connection, characteristicPath, value.Span, writeWithoutResponse);
                await _connection.CallMethodAsync(message).WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task StartNotifyAsync(string characteristicPath, CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildSimpleCall(_connection, characteristicPath, GattCharacteristicInterface, "StartNotify");
                await _connection.CallMethodAsync(message).WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task StopNotifyAsync(string characteristicPath, CancellationToken cancellationToken)
        {
            try
            {
                var message = BuildSimpleCall(_connection, characteristicPath, GattCharacteristicInterface, "StopNotify");
                await _connection.CallMethodAsync(message).WaitAsync(TimeSpan.FromSeconds(1.5), cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task<IDisposable> WatchCharacteristicValueChangedAsync(
            string characteristicPath,
            Action<byte[]> onValueChanged,
            CancellationToken cancellationToken)
        {
            var rule = new MatchRule
            {
                Type = MessageType.Signal,
                Sender = BluezService,
                Interface = PropertiesInterface,
                Member = "PropertiesChanged",
                Path = characteristicPath,
            };

            try
            {
                return await _connection.AddMatchAsync(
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
                                onValueChanged(val.GetArray<byte>());
                            }
                        },
                        ObserverFlags.None,
                        null,
                        null,
                        false)
                    .AsTask()
                    .WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task<IDisposable> WatchDevicePropertiesChangedAsync(
            string devicePath,
            Action<BluezDevicePropertiesChange> onChanged,
            Action<Exception> onError,
            CancellationToken cancellationToken)
        {
            var rule = new MatchRule
            {
                Type = MessageType.Signal,
                Sender = BluezService,
                Interface = PropertiesInterface,
                Member = "PropertiesChanged",
                Path = devicePath,
            };

            try
            {
                return await _connection.AddMatchAsync(
                        rule,
                        static (Message message, object? _) => ReadPropertiesChanged(message),
                        (Exception? exception, (string InterfaceName, Dictionary<string, VariantValue> Changed) value, object? _, object? _) =>
                        {
                            if (exception is not null)
                            {
                                onError(exception);
                                return;
                            }

                            if (value.InterfaceName != DeviceInterface)
                            {
                                return;
                            }

                            bool? connected = null;
                            if (value.Changed.TryGetValue("Connected", out var connectedVal) &&
                                connectedVal.Type == VariantValueType.Bool)
                            {
                                connected = connectedVal.GetBool();
                            }

                            bool? servicesResolved = null;
                            if (value.Changed.TryGetValue("ServicesResolved", out var resolvedVal) &&
                                resolvedVal.Type == VariantValueType.Bool)
                            {
                                servicesResolved = resolvedVal.GetBool();
                            }

                            if (connected.HasValue || servicesResolved.HasValue)
                            {
                                onChanged(new BluezDevicePropertiesChange(connected, servicesResolved));
                            }
                        },
                        ObserverFlags.None,
                        null,
                        null,
                        false)
                    .AsTask()
                    .WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public async Task<IDisposable> WatchInterfacesRemovedAsync(
            Action<string, IReadOnlyList<string>> onInterfacesRemoved,
            Action<Exception> onError,
            CancellationToken cancellationToken)
        {
            var rule = new MatchRule
            {
                Type = MessageType.Signal,
                Sender = BluezService,
                Interface = ObjectManagerInterface,
                Member = "InterfacesRemoved",
                Path = "/",
            };

            try
            {
                return await _connection.AddMatchAsync(
                        rule,
                        static (Message message, object? _) => ReadInterfacesRemoved(message),
                        (Exception? exception, (string ObjectPath, string[] Interfaces) value, object? _, object? _) =>
                        {
                            if (exception is not null)
                            {
                                onError(exception);
                                return;
                            }

                            onInterfacesRemoved(value.ObjectPath, value.Interfaces);
                        },
                        ObserverFlags.None,
                        null,
                        null,
                        false)
                    .AsTask()
                    .WaitAsync(cancellationToken);
            }
            catch (DisconnectedException ex)
            {
                throw new BluezDisconnectedException(ex.Message, ex);
            }
        }

        public void Dispose() => _connection.Dispose();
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

    private static MessageBuffer BuildDiscoveryFilterCall(
        Connection connection,
        string adapterPath,
        Dictionary<string, VariantValue> filter)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: adapterPath,
            @interface: AdapterInterface,
            member: "SetDiscoveryFilter",
            signature: "a{sv}",
            flags: MessageFlags.None);
        writer.WriteDictionary(filter);
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildPropertiesGetMessage(
        Connection connection,
        string path,
        string interfaceName,
        string propertyName)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: BluezService,
            path: path,
            @interface: PropertiesInterface,
            member: "Get",
            signature: "ss",
            flags: MessageFlags.None);
        writer.WriteString(interfaceName);
        writer.WriteString(propertyName);
        return writer.CreateMessage();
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

    internal static (string InterfaceName, Dictionary<string, VariantValue> Changed) ReadPropertiesChanged(Message message)
    {
        var reader = message.GetBodyReader();
        var iface = reader.ReadString();
        var changed = reader.ReadDictionaryOfStringToVariantValue();
        return (iface, changed);
    }

    internal static (string ObjectPath, string[] Interfaces) ReadInterfacesRemoved(Message message)
    {
        var reader = message.GetBodyReader();
        var objectPath = reader.ReadObjectPathAsString();
        var interfaces = reader.ReadArrayOfString();
        return (objectPath, interfaces);
    }

    private static ManagedObjectsSnapshot ParseManagedObjects(Message message)
    {
        var poweredAdapters = new List<BluezAdapterSnapshot>();
        var devices = new List<BluezDeviceSnapshot>();
        var services = new List<BluezServiceSnapshot>();
        var characteristics = new List<BluezCharacteristicSnapshot>();

        var reader = message.GetBodyReader();
        var outerEnd = reader.ReadDictionaryStart();
        while (reader.HasNext(outerEnd))
        {
            var path = reader.ReadObjectPathAsString();
            var interfaces = new Dictionary<string, Dictionary<string, VariantValue>>(StringComparer.Ordinal);
            var ifaceEnd = reader.ReadDictionaryStart();
            while (reader.HasNext(ifaceEnd))
            {
                var ifaceName = reader.ReadString();
                var props = reader.ReadDictionaryOfStringToVariantValue();
                interfaces[ifaceName] = props;
            }

            if (interfaces.TryGetValue(AdapterInterface, out var adapterProps))
            {
                if (TryGetBool(adapterProps, "Powered"))
                {
                    poweredAdapters.Add(new BluezAdapterSnapshot(
                        path,
                        Powered: true,
                        Discovering: TryGetBool(adapterProps, "Discovering")));
                }
            }

            if (interfaces.TryGetValue(DeviceInterface, out var deviceProps))
            {
                byte? battery = null;
                if (interfaces.TryGetValue(BatteryInterface, out var batteryProps) &&
                    batteryProps.TryGetValue("Percentage", out var pctVal) &&
                    pctVal.Type == VariantValueType.Byte)
                {
                    battery = pctVal.GetByte();
                }

                devices.Add(new BluezDeviceSnapshot(
                    path,
                    TryGetString(deviceProps, "Address"),
                    TryGetString(deviceProps, "Name"),
                    TryGetString(deviceProps, "Alias"),
                    TryGetBool(deviceProps, "Paired"),
                    TryGetBool(deviceProps, "Connected"),
                    TryGetBool(deviceProps, "ServicesResolved"),
                    TryGetInt16(deviceProps, "RSSI"),
                    battery,
                    TryGetManufacturerData(deviceProps),
                    TryGetGuids(deviceProps, "UUIDs")));
            }

            if (interfaces.TryGetValue(GattServiceInterface, out var serviceProps))
            {
                var uuidText = TryGetString(serviceProps, "UUID");
                var devicePath = TryGetObjectPath(serviceProps, "Device");
                if (devicePath is not null && Guid.TryParse(uuidText, out var uuid))
                {
                    services.Add(new BluezServiceSnapshot(path, devicePath, uuid));
                }
            }

            if (interfaces.TryGetValue(GattCharacteristicInterface, out var charProps))
            {
                var uuidText = TryGetString(charProps, "UUID");
                var servicePath = TryGetObjectPath(charProps, "Service");
                if (servicePath is not null && Guid.TryParse(uuidText, out var uuid))
                {
                    characteristics.Add(new BluezCharacteristicSnapshot(
                        path,
                        servicePath,
                        uuid,
                        TryGetStringArray(charProps, "Flags")));
                }
            }
        }

        return new ManagedObjectsSnapshot(poweredAdapters, devices, services, characteristics);
    }

    private static string? TryGetString(Dictionary<string, VariantValue> props, string key) =>
        props.TryGetValue(key, out var val) && val.Type == VariantValueType.String
            ? val.GetString()
            : null;

    private static string? TryGetObjectPath(Dictionary<string, VariantValue> props, string key) =>
        props.TryGetValue(key, out var val) && val.Type == VariantValueType.ObjectPath
            ? val.GetObjectPathAsString()
            : null;

    private static bool TryGetBool(Dictionary<string, VariantValue> props, string key) =>
        props.TryGetValue(key, out var val) && val.Type == VariantValueType.Bool && val.GetBool();

    private static short? TryGetInt16(Dictionary<string, VariantValue> props, string key) =>
        props.TryGetValue(key, out var val) && val.Type == VariantValueType.Int16
            ? val.GetInt16()
            : null;

    private static string[] TryGetStringArray(Dictionary<string, VariantValue> props, string key) =>
        props.TryGetValue(key, out var val) &&
        val.Type == VariantValueType.Array &&
        val.ItemType == VariantValueType.String
            ? val.GetArray<string>()
            : [];

    private static Guid[] TryGetGuids(Dictionary<string, VariantValue> props, string key)
    {
        var items = TryGetStringArray(props, key);
        if (items.Length == 0)
        {
            return [];
        }

        var result = new List<Guid>(items.Length);
        foreach (var item in items)
        {
            if (Guid.TryParse(item, out var guid))
            {
                result.Add(guid);
            }
        }

        return result.ToArray();
    }

    private static Dictionary<ushort, byte[]> TryGetManufacturerData(Dictionary<string, VariantValue> props)
    {
        var result = new Dictionary<ushort, byte[]>();
        if (!props.TryGetValue("ManufacturerData", out var val) ||
            val.Type != VariantValueType.Dictionary ||
            val.KeyType != VariantValueType.UInt16)
        {
            return result;
        }

        var count = val.Count;
        for (var index = 0; index < count; index++)
        {
            var entry = val.GetDictionaryEntry(index);
            var companyId = entry.Key.GetUInt16();
            var payload = entry.Value;
            if (payload.Type == VariantValueType.Variant)
            {
                payload = payload.GetVariantValue();
            }

            if (payload.Type == VariantValueType.Array && payload.ItemType == VariantValueType.Byte)
            {
                result[companyId] = payload.GetArray<byte>();
            }
        }

        return result;
    }
}
