using System.Collections.Concurrent;
using OpenQCY_Desktop.Protocol;
using Windows.Devices.Enumeration;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace OpenQCY_Desktop.Bluetooth;

public sealed class WindowsBluetoothTransport : IBluetoothTransport
{
    private const string BatteryLifeProperty = "System.Devices.BatteryLife";
    private const string IsConnectedProperty = "System.Devices.Aep.IsConnected";

    public async Task<BluetoothBatteryInfo?> FindWindowsBatteryAsync(
        CancellationToken cancellationToken = default)
    {
        var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
        var properties = new[] { BatteryLifeProperty, IsConnectedProperty };
        var pairedDevices = await DeviceInformation.FindAllAsync(selector, properties);
        cancellationToken.ThrowIfCancellationRequested();

        return pairedDevices
            .Where(device => LooksLikeSupported(device.Name))
            .Select(device => new
            {
                device.Name,
                Battery = ReadByteProperty(device, BatteryLifeProperty),
                IsConnected = ReadBooleanProperty(device, IsConnectedProperty),
            })
            .Where(device => device.Battery is <= 100)
            .OrderByDescending(device => device.IsConnected)
            .Select(device => new BluetoothBatteryInfo(
                device.Name,
                device.Battery!.Value,
                device.IsConnected))
            .FirstOrDefault();
    }

    public async Task<IReadOnlyList<BluetoothDeviceInfo>> FindPairedQcyDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        var devices = new List<BluetoothDeviceInfo>();
        var knownServices = new List<(DeviceInformation Info, Guid ServiceUuid)>();
        foreach (var serviceUuid in new[] { QcyUuids.JieliService, QcyUuids.MainService })
        {
            var serviceSelector = GattDeviceService.GetDeviceSelectorFromUuid(serviceUuid);
            foreach (var serviceInfo in await DeviceInformation.FindAllAsync(serviceSelector))
            {
                knownServices.Add((serviceInfo, serviceUuid));
            }
        }

        foreach (var (knownService, serviceUuid) in knownServices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GattDeviceService? service = null;
            try
            {
                service = await GattDeviceService.FromIdAsync(knownService.Id);
                cancellationToken.ThrowIfCancellationRequested();
                if (service is null)
                {
                    continue;
                }

                var device = await CreateKnownDeviceAsync(
                    service.Session.DeviceId.Id,
                    knownService.Name,
                    preferN65: serviceUuid == QcyUuids.JieliService,
                    cancellationToken);
                if (device is not null)
                {
                    devices.Add(device);
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                service?.Dispose();
            }
        }

        var pairedSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
        var pairedDevices = await DeviceInformation.FindAllAsync(pairedSelector);
        foreach (var pairedDevice in pairedDevices.Where(device => LooksLikeSupported(device.Name)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var device = await CreateKnownDeviceAsync(
                    pairedDevice.Id,
                    pairedDevice.Name,
                    preferN65: false,
                    cancellationToken);
                if (device is not null)
                {
                    devices.Add(device);
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // A cached Windows entry may be stale. Other candidates can still be valid.
            }
        }

        return devices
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

        var devices = new ConcurrentDictionary<ulong, BluetoothDeviceInfo>();
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active,
            AllowExtendedAdvertisements = true,
        };

        void OnReceived(BluetoothLEAdvertisementWatcher _, BluetoothLEAdvertisementReceivedEventArgs eventArgs)
        {
            foreach (var manufacturerData in eventArgs.Advertisement.ManufacturerData)
            {
                if (manufacturerData.CompanyId != QcyUuids.CompanyId)
                {
                    continue;
                }

                var advertisement = QcyAdvertisement.Parse(ReadBuffer(manufacturerData.Data));
                if (advertisement is null)
                {
                    continue;
                }

                var name = eventArgs.Advertisement.LocalName;
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = QcyUuids.ModelName(advertisement.VendorId);
                }

                var info = new BluetoothDeviceInfo(
                    QcyAdvertisement.FormatAddress(eventArgs.BluetoothAddress),
                    name,
                    eventArgs.BluetoothAddress,
                    advertisement.ControlAddress,
                    advertisement.OtherAddress,
                    advertisement.VendorId,
                    eventArgs.RawSignalStrengthInDBm,
                    advertisement.LeftBattery,
                    advertisement.RightBattery,
                    advertisement.CaseBattery,
                    advertisement.LeftCharging,
                    advertisement.RightCharging,
                    advertisement.CaseCharging,
                    eventArgs.Timestamp);

                devices.AddOrUpdate(eventArgs.BluetoothAddress, info, (_, previous) =>
                    info with
                    {
                        Name = string.IsNullOrWhiteSpace(info.Name) ? previous.Name : info.Name,
                        ControlAddress = info.ControlAddress ?? previous.ControlAddress,
                        OtherAddress = info.OtherAddress ?? previous.OtherAddress,
                    });
            }
        }

        watcher.Received += OnReceived;
        try
        {
            watcher.Start();
            await Task.Delay(duration, cancellationToken);
        }
        finally
        {
            watcher.Stop();
            watcher.Received -= OnReceived;
        }

