using System.Runtime.InteropServices;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace BluetoothBattery;

public record DeviceBattery(string Id, string Name, int? Percent, ChargeState Charge, DeviceKind Kind, Guid? AudioContainerId = null, bool ReportsCompletion = false, bool EstimatedFull = false)
{
    public bool IsOnPower => Charge is ChargeState.Charging or ChargeState.Plugged or ChargeState.Complete;
    public bool IsFullOnPower => Charge == ChargeState.Complete || EstimatedFull ||
        (!ReportsCompletion && IsOnPower && Percent == 100);
    public bool IsCharging => Charge == ChargeState.Charging && !IsFullOnPower;
}

public enum ChargeState { Unknown, Unplugged, Plugged, Charging, Complete }

public record PairedDevice(string Id, string Name, DeviceKind Kind, Guid? ContainerId, string? LeId)
{
    public bool CanConnect => LeId is not null || (ContainerId.HasValue && Kind is DeviceKind.Audio or DeviceKind.Headphones);
}

public enum DeviceKind { Generic, Audio, Headphones, Mouse, Keyboard, Controller, Phone }

public static class BluetoothReader
{
    private const string Connected = "System.Devices.Aep.IsConnected";
    private const string Address = "System.Devices.Aep.DeviceAddress";
    private const string EndpointContainer = "System.Devices.Aep.ContainerId";
    private const string MajorClass = "System.Devices.Aep.Bluetooth.Cod.Major";
    private const string Container = "System.Devices.ContainerId";
    private const string BatteryProperty = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    internal static readonly Guid StatusUuid = new("00002bed-0000-1000-8000-00805f9b34fb");

    private static readonly string[] EndpointProperties =
        [Address, EndpointContainer, MajorClass, BatteryProperty, Connected];

    public static async Task<(IReadOnlyList<DeviceBattery> Connected, IReadOnlyList<PairedDevice> Offline)> ReadAsync(
        CancellationToken token)
    {
        var devices = DescribeEndpoints(await GetEndpointsAsync(token));
        var readings = await Task.WhenAll(devices.Where(d => d.IsConnected)
            .Select(d => ReadDeviceAsync(d, null, token)));
        return (readings, devices.Where(d => !d.IsConnected).Select(d => d.Device).ToArray());
    }

    internal static async Task<Endpoint[]> GetEndpointsAsync(CancellationToken token)
    {
        var classic = DeviceInformation.FindAllAsync(Selector(false), EndpointProperties,
            DeviceInformationKind.AssociationEndpoint).AsTask(token);
        var le = DeviceInformation.FindAllAsync(Selector(true), EndpointProperties,
            DeviceInformationKind.AssociationEndpoint).AsTask(token);
        await Task.WhenAll(classic, le);
        return classic.Result.Select(d => new Endpoint(d, false))
            .Concat(le.Result.Select(d => new Endpoint(d, true))).ToArray();
    }

    internal static DeviceWatcher CreateWatcher(bool le) =>
        DeviceInformation.CreateWatcher(Selector(le), EndpointProperties, DeviceInformationKind.AssociationEndpoint);

