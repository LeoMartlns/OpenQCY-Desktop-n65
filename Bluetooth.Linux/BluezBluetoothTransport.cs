using System.Collections.Concurrent;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Protocol;
using Tmds.DBus.Protocol;

namespace OpenQCY_Desktop.Bluetooth.Linux;

public sealed class BluezBluetoothTransport : IBluetoothTransport, IAsyncDisposable
{
    private readonly IBluezDbusClient _dbusClient;
    private readonly TimeSpan _servicesResolvedTimeout;
    private readonly TimeSpan _servicesResolvedFallbackAfter;
    private readonly TimeSpan _servicesResolvedPollInterval;
    private readonly TimeSpan _servicesResolvedSettleDelay;
    private readonly TimeSpan _connectInProgressBudget;
    private readonly TimeSpan _connectInProgressPollInterval;
    private readonly TimeSpan _scanStepDelay;
    private readonly TimeSpan _stopDiscoveryPollInterval;
    private int _disposed;

    public BluezBluetoothTransport()
        : this(new TmdsBluezDbusClient())
    {
    }

    internal BluezBluetoothTransport(
        IBluezDbusClient dbusClient,
        TimeSpan? servicesResolvedTimeout = null,
        TimeSpan? servicesResolvedFallbackAfter = null,
        TimeSpan? servicesResolvedPollInterval = null,
        TimeSpan? servicesResolvedSettleDelay = null,
        TimeSpan? connectInProgressBudget = null,
        TimeSpan? connectInProgressPollInterval = null,
        TimeSpan? scanStepDelay = null,
        TimeSpan? stopDiscoveryPollInterval = null)
    {
        _dbusClient = dbusClient ?? throw new ArgumentNullException(nameof(dbusClient));
        _servicesResolvedTimeout = servicesResolvedTimeout ?? TimeSpan.FromSeconds(10);
        _servicesResolvedFallbackAfter = servicesResolvedFallbackAfter ?? TimeSpan.FromSeconds(4);
        _servicesResolvedPollInterval = servicesResolvedPollInterval ?? TimeSpan.FromMilliseconds(150);
        _servicesResolvedSettleDelay = servicesResolvedSettleDelay ?? TimeSpan.FromMilliseconds(100);
        _connectInProgressBudget = connectInProgressBudget ?? TimeSpan.FromSeconds(3);
        _connectInProgressPollInterval = connectInProgressPollInterval ?? TimeSpan.FromMilliseconds(250);
        _scanStepDelay = scanStepDelay ?? TimeSpan.FromMilliseconds(250);
        _stopDiscoveryPollInterval = stopDiscoveryPollInterval ?? TimeSpan.FromMilliseconds(100);
    }

