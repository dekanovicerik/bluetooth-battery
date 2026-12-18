using System.Runtime.InteropServices;
using System.Windows.Threading;
using Windows.Devices.Enumeration;
using DetectedDevice = BluetoothBattery.BluetoothReader.DetectedDevice;
using Endpoint = BluetoothBattery.BluetoothReader.Endpoint;

namespace BluetoothBattery;

internal sealed record BatterySnapshot(IReadOnlyList<DeviceBattery> Connected, IReadOnlyList<PairedDevice> Offline);

internal sealed class BluetoothUpdates : IDisposable
{
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer changes;
    private readonly DispatcherTimer fallback;
    private readonly SemaphoreSlim deviceAccess = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly BatteryMonitor monitor = new();
    private readonly Dictionary<string, DeviceBattery> readings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GattBatteryWatch> subscriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> subscriptionRetries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> changed = new(StringComparer.OrdinalIgnoreCase);
    private readonly TransportWatcher[] watchers;
    private DetectedDevice[] inventory = [];
    private bool refreshRequested;
    private bool pollRequested;
    private bool directReadRequested;
    private bool disposed;
    private bool readFailed;

    public BluetoothUpdates(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        watchers = [new(this, false), new(this, true)];
        changes = new DispatcherTimer();
        changes.Tick += async (_, _) =>
        {
            changes.Stop();
            SyncWatchers();
            await RefreshAsync(poll: false);
        };
        fallback = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        fallback.Tick += async (_, _) =>
        {
            foreach (var watcher in watchers)
                watcher.Start();
            await RefreshAsync();
        };
    }

    public BatterySnapshot? Current { get; private set; }
    public event Action<BatterySnapshot, IReadOnlyList<BatteryNotice>>? SnapshotChanged;
    public event Action? ReadFailed;

    public void Start()
    {
        foreach (var watcher in watchers)
            watcher.Start();
        ScheduleRefresh(TimeSpan.FromSeconds(2));
        fallback.Start();
    }