    private static string Selector(bool le)
    {
        string live = le ? BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected)
            : BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
        string paired = le ? BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)
            : BluetoothDevice.GetDeviceSelectorFromPairingState(true);
        return $"({live}) OR ({paired})";
    }

    internal static bool IsRelevantUpdate(DeviceInformationUpdate update) =>
        update.Properties.Keys.Any(key => EndpointProperties.Contains(key) ||
            key is "System.Devices.Aep.IsPaired" or "System.ItemNameDisplay");

    internal static DetectedDevice[] DescribeEndpoints(IEnumerable<Endpoint> endpoints) => endpoints
        .GroupBy(e => e.GroupId, StringComparer.OrdinalIgnoreCase)
        .Select(group => new DetectedDevice(Describe(group.Key, group.ToArray()),
            group.Where(e => e.IsConnected).ToArray(), group.Any(e => e.Device.Pairing.IsPaired)))
        .Where(d => d.IsConnected || d.IsPaired)
        .OrderBy(d => d.Device.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    private static PairedDevice Describe(string id, Endpoint[] endpoints)
    {
        var name = endpoints.Select(e => e.Device.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))
            ?? "Bluetooth device";
        var kind = GuessKind(name);
        if (kind == DeviceKind.Generic && endpoints.Any(e => e.Device.Properties.TryGetValue(MajorClass,
            out var major) && major is byte and 4 or ushort and 4 or uint and 4 or int and 4))
            kind = DeviceKind.Audio;
        return new PairedDevice(id, name, kind, GetContainer(endpoints[0].Device, EndpointContainer),
            endpoints.FirstOrDefault(e => e.IsLe)?.Device.Id);
    }

    public static async Task<bool> IsConnectedAsync(string id, CancellationToken token)
    {
        var classic = DeviceInformation.FindAllAsync(
            BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected),
            [EndpointContainer, Address], DeviceInformationKind.AssociationEndpoint).AsTask(token);
        var le = DeviceInformation.FindAllAsync(
            BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected),
            [EndpointContainer, Address], DeviceInformationKind.AssociationEndpoint).AsTask(token);
        await Task.WhenAll(classic, le);
        return classic.Result.Concat(le.Result).Any(device =>
            StringComparer.OrdinalIgnoreCase.Equals(GetContainer(device, EndpointContainer)?.ToString() ?? DeviceKey(device), id));
    }

    public static async Task<bool> ConnectAsync(PairedDevice device, CancellationToken token)
    {
        if (device.ContainerId is Guid container && device.Kind is DeviceKind.Audio or DeviceKind.Headphones &&
            await BluetoothAudioConnection.ConnectAsync(container, token))
        {
            while (!await IsConnectedAsync(device.Id, token))
                await Task.Delay(TimeSpan.FromMilliseconds(550), token);
            return true;
        }

        if (device.LeId is null)
            return false;

        using var peripheral = await BluetoothLEDevice.FromIdAsync(device.LeId).AsTask(token);
        if (peripheral is null)
            return false;

        var discovery = await peripheral.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(token);
        foreach (var service in discovery.Services)
            service.Dispose();
        return peripheral.ConnectionStatus == BluetoothConnectionStatus.Connected;
    }
    public static async Task<bool> DisconnectAsync(DeviceBattery device, CancellationToken token)
    {
        if (device.AudioContainerId is not Guid container)
            return false;

        bool requested = await BluetoothAudioConnection.DisconnectAsync(container, token);
        while (await IsConnectedAsync(device.Id, token))
        {
            if (!requested)
                return false;

            await Task.Delay(TimeSpan.FromMilliseconds(550), token);
        }

        return true;
    }

    private static string DeviceKey(DeviceInformation device)
    {
        if (device.Properties.TryGetValue(Address, out var address) && address is string { Length: > 0 } value)
            return value.Replace(":", "").Replace("-", "");
        return device.Id;
    }

    internal static async Task<DeviceBattery> ReadDeviceAsync(DetectedDevice detected, GattBatteryWatch? watch, CancellationToken token)
    {
        var device = detected.Device;
        var endpoints = detected.Connected;
        int? percent = watch?.Percent ?? detected.Reading.Percent;
        var charge = watch?.Charge ?? ChargeState.Unknown;
        bool reportsCompletion = false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            percent ??= await ReadWindowsBatteryAsync(endpoints, timeout.Token);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }

        var le = endpoints.FirstOrDefault(e => e.IsLe);
        if (le is not null && watch?.HasLiveReadings != true)
        {
            using var gattTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            gattTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var reading = await ReadGattAsync(le.Device.Id, percent is null, gattTimeout.Token);
                percent = reading.Percent ?? percent;
                if (reading.Charge != ChargeState.Unknown)
                    charge = reading.Charge;
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
            }
        }

        var classic = endpoints.FirstOrDefault(e => !e.IsLe);
        if (classic is not null && device.Name.Equals("ACCENTUM", StringComparison.OrdinalIgnoreCase))
        {
            using var accentumTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            accentumTimeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var reading = await AccentumCharging.ReadAsync(classic.Device.Id, accentumTimeout.Token);
                if (reading.Charge != ChargeState.Unknown)
                {
                    charge = reading.Charge;
                    reportsCompletion = true;
                }
                percent = reading.Percent ?? percent;
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or OperationCanceledException
                or System.IO.IOException)
            {
                token.ThrowIfCancellationRequested();
            }
        }

        return detected.Reading with { Percent = percent, Charge = charge, ReportsCompletion = reportsCompletion };
    }

    private static Guid? GetContainer(DeviceInformation device, string property) =>
        device.Properties.TryGetValue(property, out var value) && value is Guid id && id != Guid.Empty ? id : null;

    private static async Task<int?> ReadWindowsBatteryAsync(Endpoint[] endpoints, CancellationToken token)
    {
        var containers = endpoints.Select(e => GetContainer(e.Device, EndpointContainer)).OfType<Guid>().ToHashSet();
        foreach (var container in containers)
        {
            if (await ReadContainerAsync(container) is int percent)
                return percent;
        }

        // Address lookup covers devices whose association endpoint has no usable PnP container ID.
        foreach (var address in endpoints.Select(e => DeviceKey(e.Device)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (address.Length != 12 || !address.All(Uri.IsHexDigit))
                continue;

            var nodes = await DeviceInformation.FindAllAsync(
                $"System.Devices.DeviceInstanceId:~~\"DEV_{address}\"",
                [Container, BatteryProperty], DeviceInformationKind.Device).AsTask(token);
            foreach (var node in nodes)
            {
                if (Percent(node) is int percent)
                    return percent;
                if (GetContainer(node, Container) is Guid id && containers.Add(id) &&
                    await ReadContainerAsync(id) is int relatedPercent)
                    return relatedPercent;
            }
        }

        return null;

        async Task<int?> ReadContainerAsync(Guid container)
        {
            var members = await DeviceInformation.FindAllAsync(
                $"System.Devices.ContainerId:=\"{container:B}\"",
                [BatteryProperty], DeviceInformationKind.Device).AsTask(token);
            return members.Select(Percent).FirstOrDefault(level => level.HasValue);
        }
    }

    private static int? Percent(DeviceInformation device) =>
        device.Properties.TryGetValue(BatteryProperty, out var value) ? value switch
        {
            byte level when level <= 100 => level,
            int level when level is >= 0 and <= 100 => level,
            uint level when level <= 100 => (int)level,
            _ => null
        } : null;

    private static async Task<(int? Percent, ChargeState Charge)> ReadGattAsync(
        string deviceId, bool needsLevel, CancellationToken token)
    {
        using var device = await BluetoothLEDevice.FromIdAsync(deviceId).AsTask(token);
        if (device is null || device.ConnectionStatus != BluetoothConnectionStatus.Connected)
            return (null, ChargeState.Unknown);

        var services = await device.GetGattServicesForUuidAsync(GattServiceUuids.Battery,
            BluetoothCacheMode.Cached).AsTask(token);
        if (services.Status != GattCommunicationStatus.Success)
            return (null, ChargeState.Unknown);

        try
        {
            int? level = null;
            ChargeState charge = ChargeState.Unknown;
            foreach (var service in services.Services)
            {
                if (needsLevel && level is null)
                {
                    var bytes = await ReadCharacteristicAsync(service, GattCharacteristicUuids.BatteryLevel, token);
                    if (bytes is [<= 100, ..])
                        level = bytes[0];
                }

                var status = DecodeBatteryStatus(await ReadCharacteristicAsync(service, StatusUuid, token));
                if (status.Charge > charge)
                    charge = status.Charge;
                if (needsLevel)
                    level ??= status.Percent;

            }

            return (level, charge);
        }
        finally
        {
            foreach (var service in services.Services)
                service.Dispose();
        }
    }

    internal static (int? Percent, ChargeState Charge) DecodeBatteryStatus(byte[] status)
    {
        if (status.Length < 3)
            return (null, ChargeState.Unknown);

        // Battery Service 1.1 uses bits 5–6 of the little-endian Power State for charging.
        int wired = (status[1] >> 1) & 0b11;
        int wireless = (status[1] >> 3) & 0b11;
        var charge = (((status[1] >> 5) & 0b11), wired, wireless) switch
        {
            (1, _, _) => ChargeState.Charging,
            (_, 1, _) or (_, _, 1) => ChargeState.Plugged,
            (_, 0, 0) => ChargeState.Unplugged,
            _ => ChargeState.Unknown
        };
        int index = 3 + ((status[0] & 1) != 0 ? 2 : 0);
        int? percent = (status[0] & 2) != 0 && status.Length > index && status[index] <= 100 ? status[index] : null;
        return (percent, charge);
    }

    private static async Task<byte[]> ReadCharacteristicAsync(
        GattDeviceService service, Guid uuid, CancellationToken token)
    {
        var characteristics = await service.GetCharacteristicsForUuidAsync(uuid,
            BluetoothCacheMode.Cached).AsTask(token);
        if (characteristics.Status != GattCommunicationStatus.Success)
            return [];

        var characteristic = characteristics.Characteristics.FirstOrDefault(item =>
            item.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read));
        if (characteristic is null)
            return [];

        return await ReadBytesAsync(characteristic, token);
    }

    internal static async Task<byte[]> ReadBytesAsync(GattCharacteristic characteristic, CancellationToken token)
    {
        var result = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(token);
        if (result.Status != GattCommunicationStatus.Success)
            return [];

        return GetBytes(result.Value);
    }

    internal static byte[] GetBytes(IBuffer value)
    {
        using var reader = DataReader.FromBuffer(value);
        var bytes = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static DeviceKind GuessKind(string name)
    {
        string normalized = name.ToLowerInvariant();
        if (normalized.Contains("mouse")) return DeviceKind.Mouse;
        if (normalized.Contains("keyboard")) return DeviceKind.Keyboard;
        if (normalized.Contains("controller") || normalized.Contains("gamepad")) return DeviceKind.Controller;
        if (normalized.Contains("phone")) return DeviceKind.Phone;
        if (normalized.Contains("head") || normalized.Contains("buds") ||
            normalized.Contains("airpods")) return DeviceKind.Headphones;
        return DeviceKind.Generic;
    }

    internal sealed record Endpoint(DeviceInformation Device, bool IsLe)
    {
        public string GroupId => GetContainer(Device, EndpointContainer)?.ToString() ?? DeviceKey(Device);
        public bool IsConnected => Device.Properties.TryGetValue(Connected, out var value) && value is true;
    }

    internal sealed record DetectedDevice(PairedDevice Device, Endpoint[] Connected, bool IsPaired)
    {
        public bool IsConnected => Connected.Length > 0;
        public string? ConnectedLeId => Connected.FirstOrDefault(e => e.IsLe)?.Device.Id;
        public DeviceBattery Reading => new(Device.Id, Device.Name,
            Connected.Select(e => Percent(e.Device)).FirstOrDefault(level => level.HasValue),
            ChargeState.Unknown, Device.Kind,
            Connected.Any(e => !e.IsLe) && Device.Kind is DeviceKind.Audio or DeviceKind.Headphones
                ? Device.ContainerId : null);
    }
}










