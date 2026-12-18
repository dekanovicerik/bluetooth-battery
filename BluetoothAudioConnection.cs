using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;

namespace BluetoothBattery;

internal static class BluetoothAudioConnection
{
    private const string AudioNodePrefix = @"SWD\MMDEVAPI\";
    private const int ClsctxAll = 23;
    private static readonly Guid EnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    public static Task<bool> ConnectAsync(Guid container, CancellationToken token) =>
        RequestAsync(container, AudioProperty.Reconnect, token);

    public static Task<bool> DisconnectAsync(Guid container, CancellationToken token) =>
        RequestAsync(container, AudioProperty.Disconnect, token);

    private static async Task<bool> RequestAsync(Guid container, AudioProperty property, CancellationToken token)
    {
        var members = await DeviceInformation.FindAllAsync(
            $"System.Devices.ContainerId:=\"{container:B}\"", [], DeviceInformationKind.Device).AsTask(token);
        var endpointIds = members.Select(d => d.Id)
            .Where(id => id.StartsWith(AudioNodePrefix, StringComparison.OrdinalIgnoreCase))
            .Select(id => id[AudioNodePrefix.Length..]).ToArray();

        return await Task.Run(() => TryRequest(endpointIds, property, token), token);
    }

    private static bool TryRequest(string[] endpointIds, AudioProperty property, CancellationToken token)
    {
        if (endpointIds.Length == 0)
            return false;

        var enumerator = (IAudioEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(EnumeratorClass, true)!)!;
        try
        {
            foreach (var endpointId in endpointIds)
            {
                token.ThrowIfCancellationRequested();
                if (enumerator.GetDevice(endpointId, out var endpoint) < 0)
                    continue;

                try
                {
                    if (TryRequestEndpoint(enumerator, endpoint, property))
                        return true;
                }
                finally
                {
                    Marshal.ReleaseComObject(endpoint);
                }
            }

            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private static bool TryRequestEndpoint(IAudioEnumerator enumerator, IAudioDevice endpoint, AudioProperty property)
    {
        Guid topologyId = typeof(IAudioTopology).GUID;
        if (endpoint.Activate(ref topologyId, ClsctxAll, IntPtr.Zero, out var topologyObject) < 0)
            return false;

        var topology = (IAudioTopology)topologyObject;
        try
        {
            if (topology.GetConnectorCount(out uint count) < 0)
                return false;

            for (uint index = 0; index < count; index++)
            {
                if (topology.GetConnector(index, out var connector) < 0)
                    continue;

                try
                {
                    if (connector.GetDeviceIdConnectedTo(out var filterId) >= 0 &&
                        TryRequestFilter(enumerator, filterId, property))
                        return true;
                }
                finally
                {
                    Marshal.ReleaseComObject(connector);
                }
            }

            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(topology);
        }
    }

    private static bool TryRequestFilter(IAudioEnumerator enumerator, string filterId, AudioProperty request)
    {
        if (enumerator.GetDevice(filterId, out var filter) < 0)
            return false;

        try
        {
            var controlId = typeof(IKsControl).GUID;
            if (filter.Activate(ref controlId, ClsctxAll, IntPtr.Zero, out var controlObject) < 0)
                return false;

            var control = (IKsControl)controlObject;
            try
            {
                var property = new KsProperty
                {
                    Set = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D"),
                    Id = (uint)request,
                    Flags = 1 // KSPROPERTY_TYPE_GET
                };
                return control.KsProperty(ref property, (uint)Marshal.SizeOf<KsProperty>(), IntPtr.Zero, 0, out _) >= 0;
            }
            finally
            {
                Marshal.ReleaseComObject(control);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(filter);
        }
    }

    // KSPROPERTY_BTAUDIO values from ksmedia.h.
    private enum AudioProperty : uint { Reconnect = 0, Disconnect = 1 }

    [StructLayout(LayoutKind.Sequential)]
    private struct KsProperty
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEnumerator
    {
        // Unused entries preserve the COM vtable order.
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IntPtr endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IAudioDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters,
            [MarshalAs(UnmanagedType.IUnknown)] out object value);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioTopology
    {
        [PreserveSig] int GetConnectorCount(out uint count);
        [PreserveSig] int GetConnector(uint index, out IAudioConnector connector);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioConnector
    {
        [PreserveSig] int GetType(out int type);
        [PreserveSig] int GetDataFlow(out int flow);
        [PreserveSig] int ConnectTo(IAudioConnector connector);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
        [PreserveSig] int GetConnectedTo(out IAudioConnector connector);
        [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KsProperty property, uint propertyLength,
            IntPtr data, uint dataLength, out uint bytesReturned);
    }
}