        return devices.Values
            .OrderByDescending(device => QcyUuids.IsSupported(device.VendorId))
            .ThenByDescending(device => device.SignalStrength)
            .ToArray();
    }

    public static ulong[] GetCandidateAddresses(BluetoothDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);

        // On the N65, the advertised ControlAddress is the classic BR/EDR address and cannot be
        // opened over BLE GATT on Windows; the advertisement's own BluetoothAddress hosts A002.
        var ordered = QcyUuids.IsN65(device.VendorId)
            ? new ulong?[] { device.BluetoothAddress, device.ControlAddress, device.OtherAddress }
            : new ulong?[] { device.ControlAddress, device.BluetoothAddress, device.OtherAddress };

        return ordered
            .Where(address => address is > 0)
            .Select(address => address!.Value)
            .Distinct()
            .ToArray();
    }

    public static Guid[] GetCandidateServiceUuids(ushort vendorId) =>
        QcyUuids.IsN65(vendorId)
            ? [QcyUuids.JieliService, QcyUuids.MainService]
            : [QcyUuids.MainService, QcyUuids.JieliService];

    public async Task<IBluetoothDeviceConnection> ConnectAsync(
        BluetoothDeviceInfo device,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        var candidates = GetCandidateAddresses(device);
        var serviceUuids = GetCandidateServiceUuids(device.VendorId);

        var diagnostics = new List<string>();
        foreach (var address in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BluetoothLEDevice? bluetoothDevice = null;
            try
            {
                bluetoothDevice = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
                cancellationToken.ThrowIfCancellationRequested();
                if (bluetoothDevice is null)
                {
                    diagnostics.Add($"{QcyAdvertisement.FormatAddress(address)}: BLE device unavailable");
                    continue;
                }

                GattDeviceServicesResult? services = null;
                foreach (var serviceUuid in serviceUuids)
                {
                    services = await bluetoothDevice.GetGattServicesForUuidAsync(
                        serviceUuid,
                        BluetoothCacheMode.Uncached);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (services.Status == GattCommunicationStatus.Success && services.Services.Count > 0)
                    {
                        break;
                    }

                    if (services.Status != GattCommunicationStatus.Success)
                    {
                        break;
                    }
                }

                if (services is null || services.Status != GattCommunicationStatus.Success || services.Services.Count == 0)
                {
                    diagnostics.Add($"{QcyAdvertisement.FormatAddress(address)}: A001/A002 service not found ({services?.Status})");
                    bluetoothDevice.Dispose();
                    bluetoothDevice = null;
                    continue;
                }

                var service = services.Services[0];
                for (var index = 1; index < services.Services.Count; index++)
                {
                    services.Services[index].Dispose();
                }

                return await WindowsBluetoothDeviceConnection.CreateAsync(
                    bluetoothDevice,
                    service,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                bluetoothDevice?.Dispose();
                throw;
            }
            catch (Exception exception)
            {
                bluetoothDevice?.Dispose();
                diagnostics.Add($"{QcyAdvertisement.FormatAddress(address)}: {exception.Message}");
            }
        }

        throw new InvalidOperationException(
            diagnostics.Count == 0
                ? "No QCY control address was advertised."
                : string.Join(Environment.NewLine, diagnostics));
    }

    internal static byte[] ReadBuffer(IBuffer buffer)
    {
        using var reader = DataReader.FromBuffer(buffer);
        var value = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(value);
        return value;
    }

    private static bool LooksLikeSupported(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("N70", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("N65", StringComparison.OrdinalIgnoreCase)) &&
        (name.Contains("QCY", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("MeloBuds", StringComparison.OrdinalIgnoreCase));

    private static async Task<BluetoothDeviceInfo?> CreateKnownDeviceAsync(
        string deviceId,
        string? fallbackName,
        bool preferN65,
        CancellationToken cancellationToken)
    {
        using var bluetoothDevice = await BluetoothLEDevice.FromIdAsync(deviceId);
        cancellationToken.ThrowIfCancellationRequested();
        if (bluetoothDevice is null)
        {
            return null;
        }

        var name = string.IsNullOrWhiteSpace(bluetoothDevice.Name)
            ? fallbackName ?? (preferN65 ? "QCY MeloBuds N65" : "QCY MeloBuds")
            : bluetoothDevice.Name;
        var vendorId = preferN65 || name.Contains("N65", StringComparison.OrdinalIgnoreCase)
            ? QcyUuids.N65VendorId
            : QcyUuids.N70BlackVendorId;
        return new BluetoothDeviceInfo(
            deviceId,
            name,
            bluetoothDevice.BluetoothAddress,
            null,
            null,
            vendorId,
            short.MinValue,
            0,
            0,
            0,
            false,
            false,
            false,
            DateTimeOffset.UtcNow);
    }

    private static byte? ReadByteProperty(DeviceInformation device, string propertyName)
    {
        if (!device.Properties.TryGetValue(propertyName, out var value) || value is null)
        {
            return null;
        }

        return value switch
        {
            byte byteValue => byteValue,
            ushort ushortValue when ushortValue <= byte.MaxValue => (byte)ushortValue,
            uint uintValue when uintValue <= byte.MaxValue => (byte)uintValue,
            int intValue when intValue is >= byte.MinValue and <= byte.MaxValue => (byte)intValue,
            _ => null,
        };
    }

    private static bool ReadBooleanProperty(DeviceInformation device, string propertyName) =>
        device.Properties.TryGetValue(propertyName, out var value) && value is true;
}
