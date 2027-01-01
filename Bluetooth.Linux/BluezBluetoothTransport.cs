using System.Collections.Concurrent;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Protocol;
using Tmds.DBus.Protocol;

namespace OpenQCY_Desktop.Bluetooth.Linux;

public sealed class BluezBluetoothTransport : IBluetoothTransport, IAsyncDisposable
{
    private const string BluezService = "org.bluez";
    private const string ObjectManagerInterface = "org.freedesktop.DBus.ObjectManager";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string AdapterInterface = "org.bluez.Adapter1";
    private const string DeviceInterface = "org.bluez.Device1";
    private const string BatteryInterface = "org.bluez.Battery1";
    private const string GattServiceInterface = "org.bluez.GattService1";
    private const string GattCharacteristicInterface = "org.bluez.GattCharacteristic1";

    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private Connection? _connection;
    private int _disposed;

    public async Task<BluetoothBatteryInfo?> FindWindowsBatteryAsync(
        CancellationToken cancellationToken = default)
    {
        var objects = await GetManagedObjectsAsync(cancellationToken);
        return objects.Devices
            .Where(device => device.BatteryPercentage is <= 100 &&
                (BluezDbusHelpers.LooksLikeSupported(device.Name) ||
                    BluezDbusHelpers.LooksLikeSupported(device.Alias)))
            .OrderByDescending(device => device.Connected)
            .Select(device => new BluetoothBatteryInfo(
                !string.IsNullOrWhiteSpace(device.Name) ? device.Name : device.Alias ?? "QCY MeloBuds",
                device.BatteryPercentage!.Value,
                device.Connected))
            .FirstOrDefault();
    }

    public async Task<IReadOnlyList<BluetoothDeviceInfo>> FindPairedQcyDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        var objects = await GetManagedObjectsAsync(cancellationToken);
        var servicesByDevice = objects.Services
            .GroupBy(service => service.DevicePath, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(s => s.Uuid).ToHashSet(), StringComparer.Ordinal);

        var results = new List<BluetoothDeviceInfo>();
        foreach (var device in objects.Devices)
        {
            servicesByDevice.TryGetValue(device.ObjectPath, out var serviceUuids);
            var hasJieli = (serviceUuids?.Contains(QcyUuids.JieliService) == true) ||
                device.AdvertisedServiceUuids.Contains(QcyUuids.JieliService);
            var hasMain = (serviceUuids?.Contains(QcyUuids.MainService) == true) ||
                device.AdvertisedServiceUuids.Contains(QcyUuids.MainService);

            var info = BluezDbusHelpers.TryCreateFromKnownDevice(device, hasJieli, hasMain);
            if (info is not null)
            {
                results.Add(info);
            }
        }

