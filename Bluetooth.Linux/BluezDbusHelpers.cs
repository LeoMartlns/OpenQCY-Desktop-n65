using System.Globalization;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Protocol;

namespace OpenQCY_Desktop.Bluetooth.Linux;

public sealed record BluezDeviceSnapshot(
    string ObjectPath,
    string? Address,
    string? Name,
    string? Alias,
    bool Paired,
    bool Connected,
    bool ServicesResolved,
    short? Rssi,
    byte? BatteryPercentage,
    IReadOnlyDictionary<ushort, byte[]> ManufacturerData,
    IReadOnlyList<Guid> AdvertisedServiceUuids);

public sealed record BluezServiceSnapshot(
    string ObjectPath,
    string DevicePath,
    Guid Uuid);

public sealed record BluezCharacteristicSnapshot(
    string ObjectPath,
    string ServicePath,
    Guid Uuid,
    IReadOnlyList<string> Flags);

public static class BluezDbusHelpers
{
    private static readonly HashSet<Guid> ClassicAudioServiceUuids =
    [
        Guid.Parse("0000110a-0000-1000-8000-00805f9b34fb"), // AudioSource
        Guid.Parse("0000110b-0000-1000-8000-00805f9b34fb"), // AudioSink
        Guid.Parse("0000110c-0000-1000-8000-00805f9b34fb"), // A/V Remote Control Target
        Guid.Parse("0000110d-0000-1000-8000-00805f9b34fb"), // AdvancedAudioDistribution
        Guid.Parse("0000110e-0000-1000-8000-00805f9b34fb"), // A/V Remote Control
        Guid.Parse("0000111e-0000-1000-8000-00805f9b34fb"), // Handsfree
        Guid.Parse("0000111f-0000-1000-8000-00805f9b34fb"), // HandsfreeAudioGateway
    ];

    public static bool HasClassicAudioUuid(IEnumerable<Guid> serviceUuids)
    {
        ArgumentNullException.ThrowIfNull(serviceUuids);
        return serviceUuids.Any(ClassicAudioServiceUuids.Contains);
    }

    public static bool IsClassicAudioOnlyDevice(
        BluezDeviceSnapshot device,
        bool hasJieliService,
        bool hasMainService)
    {
        ArgumentNullException.ThrowIfNull(device);
        return !hasJieliService &&
               !hasMainService &&
               !device.AdvertisedServiceUuids.Contains(QcyUuids.JieliService) &&
               !device.AdvertisedServiceUuids.Contains(QcyUuids.MainService) &&
               !device.ManufacturerData.ContainsKey(QcyUuids.CompanyId) &&
               HasClassicAudioUuid(device.AdvertisedServiceUuids);
    }

    public static bool IsBleOnlyDevice(BluezDeviceSnapshot device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return !device.Paired && !HasClassicAudioUuid(device.AdvertisedServiceUuids);
    }

    public static ulong? ParseBluetoothAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var hex = address.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Trim();
        if (hex.Length != 12)
        {
            return null;
        }

