namespace BluetoothBattery;

internal enum BatteryNoticeKind { Low, Charging, Full, Unplugged, Connected, Disconnected }
internal enum TrayBatteryState { Normal, Low, Charging, Full }

internal record BatteryNotice(BatteryNoticeKind Kind, string Device, int? Percent = null)
{
    public string Title => Kind switch
    {
        BatteryNoticeKind.Low => "Low battery",
        BatteryNoticeKind.Charging => "Charging started",
        BatteryNoticeKind.Full => "Charging complete",
        BatteryNoticeKind.Unplugged => "Charger unplugged",
        BatteryNoticeKind.Connected => "Device connected",
        _ => "Device disconnected"
    };

    public string Message => Percent is int level ? $"{Device} · {level}%" : Device;
}

internal sealed class BatteryMonitor
{
    internal const int LowThreshold = 20;
    private const int EstimatedFullThreshold = 95;
    public IReadOnlyList<DeviceBattery> Readings { get; private set; } = [];
    private Dictionary<string, DeviceState>? previous;

    public IReadOnlyList<BatteryNotice> Update(IReadOnlyList<DeviceBattery> readings)
    {
        var notices = new List<BatteryNotice>();
        var next = new Dictionary<string, DeviceState>(StringComparer.OrdinalIgnoreCase);
        var display = new List<DeviceBattery>(readings.Count);
        foreach (var reading in readings)
        {
            DeviceState? old = previous?.GetValueOrDefault(reading.Id);
            var charge = reading.Charge == ChargeState.Unknown ? old?.Charge ?? ChargeState.Unknown : reading.Charge;
            int? level = reading.Percent ?? old?.Percent;
            bool reportsCompletion = reading.ReportsCompletion || old?.ReportsCompletion == true;
            bool chargingSession = charge != ChargeState.Unplugged &&
                (reading.Charge == ChargeState.Charging || old?.ChargingSession == true);
            // A missing power reading can preserve the session but cannot prove completion.
            bool estimated = !reportsCompletion && reading.IsOnPower && chargingSession &&
                reading.Percent is >= EstimatedFullThreshold and < 100;
            var device = reading with { ReportsCompletion = reportsCompletion, EstimatedFull = estimated };
            bool fullNotified = charge != ChargeState.Unplugged && (old?.FullNotified == true || device.IsFullOnPower);
            display.Add(device);

            if (previous is not null)
            {
                if (old is null)
                    notices.Add(new BatteryNotice(BatteryNoticeKind.Connected, device.Name));

                if (device.Percent is <= LowThreshold && old?.Percent is not <= LowThreshold && !device.IsCharging)
                    notices.Add(new BatteryNotice(BatteryNoticeKind.Low, device.Name, device.Percent));

                if (device.IsFullOnPower && old?.FullNotified != true)
                    notices.Add(new BatteryNotice(BatteryNoticeKind.Full, device.Name, device.Percent));
                else if (device.IsCharging && old?.Charge != ChargeState.Charging && old?.FullNotified != true)
                    notices.Add(new BatteryNotice(BatteryNoticeKind.Charging, device.Name, device.Percent));
                else if (device.Charge == ChargeState.Unplugged && old?.Charge is ChargeState.Charging or ChargeState.Plugged or ChargeState.Complete)
                    notices.Add(new BatteryNotice(BatteryNoticeKind.Unplugged, device.Name, device.Percent));
            }

            next.Add(device.Id, new DeviceState(device.Name, level, charge, fullNotified, chargingSession, reportsCompletion));
        }

        if (previous is not null)
        {
            foreach (var (id, device) in previous)
            {
                if (!next.ContainsKey(id))
                    notices.Add(new BatteryNotice(BatteryNoticeKind.Disconnected, device.Name));
            }
        }

        previous = next;
        Readings = display;
        return notices;
    }

    public static TrayBatteryState GetTrayState(IReadOnlyList<DeviceBattery> readings)
    {
        if (readings.Any(d => d.Percent is <= LowThreshold))
            return TrayBatteryState.Low;
        if (readings.Any(d => d.IsCharging))
            return TrayBatteryState.Charging;
        if (readings.Any(d => d.IsFullOnPower))
            return TrayBatteryState.Full;
        return TrayBatteryState.Normal;
    }

    private record DeviceState(string Name, int? Percent, ChargeState Charge, bool FullNotified, bool ChargingSession, bool ReportsCompletion);
}