        return results
            .OrderByDescending(device => device.SignalStrength)
            .DistinctBy(device => device.BluetoothAddress)
            .ToArray();
    }

    public async Task<IReadOnlyList<BluetoothDeviceInfo>> ScanForQcyDevicesAsync(
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration));
        }

        var connection = await GetConnectionAsync(cancellationToken);
        var initial = await GetManagedObjectsAsync(cancellationToken);
        var adapter = initial.PoweredAdapters.FirstOrDefault()
            ?? throw new InvalidOperationException(
                "No powered Bluetooth adapter was found in BlueZ. Turn Bluetooth on and try again.");
        var adapterPath = adapter.ObjectPath;

        var discovered = new ConcurrentDictionary<ulong, BluetoothDeviceInfo>();
        CollectFromSnapshot(initial, discovered);

        var startedByUs = false;
        try
        {
            await TrySetLeDiscoveryFilterAsync(connection, adapterPath, cancellationToken);
            startedByUs = await StartDiscoveryAsync(connection, adapterPath, cancellationToken);

            var deadline = DateTimeOffset.UtcNow + duration;
            DateTimeOffset? earlyStopAt = null;

            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snapshot = await GetManagedObjectsAsync(cancellationToken);
                CollectFromSnapshot(snapshot, discovered);

                if (earlyStopAt is null && discovered.Values.Any(d => QcyUuids.IsSupported(d.VendorId)))
                {
                    // Stop 100% duty-cycle active LE scanning almost immediately once found
                    // so the Bluetooth controller does not starve the upcoming GATT connection.
                    earlyStopAt = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(200);
                }

                if (earlyStopAt is not null && DateTimeOffset.UtcNow >= earlyStopAt)
                {
                    break;
                }

                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                var step = remaining < TimeSpan.FromMilliseconds(250)
                    ? remaining
                    : TimeSpan.FromMilliseconds(250);
                await Task.Delay(step, cancellationToken);
            }
        }
        finally
        {
            if (startedByUs)
            {
                await TryStopDiscoveryAndWaitAsync(connection, adapterPath);
            }
        }

        return discovered.Values
            .OrderByDescending(device => QcyUuids.IsSupported(device.VendorId))
            .ThenByDescending(device => device.SignalStrength)
            .ToArray();
    }

    public async Task<IBluetoothDeviceConnection> ConnectAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        var connection = await GetConnectionAsync(cancellationToken);
        var candidates = BluezDbusHelpers.GetCandidateAddresses(device);
        var serviceUuids = BluezDbusHelpers.GetCandidateServiceUuids(device.VendorId);
        var diagnostics = new List<string>();

        var objects = await GetManagedObjectsAsync(cancellationToken);

        // Stop any lingering active BLE discovery before initiating GATT connect so
        // 100% duty-cycle scanning does not collide with LE connection establishment.
        foreach (var discoveringAdapter in objects.PoweredAdapters.Where(a => a.Discovering))
        {
            await TryStopDiscoveryAndWaitAsync(connection, discoveringAdapter.ObjectPath);
        }

        foreach (var address in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var formattedAddress = QcyAdvertisement.FormatAddress(address);
            var matchedDevice = objects.Devices.FirstOrDefault(d =>
                BluezDbusHelpers.ParseBluetoothAddress(d.Address) == address);

            if (matchedDevice is null)
            {
                diagnostics.Add($"{formattedAddress}: not present in BlueZ device cache");
                continue;
            }

            try
            {
                if (!matchedDevice.Connected)
                {
                    await ConnectDeviceAsync(connection, matchedDevice.ObjectPath, cancellationToken);
                }

                var resolvedObjects = await WaitForServicesResolvedAsync(
                    matchedDevice.ObjectPath,
                    TimeSpan.FromSeconds(10),
                    cancellationToken);

                var resolvedDevice = resolvedObjects.Devices.FirstOrDefault(d =>
                    string.Equals(d.ObjectPath, matchedDevice.ObjectPath, StringComparison.Ordinal));
                if (resolvedDevice is null || !resolvedDevice.Connected)
                {
                    diagnostics.Add($"{formattedAddress}: device disconnected before GATT services resolved");
                    continue;
                }

                BluezServiceSnapshot? selectedService = null;
                foreach (var uuid in serviceUuids)
                {
                    selectedService = resolvedObjects.Services.FirstOrDefault(service =>
                        string.Equals(service.DevicePath, matchedDevice.ObjectPath, StringComparison.Ordinal) &&
                        service.Uuid == uuid);
                    if (selectedService is not null)
                    {
                        break;
                    }
                }

                if (selectedService is null)
                {
                    diagnostics.Add($"{formattedAddress}: A001/A002 GATT service not found");
                    continue;
                }

                var characteristics = resolvedObjects.Characteristics
                    .Where(c => string.Equals(c.ServicePath, selectedService.ObjectPath, StringComparison.Ordinal))
                    .ToArray();

                var name = !string.IsNullOrWhiteSpace(resolvedDevice.Name)
                    ? resolvedDevice.Name
                    : !string.IsNullOrWhiteSpace(resolvedDevice.Alias)
                        ? resolvedDevice.Alias
                        : device.Name;

                return await BluezBluetoothDeviceConnection.CreateAsync(
                    connection,
                    matchedDevice.ObjectPath,
                    name,
                    address,
                    selectedService.Uuid,
                    characteristics,
                    cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                diagnostics.Add($"{formattedAddress}: {exception.Message}");
            }
        }

        throw new InvalidOperationException(
            diagnostics.Count == 0
                ? "No QCY control address was found in BlueZ."
                : string.Join(Environment.NewLine, diagnostics));
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            _connection?.Dispose();
        }
        catch
        {
        }

        _connection = null;
        _connectionLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<Connection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_connection is not null)
        {
            return _connection;
        }

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_connection is not null)
            {
                return _connection;
            }

            var address = Address.System
                ?? throw new InvalidOperationException("Linux system D-Bus address is unavailable.");
            var connection = new Connection(address);
            await connection.ConnectAsync().AsTask().WaitAsync(cancellationToken);
            _connection = connection;
            return connection;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task<ManagedObjectsSnapshot> GetManagedObjectsAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var connection = await GetConnectionAsync(cancellationToken);
            try
            {
                var message = BuildSimpleCall(connection, "/", ObjectManagerInterface, "GetManagedObjects");
                var callTask = connection.CallMethodAsync(
                    message,
                    static (Message reply, object? _) => ParseManagedObjects(reply),
                    null);
                return await callTask.WaitAsync(cancellationToken);
            }
            catch (DisconnectedException) when (attempt == 0)
            {
                await ResetConnectionAsync(connection, cancellationToken);
            }
        }

        throw new InvalidOperationException("Linux system D-Bus connection was lost.");
    }

    private async Task ResetConnectionAsync(Connection failedConnection, CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (ReferenceEquals(_connection, failedConnection))
            {
                _connection = null;
                try
                {
                    failedConnection.Dispose();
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

    private async Task<ManagedObjectsSnapshot> WaitForServicesResolvedAsync(
        string devicePath,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var deadline = startedAt + timeout;
        var fallbackAfter = TimeSpan.FromSeconds(4);

        ManagedObjectsSnapshot last = await GetManagedObjectsAsync(cancellationToken);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var dev = last.Devices.FirstOrDefault(d =>
                string.Equals(d.ObjectPath, devicePath, StringComparison.Ordinal));
            if (dev is null || !dev.Connected)
            {
                return last;
            }

            var hasCompleteTarget = HasCompleteTargetCharacteristics(last, devicePath);
            if (BluezDbusHelpers.IsGattDiscoveryReady(
                dev.ServicesResolved,
                hasCompleteTarget,
                DateTimeOffset.UtcNow - startedAt,
                fallbackAfter))
            {
                // Brief settle window so BlueZ finishes exporting D-Bus GATT objects
                // and does not interleave ATT discovery PDUs with our first StartNotify/Write.
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                return await GetManagedObjectsAsync(cancellationToken);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
            last = await GetManagedObjectsAsync(cancellationToken);
        }

        return last;
    }

    private static bool HasCompleteTargetCharacteristics(ManagedObjectsSnapshot snapshot, string devicePath)
    {
        foreach (var service in snapshot.Services)
        {
            if (!string.Equals(service.DevicePath, devicePath, StringComparison.Ordinal))
            {
                continue;
            }

            if (service.Uuid == QcyUuids.JieliService)
            {
                var chars = snapshot.Characteristics
                    .Where(c => string.Equals(c.ServicePath, service.ObjectPath, StringComparison.Ordinal))
                    .Select(c => c.Uuid)
                    .ToHashSet();
                if (chars.Contains(QcyUuids.JieliCommand) && chars.Contains(QcyUuids.JieliNotification))
                {
                    return true;
                }
            }
            else if (service.Uuid == QcyUuids.MainService)
            {
                var chars = snapshot.Characteristics
                    .Where(c => string.Equals(c.ServicePath, service.ObjectPath, StringComparison.Ordinal))
                    .Select(c => c.Uuid)
                    .ToHashSet();
                if (chars.Contains(QcyUuids.Command) && chars.Contains(QcyUuids.Notification))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task ConnectDeviceAsync(
        Connection connection,
        string devicePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var message = BuildSimpleCall(connection, devicePath, DeviceInterface, "Connect");
            await connection.CallMethodAsync(message)
                .WaitAsync(TimeSpan.FromSeconds(12), cancellationToken);
        }
        catch (DBusException exception) when (
            exception.ErrorName.Contains("AlreadyConnected", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    private static async Task TrySetLeDiscoveryFilterAsync(
        Connection connection,
        string adapterPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var message = BuildDiscoveryFilterCall(connection, adapterPath);
            await connection.CallMethodAsync(message).WaitAsync(cancellationToken);
        }
        catch (DBusException)
        {
            // Fall back to default BlueZ discovery if LE-only filtering is unsupported.
        }
    }

    private static async Task<bool> StartDiscoveryAsync(
        Connection connection,
        string adapterPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var message = BuildSimpleCall(connection, adapterPath, AdapterInterface, "StartDiscovery");
            await connection.CallMethodAsync(message).WaitAsync(cancellationToken);
            return true;
        }
        catch (DBusException exception) when (
            exception.ErrorName.Contains("InProgress", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    private async Task TryStopDiscoveryAndWaitAsync(Connection connection, string adapterPath)
    {
        await TryStopDiscoveryAsync(connection, adapterPath);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(600);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var snapshot = await GetManagedObjectsAsync(CancellationToken.None);
                var adapter = snapshot.PoweredAdapters.FirstOrDefault(a =>
                    string.Equals(a.ObjectPath, adapterPath, StringComparison.Ordinal));
                if (adapter is null || !adapter.Discovering)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }
            catch
            {
                return;
            }
        }
    }

    private static async Task TryStopDiscoveryAsync(Connection connection, string adapterPath)
    {
        try
        {
            var message = BuildSimpleCall(connection, adapterPath, AdapterInterface, "StopDiscovery");
            await connection.CallMethodAsync(message).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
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

    private static MessageBuffer BuildDiscoveryFilterCall(Connection connection, string adapterPath)
    {
        var filter = new Dictionary<string, VariantValue>
        {
            ["Transport"] = VariantValue.String("le"),
            ["DuplicateData"] = VariantValue.Bool(true),
        };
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

    private static void CollectFromSnapshot(
        ManagedObjectsSnapshot snapshot,
        ConcurrentDictionary<ulong, BluetoothDeviceInfo> discovered)
    {
        foreach (var device in snapshot.Devices)
        {
            var info = BluezDbusHelpers.TryCreateFromAdvertisement(device);
            if (info is null)
            {
                continue;
            }

            discovered.AddOrUpdate(info.BluetoothAddress, info, (_, previous) =>
                info with
                {
                    Name = string.IsNullOrWhiteSpace(info.Name) ? previous.Name : info.Name,
                    ControlAddress = info.ControlAddress ?? previous.ControlAddress,
                    OtherAddress = info.OtherAddress ?? previous.OtherAddress,
                });
        }
    }

    private sealed record BluezAdapterSnapshot(string ObjectPath, bool Powered, bool Discovering);

    private sealed record ManagedObjectsSnapshot(
        IReadOnlyList<BluezAdapterSnapshot> PoweredAdapters,
        IReadOnlyList<BluezDeviceSnapshot> Devices,
        IReadOnlyList<BluezServiceSnapshot> Services,
        IReadOnlyList<BluezCharacteristicSnapshot> Characteristics);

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