        return ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    public static bool LooksLikeSupported(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("N70", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("N65", StringComparison.OrdinalIgnoreCase)) &&
        (name.Contains("QCY", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("MeloBuds", StringComparison.OrdinalIgnoreCase));

    public static ulong[] GetCandidateAddresses(BluetoothDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);

        // On the N65, the advertised ControlAddress is the classic BR/EDR address; the
        // advertisement's own BLE BluetoothAddress exposes Jieli service A002.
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

    public static bool IsGattDiscoveryReady(
        bool servicesResolved,
        bool hasCompleteTargetCharacteristics,
        TimeSpan elapsed,
        TimeSpan fallbackAfter) =>
        servicesResolved || (hasCompleteTargetCharacteristics && elapsed >= fallbackAfter);

    public static (bool CanRead, bool CanWrite, bool CanWriteWithoutResponse, bool CanNotify) ParseCharacteristicFlags(
        IReadOnlyList<string> flags)
    {
        var canRead = false;
        var canWrite = false;
        var canWriteWithoutResponse = false;
        var canNotify = false;

        foreach (var flag in flags)
        {
            if (flag.Equals("read", StringComparison.OrdinalIgnoreCase) ||
                flag.Equals("encrypt-read", StringComparison.OrdinalIgnoreCase) ||
                flag.Equals("encrypt-authenticated-read", StringComparison.OrdinalIgnoreCase))
            {
                canRead = true;
            }
            else if (flag.Equals("write-without-response", StringComparison.OrdinalIgnoreCase))
            {
                canWrite = true;
                canWriteWithoutResponse = true;
            }
            else if (flag.Equals("write", StringComparison.OrdinalIgnoreCase) ||
                flag.Equals("encrypt-write", StringComparison.OrdinalIgnoreCase) ||
                flag.Equals("encrypt-authenticated-write", StringComparison.OrdinalIgnoreCase) ||
                flag.Equals("reliable-write", StringComparison.OrdinalIgnoreCase))
            {
                canWrite = true;
            }
            else if (flag.Equals("notify", StringComparison.OrdinalIgnoreCase) ||
                flag.Equals("indicate", StringComparison.OrdinalIgnoreCase))
            {
                canNotify = true;
            }
        }

        return (canRead, canWrite, canWriteWithoutResponse, canNotify);
    }

    public static BluetoothDeviceInfo? TryCreateFromAdvertisement(BluezDeviceSnapshot device)
    {
        var address = ParseBluetoothAddress(device.Address);
        if (address is null)
        {
            return null;
        }

        if (!device.ManufacturerData.TryGetValue(QcyUuids.CompanyId, out var rawData))
        {
            return null;
        }

        var advertisement = QcyAdvertisement.Parse(rawData);
        if (advertisement is null)
        {
            return null;
        }

        var name = !string.IsNullOrWhiteSpace(device.Name)
            ? device.Name
            : !string.IsNullOrWhiteSpace(device.Alias) && !string.Equals(device.Alias, device.Address, StringComparison.OrdinalIgnoreCase)
                ? device.Alias
                : QcyUuids.ModelName(advertisement.VendorId);

        return new BluetoothDeviceInfo(
            device.ObjectPath,
            name,
            address.Value,
            advertisement.ControlAddress,
            advertisement.OtherAddress,
            advertisement.VendorId,
            device.Rssi ?? short.MinValue,
            advertisement.LeftBattery,
            advertisement.RightBattery,
            advertisement.CaseBattery,
            advertisement.LeftCharging,
            advertisement.RightCharging,
            advertisement.CaseCharging,
            DateTimeOffset.UtcNow);
    }

    public static BluetoothDeviceInfo? TryCreateFromKnownDevice(
        BluezDeviceSnapshot device,
        bool hasJieliService,
        bool hasMainService)
    {
        var fromAdv = TryCreateFromAdvertisement(device);
        if (fromAdv is not null)
        {
            return fromAdv;
        }

        var address = ParseBluetoothAddress(device.Address);
        if (address is null)
        {
            return null;
        }

        var displayName = !string.IsNullOrWhiteSpace(device.Name)
            ? device.Name
            : device.Alias;

        if (!hasJieliService && !hasMainService && !LooksLikeSupported(displayName))
        {
            return null;
        }

        var isN65 = hasJieliService ||
            (!hasMainService && displayName?.Contains("N65", StringComparison.OrdinalIgnoreCase) == true);
        var vendorId = isN65 ? QcyUuids.N65VendorId : QcyUuids.N70BlackVendorId;
        var name = string.IsNullOrWhiteSpace(displayName)
            ? (isN65 ? "QCY MeloBuds N65" : "QCY MeloBuds")
            : displayName;

        return new BluetoothDeviceInfo(
            device.ObjectPath,
            name,
            address.Value,
            null,
            null,
            vendorId,
            device.Rssi ?? short.MinValue,
            0,
            0,
            0,
            false,
            false,
            false,
            DateTimeOffset.UtcNow);
    }
}
