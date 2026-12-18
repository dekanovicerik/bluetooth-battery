using System.Runtime.InteropServices;
using System.Windows.Threading;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace BluetoothBattery;

internal sealed class GattBatteryWatch : IDisposable
{
    private readonly BluetoothLEDevice device;
    private readonly GattDeviceService service;
    private readonly Dispatcher dispatcher;
    private readonly List<GattCharacteristic> subscribed = [];
    private bool levelCovered;
    private bool statusCovered;
    private bool levelReceived;
    private bool statusReceived;
    private bool disposed;
    private int? level;
    private int? statusLevel;

    private GattBatteryWatch(BluetoothLEDevice device, GattDeviceService service, Dispatcher dispatcher)
    {
        this.device = device;
        this.service = service;
        this.dispatcher = dispatcher;
    }

    public event Action? Changed;
    public int? Percent => level ?? statusLevel;
    public ChargeState Charge { get; private set; }
    public bool HasStatusSample { get; private set; }
    public bool HasLiveReadings => levelCovered && statusCovered && levelReceived && statusReceived;

    public static async Task<GattBatteryWatch?> OpenAsync(string endpointId, Dispatcher dispatcher, CancellationToken token)
    {
        var device = await BluetoothLEDevice.FromIdAsync(endpointId).AsTask(token);
        if (device is null)
            return null;

        GattBatteryWatch? watch = null;
        bool keep = false;
        try
        {
            if (device.ConnectionStatus != BluetoothConnectionStatus.Connected)
                return null;

            var services = await device.GetGattServicesForUuidAsync(GattServiceUuids.Battery,
                BluetoothCacheMode.Cached).AsTask(token);
            if (services.Status != GattCommunicationStatus.Success || services.Services.Count != 1)
            {
                foreach (var service in services.Services)
                    service.Dispose();
                return null;
            }

            // Preserve polling's handling of devices with more than one battery service.
            watch = new GattBatteryWatch(device, services.Services[0], dispatcher);
            watch.levelCovered = await watch.SubscribeAsync(GattCharacteristicUuids.BatteryLevel, token);
            watch.statusCovered = await watch.SubscribeAsync(BluetoothReader.StatusUuid, token);
            keep = watch.subscribed.Count > 0;
            return keep ? watch : null;
        }
        finally
        {
            if (!keep)
            {
                if (watch is null)
                    device.Dispose();
                else
                    watch.Dispose();
            }
        }
    }

    private async Task<bool> SubscribeAsync(Guid uuid, CancellationToken token)
    {
        var result = await service.GetCharacteristicsForUuidAsync(uuid, BluetoothCacheMode.Cached).AsTask(token);
        if (result.Status != GattCommunicationStatus.Success)
            return false;

        var characteristic = result.Characteristics.FirstOrDefault();
        if (characteristic is null)
        {
            MarkReceived(uuid);
            return true;
        }

        var properties = characteristic.CharacteristicProperties;
        var mode = properties.HasFlag(GattCharacteristicProperties.Notify)
            ? GattClientCharacteristicConfigurationDescriptorValue.Notify
            : properties.HasFlag(GattCharacteristicProperties.Indicate)
                ? GattClientCharacteristicConfigurationDescriptorValue.Indicate
                : GattClientCharacteristicConfigurationDescriptorValue.None;
        if (mode == GattClientCharacteristicConfigurationDescriptorValue.None)
            return false;

        characteristic.ValueChanged += OnValueChanged;
        subscribed.Add(characteristic);
        var status = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(mode).AsTask(token);
        if (status != GattCommunicationStatus.Success)
        {
            characteristic.ValueChanged -= OnValueChanged;
            subscribed.Remove(characteristic);
            return false;
        }

        if (properties.HasFlag(GattCharacteristicProperties.Read))
        {
            try { Apply(uuid, await BluetoothReader.ReadBytesAsync(characteristic, token)); }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException) { }
        }

        return true;
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        foreach (var characteristic in subscribed.ToArray())
        {
            if (disposed)
                return;
            if (characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                Apply(characteristic.Uuid, await BluetoothReader.ReadBytesAsync(characteristic, token));
        }
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var bytes = BluetoothReader.GetBytes(args.CharacteristicValue);
        Guid uuid = sender.Uuid;
        dispatcher.BeginInvoke(() =>
        {
            if (!disposed && Apply(uuid, bytes))
                Changed?.Invoke();
        });
    }

    private bool Apply(Guid uuid, byte[] data)
    {
        if (uuid == GattCharacteristicUuids.BatteryLevel)
        {
            if (data is not [<= 100, ..])
                return false;

            bool changed = level != data[0];
            level = data[0];
            MarkReceived(uuid);
            return changed;
        }

        if (data.Length < 3)
            return false;

        var value = BluetoothReader.DecodeBatteryStatus(data);
        bool statusChanged = Charge != value.Charge || statusLevel != value.Percent;
        Charge = value.Charge;
        HasStatusSample = true;
        statusLevel = value.Percent;
        MarkReceived(uuid);
        return statusChanged;
    }

    private void MarkReceived(Guid uuid)
    {
        if (uuid == GattCharacteristicUuids.BatteryLevel)
            levelReceived = true;
        else
            statusReceived = true;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        foreach (var characteristic in subscribed)
            characteristic.ValueChanged -= OnValueChanged;
        service.Dispose();
        device.Dispose();
    }
}