    public async Task<BluetoothBatteryInfo?> FindWindowsBatteryAsync(
        CancellationToken cancellationToken = default)
    {
        var objects = await _dbusClient.GetManagedObjectsAsync(cancellationToken);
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
        var objects = await _dbusClient.GetManagedObjectsAsync(cancellationToken);
        var servicesByDevice = objects.Services
            .GroupBy(service => service.DevicePath, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(s => s.Uuid).ToHashSet(), StringComparer.Ordinal);

        var candidates = new List<(BluezDeviceSnapshot Device, BluetoothDeviceInfo Info, bool IsClassicOnly)>();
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
                var isClassicOnly = BluezDbusHelpers.IsClassicAudioOnlyDevice(device, hasJieli, hasMain);
                candidates.Add((device, info, isClassicOnly));
            }
        }

        var hasOtherQcyGattOrAdvCandidate = candidates.Any(entry =>
            !entry.IsClassicOnly && QcyUuids.IsSupported(entry.Info.VendorId));

        var results = new List<BluetoothDeviceInfo>();
        foreach (var (device, info, isClassicOnly) in candidates)
        {
            if (isClassicOnly && (LooksLikeN65(device) || hasOtherQcyGattOrAdvCandidate))
            {
                continue;
            }

            results.Add(info);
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

        var session = await _dbusClient.GetSessionAsync(cancellationToken);
        var initial = await _dbusClient.GetManagedObjectsAsync(cancellationToken);
        var adapter = initial.PoweredAdapters.FirstOrDefault()
            ?? throw new InvalidOperationException(
                "No powered Bluetooth adapter was found in BlueZ. Turn Bluetooth on and try again.");
        var adapterPath = adapter.ObjectPath;

        var discovered = new ConcurrentDictionary<ulong, BluetoothDeviceInfo>();
        CollectFromSnapshot(initial, discovered);

        var startedByUs = false;
        try
        {
            await TrySetLeDiscoveryFilterAsync(session, adapterPath, cancellationToken);
            startedByUs = await StartDiscoveryAsync(session, adapterPath, cancellationToken);

            var deadline = DateTimeOffset.UtcNow + duration;
            DateTimeOffset? earlyStopAt = null;

            while (DateTimeOffset.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snapshot = await _dbusClient.GetManagedObjectsAsync(cancellationToken);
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

                var step = remaining < _scanStepDelay
                    ? remaining
                    : _scanStepDelay;
                await Task.Delay(step, cancellationToken);
            }
        }
        finally
        {
            try
            {
                var cleanupSession = await _dbusClient.GetSessionAsync(CancellationToken.None);
                if (startedByUs)
                {
                    await TryStopDiscoveryAndWaitAsync(cleanupSession, adapterPath);
                    cleanupSession = await _dbusClient.GetSessionAsync(CancellationToken.None);
                }

                await TryClearDiscoveryFilterAsync(cleanupSession, adapterPath);
            }
            catch
            {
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

        var session = await _dbusClient.GetSessionAsync(cancellationToken);
        var candidates = BluezDbusHelpers.GetCandidateAddresses(device);
        var serviceUuids = BluezDbusHelpers.GetCandidateServiceUuids(device.VendorId);
        var diagnostics = new List<string>();
        var isN65 = QcyUuids.IsN65(device.VendorId);

        var objects = await _dbusClient.GetManagedObjectsAsync(cancellationToken);

        // Stop any lingering active BLE discovery before initiating GATT connect so
        // 100% duty-cycle scanning does not collide with LE connection establishment.
        foreach (var discoveringAdapter in objects.PoweredAdapters.Where(a => a.Discovering))
        {
            await TryStopDiscoveryAndWaitAsync(session, discoveringAdapter.ObjectPath);
        }

        var matchedCandidates = candidates
            .Select(address =>
            {
                var matched = objects.Devices.FirstOrDefault(d =>
                    BluezDbusHelpers.ParseBluetoothAddress(d.Address) == address);
                if (matched is null)
                {
                    return (Address: address, Device: (BluezDeviceSnapshot?)null, IsClassicOnly: false);
                }

                var hasJieli = HasDeviceService(objects, matched, QcyUuids.JieliService);
                var hasMain = HasDeviceService(objects, matched, QcyUuids.MainService);
                var isClassicOnly = BluezDbusHelpers.IsClassicAudioOnlyDevice(matched, hasJieli, hasMain);
                return (Address: address, Device: matched, IsClassicOnly: isClassicOnly);
            })
            .ToArray();

        var availableCandidateCount = matchedCandidates.Count(c => c.Device is not null);

        foreach (var (address, matchedDevice, isClassicAudioOnly) in matchedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var formattedAddress = QcyAdvertisement.FormatAddress(address);

            if (matchedDevice is null)
            {
                diagnostics.Add($"{formattedAddress}: not present in BlueZ device cache");
                continue;
            }

            if (isClassicAudioOnly && (isN65 || availableCandidateCount > 1))
            {
                diagnostics.Add($"{formattedAddress}: skipped classic BR/EDR audio device");
                continue;
            }

            var reachedLiveConnection = matchedDevice.Connected;
            var abortRemainingFallbacks = false;

            try
            {
                session = await _dbusClient.GetSessionAsync(cancellationToken);
                if (!matchedDevice.Connected)
                {
                    await ConnectDeviceAsync(session, matchedDevice.ObjectPath, cancellationToken);
                    reachedLiveConnection = true;
                }

                var resolvedObjects = await WaitForServicesResolvedAsync(
                    matchedDevice.ObjectPath,
                    _servicesResolvedTimeout,
                    cancellationToken);

                var resolvedDevice = resolvedObjects.Devices.FirstOrDefault(d =>
                    string.Equals(d.ObjectPath, matchedDevice.ObjectPath, StringComparison.Ordinal));
                if (resolvedDevice is null || !resolvedDevice.Connected)
                {
                    if (!isClassicAudioOnly && reachedLiveConnection)
                    {
                        abortRemainingFallbacks = true;
                        var dropException = new InvalidOperationException(
                            $"{formattedAddress}: BLE link dropped before GATT services resolved");
                        dropException.Data["AttemptedLiveBleHandshake"] = true;
                        throw dropException;
                    }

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

                session = await _dbusClient.GetSessionAsync(cancellationToken);
                var allowBleDisconnectOnDispose = !isClassicAudioOnly &&
                    BluezDbusHelpers.IsBleOnlyDevice(resolvedDevice);

                try
                {
                    return await BluezBluetoothDeviceConnection.CreateAsync(
                        session,
                        matchedDevice.ObjectPath,
                        name,
                        address,
                        selectedService.Uuid,
                        characteristics,
                        cancellationToken,
                        selectedService.ObjectPath,
                        allowBleDisconnectOnDispose);
                }
                catch (Exception ex) when (
                    !isClassicAudioOnly &&
                    reachedLiveConnection &&
                    ex is not OperationCanceledException &&
                    (BluezBluetoothDeviceConnection.IsDisconnectIndicatingException(ex) ||
                     ex is InvalidOperationException))
                {
                    abortRemainingFallbacks = true;
                    if (ex is InvalidOperationException)
                    {
                        ex.Data["AttemptedLiveBleHandshake"] = true;
                        throw;
                    }

                    var wrapped = new InvalidOperationException(
                        $"{formattedAddress}: BLE link dropped before GATT services resolved ({ex.Message})",
                        ex);
                    wrapped.Data["AttemptedLiveBleHandshake"] = true;
                    throw wrapped;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException && !abortRemainingFallbacks)
            {
                diagnostics.Add($"{formattedAddress}: {exception.Message}");
            }
        }

        throw new InvalidOperationException(
            diagnostics.Count == 0
                ? "No QCY control address was found in BlueZ."
                : string.Join(Environment.NewLine, diagnostics));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _dbusClient.DisposeAsync();
    }

    private async Task<ManagedObjectsSnapshot> WaitForServicesResolvedAsync(
        string devicePath,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var deadline = startedAt + timeout;

        ManagedObjectsSnapshot last = await _dbusClient.GetManagedObjectsAsync(cancellationToken);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var dev = last.Devices.FirstOrDefault(d =>
                string.Equals(d.ObjectPath, devicePath, StringComparison.Ordinal));
            if (dev is null || !dev.Connected)
            {
                return last;
            }

            var hasJieli = HasDeviceService(last, dev, QcyUuids.JieliService);
            var hasMain = HasDeviceService(last, dev, QcyUuids.MainService);
            if (BluezDbusHelpers.IsClassicAudioOnlyDevice(dev, hasJieli, hasMain) &&
                !HasAnyQcyCharacteristic(last, devicePath))
            {
                return last;
            }

            var hasCompleteTarget = HasCompleteTargetCharacteristics(last, devicePath);
            if (BluezDbusHelpers.IsGattDiscoveryReady(
                dev.ServicesResolved,
                hasCompleteTarget,
                DateTimeOffset.UtcNow - startedAt,
                _servicesResolvedFallbackAfter))
            {
                // Brief settle window so BlueZ finishes exporting D-Bus GATT objects
                // and does not interleave ATT discovery PDUs with our first StartNotify/Write.
                if (_servicesResolvedSettleDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_servicesResolvedSettleDelay, cancellationToken);
                }

                return await _dbusClient.GetManagedObjectsAsync(cancellationToken);
            }

            await Task.Delay(_servicesResolvedPollInterval, cancellationToken);
            last = await _dbusClient.GetManagedObjectsAsync(cancellationToken);
        }

        return last;
    }

    private async Task ConnectDeviceAsync(
        IBluezDbusSession session,
        string devicePath,
        CancellationToken cancellationToken)
    {
        var disconnectedRetried = false;
        DateTimeOffset? inProgressDeadline = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await session.ConnectDeviceAsync(devicePath, cancellationToken);
                return;
            }
            catch (DBusException exception) when (
                exception.ErrorName.Contains("AlreadyConnected", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            catch (DBusException exception) when (
                exception.ErrorName.Contains("InProgress", StringComparison.OrdinalIgnoreCase))
            {
                inProgressDeadline ??= DateTimeOffset.UtcNow + _connectInProgressBudget;
                var remaining = inProgressDeadline.Value - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw;
                }

                var delay = remaining < _connectInProgressPollInterval
                    ? remaining
                    : _connectInProgressPollInterval;
                await Task.Delay(delay, cancellationToken);

                try
                {
                    if (await session.GetDeviceConnectedPropertyAsync(devicePath, cancellationToken))
                    {
                        return;
                    }
                }
                catch (Exception ex) when (!disconnectedRetried && IsDisconnectedException(ex))
                {
                    disconnectedRetried = true;
                    await _dbusClient.ResetSessionAsync(session, cancellationToken);
                    session = await _dbusClient.GetSessionAsync(cancellationToken);
                }

                if (DateTimeOffset.UtcNow >= inProgressDeadline.Value)
                {
                    throw;
                }
            }
            catch (Exception exception) when (!disconnectedRetried && IsDisconnectedException(exception))
            {
                disconnectedRetried = true;
                await _dbusClient.ResetSessionAsync(session, cancellationToken);
                session = await _dbusClient.GetSessionAsync(cancellationToken);
            }
        }
    }

    private static bool IsDisconnectedException(Exception exception) =>
        exception is DisconnectedException or BluezDisconnectedException;

    private static bool LooksLikeN65(BluezDeviceSnapshot device) =>
        device.Name?.Contains("N65", StringComparison.OrdinalIgnoreCase) == true ||
        device.Alias?.Contains("N65", StringComparison.OrdinalIgnoreCase) == true;

    private static bool HasDeviceService(
        ManagedObjectsSnapshot snapshot,
        BluezDeviceSnapshot device,
        Guid serviceUuid) =>
        device.AdvertisedServiceUuids.Contains(serviceUuid) ||
        snapshot.Services.Any(s =>
            string.Equals(s.DevicePath, device.ObjectPath, StringComparison.Ordinal) &&
            s.Uuid == serviceUuid);

    private static bool HasAnyQcyCharacteristic(ManagedObjectsSnapshot snapshot, string devicePath)
    {
        var servicePaths = snapshot.Services
            .Where(s => string.Equals(s.DevicePath, devicePath, StringComparison.Ordinal))
            .Select(s => s.ObjectPath)
            .ToHashSet(StringComparer.Ordinal);
        if (servicePaths.Count == 0)
        {
            return false;
        }

        return snapshot.Characteristics.Any(c =>
            servicePaths.Contains(c.ServicePath) &&
            (c.Uuid == QcyUuids.JieliCommand ||
             c.Uuid == QcyUuids.JieliNotification ||
             c.Uuid == QcyUuids.Command ||
             c.Uuid == QcyUuids.Notification));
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

    private static async Task TrySetLeDiscoveryFilterAsync(
        IBluezDbusSession session,
        string adapterPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await session.SetLeDiscoveryFilterAsync(adapterPath, cancellationToken);
        }
        catch (DBusException)
        {
            // Fall back to default BlueZ discovery if LE-only filtering is unsupported.
        }
    }

    private static async Task TryClearDiscoveryFilterAsync(
        IBluezDbusSession session,
        string adapterPath)
    {
        try
        {
            await session.ClearDiscoveryFilterAsync(adapterPath, CancellationToken.None);
        }
        catch
        {
        }
    }

    private static async Task<bool> StartDiscoveryAsync(
        IBluezDbusSession session,
        string adapterPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await session.StartDiscoveryAsync(adapterPath, cancellationToken);
            return true;
        }
        catch (DBusException exception) when (
            exception.ErrorName.Contains("InProgress", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    private async Task TryStopDiscoveryAndWaitAsync(IBluezDbusSession session, string adapterPath)
    {
        await TryStopDiscoveryAsync(session, adapterPath);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(600);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var snapshot = await _dbusClient.GetManagedObjectsAsync(CancellationToken.None);
                var adapter = snapshot.PoweredAdapters.FirstOrDefault(a =>
                    string.Equals(a.ObjectPath, adapterPath, StringComparison.Ordinal));
                if (adapter is null || !adapter.Discovering)
                {
                    return;
                }

                await Task.Delay(_stopDiscoveryPollInterval);
            }
            catch
            {
                return;
            }
        }
    }

    private static async Task TryStopDiscoveryAsync(IBluezDbusSession session, string adapterPath)
    {
        try
        {
            await session.StopDiscoveryAsync(adapterPath, CancellationToken.None);
        }
        catch
        {
        }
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
}
