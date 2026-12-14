using System;
using System.Runtime.InteropServices;

namespace ClipForge.App.Services;

/// <summary>
/// Names the current Windows default playback/recording device, so device
/// lists can say "Default (Speakers)" instead of a bare "Default".
/// </summary>
/// <remarks>
/// WHY: "Default" is where silent clips come from. With routing tools such as
/// Elgato Wave Link the Windows default is often a monitor's HDMI output or a
/// virtual cable that the game never plays to. Showing the real name makes
/// that visible at a glance. Uses the Core Audio MMDevice API directly
/// (classic COM interop); any failure just returns null.
/// </remarks>
internal static class DefaultAudioDevice
{
    private const int EDataFlowRender = 0;
    private const int EDataFlowCapture = 1;
    private const int ERoleConsole = 0;
    private const int StgmRead = 0;
    private static readonly PropertyKey FriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

    public static string? PlaybackName() => Name(EDataFlowRender);
    public static string? RecordingName() => Name(EDataFlowCapture);

    private static string? Name(int dataFlow)
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(dataFlow, ERoleConsole, out var device) != 0 || device is null)
                    return null;
                if (device.OpenPropertyStore(StgmRead, out var store) != 0 || store is null)
                    return null;
                var key = FriendlyName;
                if (store.GetValue(ref key, out var value) != 0)
                    return null;
                try
                {
                    return value.Type == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(value.Pointer) : null;
                }
                finally
                {
                    _ = PropVariantClear(ref value); // best-effort free of the string
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return null;
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey(Guid formatId, int propertyId)
    {
        public Guid FormatId = formatId;
        public int PropertyId = propertyId;
    }

    // Only the leading VARTYPE and the pointer member are read.
    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
        [FieldOffset(16)] private readonly IntPtr _padding;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr result);
        int OpenPropertyStore(int access, out IPropertyStore? store);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        int GetCount(out int count);
        int GetAt(int index, out PropertyKey key);
        int GetValue(ref PropertyKey key, out PropVariant value);
    }
}
