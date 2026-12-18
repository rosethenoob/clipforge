using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ClipForge.App.Services;

/// <summary>
/// Tells when Windows changes its default speakers or mic, or a sound device comes or goes, so lists that say
/// "Default (Speakers)" can name the new device.
/// </summary>
/// <remarks>
/// WHY: the engine follows a new default device by itself (win-wasapi reconnects "default"), but the names in
/// Settings were read once, so they kept naming the old device. Windows calls <see cref="IMMNotificationClient"/> on
/// one of its own threads, often several times for one change (once per role, plus state changes), so
/// <see cref="Changed"/> is raised once, on the thread pool, after things have been quiet for a moment.
/// </remarks>
public sealed class AudioDeviceWatcher : IDisposable
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(400);

    private readonly Timer _settle;
    private readonly Client _client;
    private IMMDeviceEnumerator? _enumerator;

    /// <summary>Thread pool. Never raised after <see cref="Dispose"/>.</summary>
    public event Action? Changed;

    public AudioDeviceWatcher()
    {
        _settle = new Timer(_ => Changed?.Invoke());
        _client = new Client(() => _settle.Change(Settle, Timeout.InfiniteTimeSpan));
        try
        {
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (_enumerator.RegisterEndpointNotificationCallback(_client) != 0)
                Release();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            // No notifications: names are then only read when the page loads its lists, as before.
            Release();
        }
    }

    private void Release()
    {
        if (_enumerator is null)
            return;
        Marshal.ReleaseComObject(_enumerator);
        _enumerator = null;
    }

    public void Dispose()
    {
        Changed = null;
        if (_enumerator is not null)
        {
            try
            {
                _ = _enumerator.UnregisterEndpointNotificationCallback(_client);
            }
            catch (COMException)
            {
            }
            Release();
        }
        _settle.Dispose();
    }

    /// <summary>Kept apart from the watcher so Windows holds a reference to this small object only.</summary>
    [ComVisible(true)]
    private sealed class Client(Action onChange) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(IntPtr deviceId, int newState) => Notify();
        public int OnDeviceAdded(IntPtr deviceId) => Notify();
        public int OnDeviceRemoved(IntPtr deviceId) => Notify();
        public int OnDefaultDeviceChanged(int flow, int role, IntPtr defaultDeviceId) => Notify();
        public int OnPropertyValueChanged(IntPtr deviceId, PropertyKey key) => 0; // volume and the like: too chatty, no new names

        private int Notify()
        {
            onChange();
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey
    {
        public Guid FormatId;
        public int PropertyId;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject;

    // Only the methods up to the two that are used; the order is the vtable order.
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IntPtr device);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr device);
        int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged(IntPtr deviceId, int newState);
        [PreserveSig] int OnDeviceAdded(IntPtr deviceId);
        [PreserveSig] int OnDeviceRemoved(IntPtr deviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, IntPtr defaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged(IntPtr deviceId, PropertyKey key);
    }
}
