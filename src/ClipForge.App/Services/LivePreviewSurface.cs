using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipForge.Core.Engine;

namespace ClipForge.App.Services;

/// <summary>
/// Shows the engine's shared preview textures in WPF without copying a frame
/// through main memory.
/// </summary>
/// <remarks>
/// WHY Direct3D 9: WPF's <see cref="D3DImage"/> only accepts a Direct3D 9
/// surface. A 9Ex device can open textures another process shares from
/// Direct3D 11, which is exactly what the engine provides.
///
/// WHY an extra copy: WPF keeps reading its surface for as long as it likes.
/// Copying each picture to a surface of our own means WPF never touches a
/// texture the engine may be drawing into, and the last picture stays up if
/// the engine stops.
///
/// WHY an image and not a window of the engine's own: a child window always
/// draws on top of WPF, so the overlay placement box couldn't be drawn over it.
///
/// THREADING: UI thread only. The frame event is waited for on a pool thread,
/// which just queues <see cref="ShowLatest"/>.
/// </remarks>
public sealed unsafe class LivePreviewSurface : IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly D3DImage _image = new();
    private readonly nint[] _sharedTextures = new nint[PreviewStreamInfo.TextureCount];
    private readonly nint[] _sharedSurfaces = new nint[PreviewStreamInfo.TextureCount];
    private nint _direct3D;
    private nint _device;
    private nint _surface;
    private MemoryMappedFile? _mapping;
    private MemoryMappedViewAccessor? _view;
    private EventWaitHandle? _frameEvent;
    private RegisteredWaitHandle? _wait;
    private int _showQueued;
    private long _lastFrame;
    private bool _disposed;

    public ImageSource Image => _image;
    public PreviewStreamInfo Info { get; }
    /// <summary>Pictures shown so far. The page turns this into the real frame rate.</summary>
    public long FramesShown { get; private set; }

    /// <summary>The graphics device was lost (driver restart, GPU removed). Dispose this and open a new one.</summary>
    public event Action? Lost;

    private LivePreviewSurface(PreviewStreamInfo info) => Info = info;

    /// <summary>
    /// Opens the stream, or returns null if this PC can't share it, e.g. when
    /// the engine records on a graphics card that drives no monitor.
    /// </summary>
    public static LivePreviewSurface? TryOpen(PreviewStreamInfo info, nint windowHandle)
    {
        var surface = new LivePreviewSurface(info);
        if (surface.Open(windowHandle))
            return surface;
        surface.Dispose();
        return null;
    }

    private bool Open(nint windowHandle)
    {
        if (Native.Direct3DCreate9Ex(Native.SdkVersion, out _direct3D) < 0 || !FindAdapter(out var adapter))
            return false;

        var parameters = new Native.PresentParameters
        {
            Windowed = 1,
            SwapEffect = Native.SwapEffectDiscard,
            DeviceWindow = windowHandle,
            BackBufferWidth = 1,
            BackBufferHeight = 1,
            PresentationInterval = Native.PresentIntervalImmediate,
        };
        nint device;
        var createDevice = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint, uint, Native.PresentParameters*, void*, nint*, int>)Method(_direct3D, 20);
        if (createDevice(_direct3D, adapter, Native.DeviceTypeHardware, windowHandle, Native.CreateFlags, &parameters, null, &device) < 0)
            return false;
        _device = device;

        var createTexture = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, uint, nint*, nint*, int>)Method(_device, 23);
        for (var i = 0; i < _sharedTextures.Length; i++)
        {
            var handle = (nint)Info.TextureHandles[i];
            nint texture, level;
            // Passing an existing handle opens that texture instead of creating one. Size and format must match exactly.
            if (createTexture(_device, (uint)Info.Width, (uint)Info.Height, 1, Native.UsageRenderTarget, Native.FormatA8R8G8B8, 0, &texture, &handle) < 0)
                return false;
            _sharedTextures[i] = texture;
            var getSurfaceLevel = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Method(texture, 18);
            if (getSurfaceLevel(texture, 0, &level) < 0)
                return false;
            _sharedSurfaces[i] = level;
        }

        // X8, not A8: whatever ends up in the recording's alpha channel, the preview has to be opaque.
        nint target;
        var createRenderTarget = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, uint, int, nint*, nint*, int>)Method(_device, 28);
        if (createRenderTarget(_device, (uint)Info.Width, (uint)Info.Height, Native.FormatX8R8G8B8, 0, 0, 0, &target, null) < 0)
            return false;
        _surface = target;

        try
        {
            _mapping = MemoryMappedFile.OpenExisting(Info.MappingName, MemoryMappedFileRights.Read);
            _view = _mapping.CreateViewAccessor(0, sizeof(long), MemoryMappedFileAccess.Read);
            _frameEvent = EventWaitHandle.OpenExisting(Info.FrameEventName);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return false; // the engine stopped in the meantime
        }

        _image.IsFrontBufferAvailableChanged += OnFrontBufferAvailableChanged;
        AttachSurface();
        _wait = ThreadPool.RegisterWaitForSingleObject(_frameEvent, (_, _) => QueueShow(), null, Timeout.Infinite, executeOnlyOnce: false);
        return true;
    }

    private bool FindAdapter(out uint adapter)
    {
        var count = ((delegate* unmanaged[Stdcall]<nint, uint>)Method(_direct3D, 4))(_direct3D);
        var getLuid = (delegate* unmanaged[Stdcall]<nint, uint, long*, int>)Method(_direct3D, 21);
        for (adapter = 0; adapter < count; adapter++)
        {
            long luid;
            if (getLuid(_direct3D, adapter, &luid) >= 0 && luid == Info.AdapterLuid)
                return true;
        }
        return false;
    }

    private void QueueShow()
    {
        // One queued update at a time: if the UI thread is busy, pictures are skipped instead of piling up.
        if (Interlocked.Exchange(ref _showQueued, 1) == 0)
            _dispatcher.BeginInvoke(DispatcherPriority.Render, ShowLatest);
    }

    private void ShowLatest()
    {
        Volatile.Write(ref _showQueued, 0);
        if (_disposed || _view is null || !_image.IsFrontBufferAvailable)
            return;
        var (frame, index) = PreviewStreamInfo.ReadPublished(_view.ReadInt64(0));
        if (frame == 0 || frame == _lastFrame || index >= _sharedSurfaces.Length)
            return;

        _image.Lock();
        try
        {
            var stretchRect = (delegate* unmanaged[Stdcall]<nint, nint, void*, nint, void*, uint, int>)Method(_device, 34);
            if (stretchRect(_device, _sharedSurfaces[index], null, _surface, null, 0) < 0)
            {
                Lost?.Invoke();
                return;
            }
            _image.AddDirtyRect(new Int32Rect(0, 0, _image.PixelWidth, _image.PixelHeight));
        }
        finally
        {
            _image.Unlock();
        }
        _lastFrame = frame;
        FramesShown++;
    }

    // WPF drops its side on a lock screen, a remote session or a driver restart. The surface has to be attached again afterward.
    private void OnFrontBufferAvailableChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!_image.IsFrontBufferAvailable || _disposed)
            return;
        AttachSurface();
        _lastFrame = 0;
        QueueShow();
    }

    private void AttachSurface()
    {
        _image.Lock();
        _image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, _surface, enableSoftwareFallback: true);
        _image.Unlock();
    }

    /// <summary>
    /// Reads the shown picture back as BGRA rows. Slow, and only for the UI
    /// checks: WPF can't render a <see cref="D3DImage"/> into a screenshot.
    /// </summary>
    public byte[]? ReadPixels()
    {
        if (_disposed || FramesShown == 0)
            return null;
        nint copy;
        var createPlain = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, nint*, nint*, int>)Method(_device, 36);
        if (createPlain(_device, (uint)Info.Width, (uint)Info.Height, Native.FormatX8R8G8B8, Native.PoolSystemMemory, &copy, null) < 0)
            return null;
        try
        {
            var readTarget = (delegate* unmanaged[Stdcall]<nint, nint, nint, int>)Method(_device, 32);
            var lockRect = (delegate* unmanaged[Stdcall]<nint, Native.LockedRect*, void*, uint, int>)Method(copy, 13);
            Native.LockedRect locked;
            if (readTarget(_device, _surface, copy) < 0 || lockRect(copy, &locked, null, Native.LockReadOnly) < 0)
                return null;
            var rowBytes = Info.Width * 4;
            var pixels = new byte[rowBytes * Info.Height];
            for (var y = 0; y < Info.Height; y++)
                Marshal.Copy(locked.Bits + y * locked.Pitch, pixels, y * rowBytes, rowBytes);
            ((delegate* unmanaged[Stdcall]<nint, int>)Method(copy, 14))(copy);
            return pixels;
        }
        finally
        {
            Release(ref copy);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _wait?.Unregister(null);
        _image.IsFrontBufferAvailableChanged -= OnFrontBufferAvailableChanged;
        _image.Lock();
        _image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, 0);
        _image.Unlock();
        _frameEvent?.Dispose();
        _view?.Dispose();
        _mapping?.Dispose();
        Release(ref _surface);
        for (var i = 0; i < _sharedTextures.Length; i++)
        {
            Release(ref _sharedSurfaces[i]);
            Release(ref _sharedTextures[i]);
        }
        Release(ref _device);
        Release(ref _direct3D);
    }

    /// <summary>Entry <paramref name="slot"/> of a COM object's method table. The numbers are the method order in d3d9.h.</summary>
    private static nint Method(nint instance, int slot) => (*(nint**)instance)[slot];

    private static void Release(ref nint instance)
    {
        if (instance != 0)
            Marshal.Release(instance);
        instance = 0;
    }

    private static class Native
    {
        public const uint SdkVersion = 32;
        public const uint DeviceTypeHardware = 1;
        // FPU_PRESERVE | MULTITHREADED | HARDWARE_VERTEXPROCESSING | NOWINDOWCHANGES
        public const uint CreateFlags = 0x2 | 0x4 | 0x40 | 0x800;
        public const uint SwapEffectDiscard = 1;
        public const uint PresentIntervalImmediate = 0x80000000;
        public const uint UsageRenderTarget = 1;
        public const uint FormatA8R8G8B8 = 21;
        public const uint FormatX8R8G8B8 = 22;
        public const uint PoolSystemMemory = 2;
        public const uint LockReadOnly = 0x10;

        [StructLayout(LayoutKind.Sequential)]
        public struct PresentParameters
        {
            public uint BackBufferWidth, BackBufferHeight, BackBufferFormat, BackBufferCount;
            public uint MultiSampleType, MultiSampleQuality;
            public uint SwapEffect;
            public nint DeviceWindow;
            public int Windowed, EnableAutoDepthStencil;
            public uint AutoDepthStencilFormat, Flags, RefreshRate, PresentationInterval;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct LockedRect
        {
            public int Pitch;
            public nint Bits;
        }

#pragma warning disable SYSLIB1054 // one simple import; generated marshalling adds nothing
        [DllImport("d3d9.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int Direct3DCreate9Ex(uint sdkVersion, out nint direct3D);
#pragma warning restore SYSLIB1054
    }
}