    public async Task RefreshAsync(bool poll = true, bool readSubscriptions = false)
    {
        if (disposed)
            return;

        refreshRequested = true;
        pollRequested |= poll || readSubscriptions;
        directReadRequested |= readSubscriptions;
        try { await deviceAccess.WaitAsync(lifetime.Token); }
        catch (OperationCanceledException) { return; }

        try
        {
            if (disposed || !refreshRequested)
                return;

            refreshRequested = false;
            bool readAll = pollRequested;
            pollRequested = false;
            bool directRead = directReadRequested;
            directReadRequested = false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(22));

            if (!SyncWatchers())
            {
                var endpoints = await BluetoothReader.GetEndpointsAsync(timeout.Token);
                // The watchers may have completed while the fallback enumeration was running.
                if (!SyncWatchers())
                    SyncInventory(BluetoothReader.DescribeEndpoints(endpoints));
            }

            var toRead = inventory.Where(device => device.IsConnected &&
                (readAll || changed.Contains(device.Device.Id) || !readings.ContainsKey(device.Device.Id))).ToArray();
            changed.Clear();
            var results = await Task.WhenAll(toRead.Select(device => ReadAsync(device, directRead, timeout.Token)));
            if (disposed)
                return;

            for (int i = 0; i < results.Length; i++)
            {
                if (results[i] is { } result && IsCurrent(toRead[i]))
                    readings[result.Id] = WithLiveValues(result, subscriptions.GetValueOrDefault(result.Id));
            }

            Publish(readFailed);
            readFailed = false;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!disposed)
            {
                readFailed = true;
                ReadFailed?.Invoke();
            }
        }
        finally
        {
            deviceAccess.Release();
        }
    }

    public async Task<bool> ChangeConnectionAsync(Func<CancellationToken, Task<bool>> change, string? disconnectId = null)
    {
        await deviceAccess.WaitAsync(lifetime.Token);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            if (disconnectId is not null && subscriptions.Remove(disconnectId, out var watch))
            {
                watch.Dispose();
                subscriptionRetries.Remove(disconnectId);
            }
            return await change(timeout.Token);
        }
        finally
        {
            deviceAccess.Release();
        }
    }

    private bool SyncWatchers()
    {
        if (watchers.Any(watcher => !watcher.Ready))
            return false;

        SyncInventory(BluetoothReader.DescribeEndpoints(watchers.SelectMany(watcher => watcher.Endpoints.Values)));
        return true;
    }

    private void SyncInventory(DetectedDevice[] devices)
    {
        foreach (var old in inventory.Where(device => device.IsConnected))
        {
            var next = devices.FirstOrDefault(device =>
                StringComparer.OrdinalIgnoreCase.Equals(device.Device.Id, old.Device.Id));
            if (next is { IsConnected: true } && SameConnection(old, next))
                continue;

            string id = old.Device.Id;
            if (subscriptions.Remove(id, out var watch))
                watch.Dispose();
            subscriptionRetries.Remove(id);
            readings.Remove(id);
        }

        inventory = devices;
        // The first complete reading establishes a quiet baseline. Later connection changes are published
        // immediately, even when a battery read is still in flight.
        if (Current is not null)
            Publish();
    }

    private async Task<DeviceBattery?> ReadAsync(DetectedDevice device, bool directRead, CancellationToken token)
    {
        string id = device.Device.Id;
        subscriptions.TryGetValue(id, out var watch);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (watch is null && device.ConnectedLeId is { } leId && subscriptionRetries.GetValueOrDefault(id) <= now)
        {
            subscriptionRetries[id] = now.AddMinutes(2);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                watch = await GattBatteryWatch.OpenAsync(leId, dispatcher, attempt.Token);
                if (watch is not null)
                {
                    if (disposed || !IsCurrent(device))
                    {
                        watch.Dispose();
                        return null;
                    }

                    subscriptions[id] = watch;
                    var live = watch;
                    live.Changed += () => OnBatteryChanged(id, live);
                }
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
            }
        }

        if (disposed || !IsCurrent(device))
            return null;

        if (directRead && watch is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try { await watch.RefreshAsync(timeout.Token); }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
            }
        }

        var reading = await BluetoothReader.ReadDeviceAsync(device, watch, token);
        return IsCurrent(device) ? WithLiveValues(reading, watch) : null;
    }

    private void OnBatteryChanged(string id, GattBatteryWatch watch)
    {
        if (disposed || subscriptions.GetValueOrDefault(id) != watch || !readings.TryGetValue(id, out var reading))
            return;

        readings[id] = WithLiveValues(reading, watch);
        Publish();
    }

    private static DeviceBattery WithLiveValues(DeviceBattery reading, GattBatteryWatch? watch) =>
        watch is null ? reading : reading with
        {
            Percent = reading.ReportsCompletion ? reading.Percent ?? watch.Percent : watch.Percent ?? reading.Percent,
            Charge = !reading.ReportsCompletion && watch.HasStatusSample ? watch.Charge : reading.Charge
        };

    private bool IsCurrent(DetectedDevice device) => inventory.Any(current =>
        StringComparer.OrdinalIgnoreCase.Equals(current.Device.Id, device.Device.Id) && SameConnection(current, device));

    private static bool SameConnection(DetectedDevice first, DetectedDevice second) =>
        first.Connected.Select(e => e.Device.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(second.Connected.Select(e => e.Device.Id));

    private void Publish(bool force = false)
    {
        var devices = inventory.Where(device => device.IsConnected)
            .Select(device => readings.TryGetValue(device.Device.Id, out var previous)
                ? previous with { Name = device.Device.Name, Kind = device.Device.Kind, AudioContainerId = device.Reading.AudioContainerId }
                : device.Reading).ToArray();
        var offline = inventory.Where(device => !device.IsConnected).Select(device => device.Device).ToArray();
        var notices = monitor.Update(devices);
        var snapshot = new BatterySnapshot(monitor.Readings, offline);
        if (force || Current is null || !Current.Connected.SequenceEqual(snapshot.Connected) ||
            !Current.Offline.SequenceEqual(snapshot.Offline) || notices.Count != 0)
        {
            Current = snapshot;
            SnapshotChanged?.Invoke(snapshot, notices);
        }
    }

    private void ScheduleRefresh(TimeSpan delay)
    {
        if (changes.IsEnabled && changes.Interval <= delay)
            return;

        changes.Stop();
        changes.Interval = delay;
        changes.Start();
    }

    private void OnEndpointChanged(string? old, string? current)
    {
        if (old is not null)
            changed.Add(old);
        if (current is not null)
            changed.Add(current);

        if (watchers.All(watcher => watcher.Ready))
            ScheduleRefresh(TimeSpan.FromMilliseconds(120));
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        changes.Stop();
        fallback.Stop();
        lifetime.Cancel();
        foreach (var watcher in watchers)
            watcher.Stop();
        foreach (var watch in subscriptions.Values)
            watch.Dispose();
        subscriptions.Clear();
    }

    private sealed class TransportWatcher
    {
        private readonly DeviceWatcher watcher;

        public TransportWatcher(BluetoothUpdates owner, bool le)
        {
            watcher = BluetoothReader.CreateWatcher(le);
            watcher.Added += (_, device) => Post(() =>
            {
                var endpoint = new Endpoint(device, le);
                Endpoints[device.Id] = endpoint;
                owner.OnEndpointChanged(null, endpoint.GroupId);
            });
            watcher.Updated += (_, update) => Post(() =>
            {
                if (!Endpoints.TryGetValue(update.Id, out var endpoint))
                    return;

                string old = endpoint.GroupId;
                bool wasConnected = endpoint.IsConnected;
                bool wasPaired = endpoint.Device.Pairing.IsPaired;
                endpoint.Device.Update(update);
                if (BluetoothReader.IsRelevantUpdate(update) || old != endpoint.GroupId ||
                    wasConnected != endpoint.IsConnected || wasPaired != endpoint.Device.Pairing.IsPaired)
                    owner.OnEndpointChanged(old, endpoint.GroupId);
            });
            watcher.Removed += (_, update) => Post(() =>
            {
                if (Endpoints.Remove(update.Id, out var endpoint))
                    owner.OnEndpointChanged(endpoint.GroupId, null);
            });
            watcher.EnumerationCompleted += (_, _) => Post(() =>
            {
                Ready = true;
                owner.OnEndpointChanged(null, null);
            });
            watcher.Stopped += (_, _) => Post(() => Ready = false);

            void Post(Action action) => owner.dispatcher.BeginInvoke(() =>
            {
                if (!owner.disposed)
                    action();
            });
        }

        public Dictionary<string, Endpoint> Endpoints { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Ready { get; private set; }

        public void Start()
        {
            if (watcher.Status is not (DeviceWatcherStatus.Created or DeviceWatcherStatus.Stopped or DeviceWatcherStatus.Aborted))
                return;

            Ready = false;
            Endpoints.Clear();
            try { watcher.Start(); }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException) { }
        }

        public void Stop()
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                watcher.Stop();
        }
    }
}




