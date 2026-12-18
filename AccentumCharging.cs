using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace BluetoothBattery;

internal static class AccentumCharging
{
    private static readonly RfcommServiceId Gaia = RfcommServiceId.FromUuid(
        new Guid("a2129ff3-081b-4c45-8afe-469d9c4842ec"));

    public static async Task<(ChargeState Charge, int? Percent)> ReadAsync(string deviceId, CancellationToken token)
    {
        using var headset = await BluetoothDevice.FromIdAsync(deviceId).AsTask(token);
        if (headset is null || headset.ConnectionStatus != BluetoothConnectionStatus.Connected)
            return (ChargeState.Unknown, null);

        var result = await headset.GetRfcommServicesForIdAsync(Gaia, BluetoothCacheMode.Cached).AsTask(token);
        try
        {
            foreach (var service in result.Services)
            {
                var reading = await ReadStatusAsync(service, token);
                if (reading.Charge != ChargeState.Unknown)
                    return reading;
            }

            return (ChargeState.Unknown, null);
        }
        finally
        {
            foreach (var service in result.Services)
                service.Dispose();
        }
    }

    private static async Task<(ChargeState Charge, int? Percent)> ReadStatusAsync(RfcommDeviceService service, CancellationToken token)
    {
        using var socket = new StreamSocket();
        await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName,
            SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(token);

        using var writer = new DataWriter(socket.OutputStream);
        using var reader = new DataReader(socket.InputStream) { ByteOrder = ByteOrder.BigEndian };
        // GAIA v3 vendor commands 0x0602 (charging state) and 0x0603 (battery level).
        byte? status = await ReadValueAsync(2);
        var charge = status switch
        {
            0 => ChargeState.Unplugged,
            1 => ChargeState.Charging,
            2 => ChargeState.Complete,
            _ => ChargeState.Unknown
        };

        // Windows' hands-free profile can round the percentage. Read the level from the headset while it is on power.
        byte? percent = null;
        if (status is 1 or 2)
        {
            // Keep the reported charging state if the optional percentage request does not complete.
            try { percent = await ReadValueAsync(3); }
            catch (Exception ex) when (ex is OperationCanceledException or System.IO.IOException
                or System.Runtime.InteropServices.COMException) { }
        }
        return (charge, percent is <= 100 ? percent : null);

        async Task<byte?> ReadValueAsync(byte field)
        {
            writer.WriteBytes([0xFF, 3, 0, 0, 0x04, 0x95, 0x06, field]);
            await writer.StoreAsync().AsTask(token);

            while (await reader.LoadAsync(8).AsTask(token) == 8)
            {
                byte marker = reader.ReadByte();
                byte version = reader.ReadByte();
                byte flags = reader.ReadByte();
                uint payloadLength = reader.ReadByte();
                ushort vendor = reader.ReadUInt16();
                ushort command = reader.ReadUInt16();

                if (marker != 0xFF || version != 3 || (flags & ~1) != 0)
                    return null;

                if (vendor == 0x0495 && command == 0x0780 + field && payloadLength == 0)
                    return null;

                uint bodyLength = payloadLength + (uint)(flags & 1);
                if (bodyLength == 0)
                    continue;
                if (await reader.LoadAsync(bodyLength).AsTask(token) != bodyLength)
                    return null;

                var body = new byte[bodyLength];
                reader.ReadBytes(body);
                if (vendor != 0x0495)
                    continue;
                if (command == 0x0780 + field)
                    return null;
                if (command == 0x0700 + field && payloadLength > 0)
                    return body[0];
            }

            return null;
        }
    }
}


