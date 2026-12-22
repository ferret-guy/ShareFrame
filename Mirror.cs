using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using static ShareFrame.Native;

namespace ShareFrame;

/// <summary>
/// Captures the monitor under the region with Windows.Graphics.Capture and copies the cropped
/// region GPU-to-GPU into a flip-model swap chain on the mirror window. No CPU readback.
/// All D3D work happens on one dedicated thread so the UI thread never blocks on the GPU.
/// </summary>
sealed class Mirror : IDisposable
{
    readonly IntPtr _hwnd;
    readonly object _gate = new();
    readonly AutoResetEvent _wake = new(false);
    readonly Thread _thread;
    volatile bool _quit;
    Rectangle _region;          // screen pixels, guarded by _gate
    bool _cursor = true;        // guarded by _gate

    // render-thread state
    ID3D11Device? _device;
    ID3D11DeviceContext? _ctx;
    IDXGISwapChain1? _swap;
    long _adapterLuid;
    int _swapW, _swapH;
    IDirect3DDevice? _winrtDevice;
    Direct3D11CaptureFramePool? _pool;
    GraphicsCaptureSession? _session;
    Direct3D11CaptureFrame? _held;   // newest frame, kept so we can re-crop when only the region moves
    SizeInt32 _poolSize;
    IntPtr _hmon;
    RECT _monRect;

    public string AdapterName { get; private set; } = "";
    public event Action? AdapterChanged;

    public Mirror(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _thread = new Thread(Loop) { IsBackground = true, Name = "ShareFrame render" };
        _thread.Start();
    }

    public void SetRegion(Rectangle r) { lock (_gate) _region = r; _wake.Set(); }
    public void SetCursor(bool on) { lock (_gate) _cursor = on; _wake.Set(); }

    void Loop()
    {
        while (true)
        {
            _wake.WaitOne();
            if (_quit) break;
            try { Tick(); }
            catch (Exception ex)
            {
                // Device lost, display mode change, monitor unplugged... rebuild from scratch.
                System.Diagnostics.Debug.WriteLine(ex);
                Teardown(full: true);
                Thread.Sleep(500);
                _wake.Set();
            }
        }
        Teardown(full: true);
    }

    void Tick()
    {
        Rectangle region; bool cursor;
        lock (_gate) { region = _region; cursor = _cursor; }
        if (region.Width < 1 || region.Height < 1) return;

        var rc = new RECT { Left = region.Left, Top = region.Top, Right = region.Right, Bottom = region.Bottom };
        IntPtr hmon = MonitorFromRect(ref rc, 2 /* nearest */);
        if (hmon != _hmon || _session == null) StartCapture(hmon);
        if (_session!.IsCursorCaptureEnabled != cursor) _session.IsCursorCaptureEnabled = cursor;

        // Drain to the newest frame.
        while (_pool!.TryGetNextFrame() is { } f) { _held?.Dispose(); _held = f; }
        if (_held == null) return;

        var cs = _held.ContentSize;
        if (cs.Width != _poolSize.Width || cs.Height != _poolSize.Height)
        {
            // Monitor resolution changed.
            _poolSize = cs;
            _held.Dispose(); _held = null;
            _pool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, cs);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(_hmon, ref mi); _monRect = mi.rcMonitor;
            return;
        }
        Render(region);
    }

    void Render(Rectangle region)
    {
        int w = region.Width, h = region.Height;
        if (w != _swapW || h != _swapH)
        {
            _ctx!.ClearState();
            _swap!.ResizeBuffers(0, (uint)w, (uint)h, Format.Unknown, SwapChainFlags.None).CheckError();
            _swapW = w; _swapH = h;
        }

        var access = WinRT.CastExtensions.As<Native.IDirect3DDxgiInterfaceAccess>(_held!.Surface);
        using var src = new ID3D11Texture2D(access.GetInterface(typeof(ID3D11Texture2D).GUID));
        using var back = _swap!.GetBuffer<ID3D11Texture2D>(0);

        // Region in monitor-local pixels, clamped to the captured frame.
        int sx = region.X - _monRect.Left, sy = region.Y - _monRect.Top;
        int l = Math.Max(0, sx), t = Math.Max(0, sy);
        int r = Math.Min(_poolSize.Width, sx + w), b = Math.Min(_poolSize.Height, sy + h);
        bool clipped = l != sx || t != sy || r != sx + w || b != sy + h;
        if (clipped)
        {
            using var rtv = _device!.CreateRenderTargetView(back);
            _ctx!.ClearRenderTargetView(rtv, new Color4(0, 0, 0, 1));
        }
        if (r > l && b > t)
            _ctx!.CopySubresourceRegion(back, 0, (uint)(l - sx), (uint)(t - sy), 0, src, 0,
                new Box(l, t, 0, r, b, 1));

        _swap.Present(0, PresentFlags.None);
    }

    void StartCapture(IntPtr hmon)
    {
        Teardown(full: false);
        EnsureDeviceFor(hmon);

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(hmon, ref mi);
        _monRect = mi.rcMonitor;
        _hmon = hmon;

        var item = CreateItemForMonitor(hmon);
        _poolSize = item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        _pool.FrameArrived += (_, _) => _wake.Set();
        _session = _pool.CreateCaptureSession(item);
        try { _session.IsBorderRequired = false; } catch { /* Windows 10: yellow border stays */ }
        _session.StartCapture();
    }

    /// <summary>Use the GPU that actually drives this monitor, so frames never cross adapters.</summary>
    void EnsureDeviceFor(IntPtr hmon)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
        IDXGIAdapter1? chosen = null;
        for (uint i = 0; chosen == null && factory.EnumAdapters1(i, out var adapter).Success; i++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                bool match = output.Description.Monitor == hmon;
                output.Dispose();
                if (match) { chosen = adapter; break; }
            }
            if (chosen == null) adapter.Dispose();
        }
        if (chosen == null) factory.EnumAdapters1(0, out chosen).CheckError();

        using (chosen)
        {
            var desc = chosen!.Description1;
            long luid = ((long)desc.Luid.HighPart << 32) | desc.Luid.LowPart;
            if (_device != null && luid == _adapterLuid) return;

            Teardown(full: true);
            D3D11.D3D11CreateDevice(chosen, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out _device).CheckError();
            _ctx = _device!.ImmediateContext;
            _adapterLuid = luid;
            AdapterName = desc.Description;

            lock (_gate) { _swapW = Math.Max(1, _region.Width); _swapH = Math.Max(1, _region.Height); }
            _swap = factory.CreateSwapChainForHwnd(_device, _hwnd, new SwapChainDescription1
            {
                Width = (uint)_swapW,
                Height = (uint)_swapH,
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput,
                SampleDescription = new SampleDescription(1, 0),
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = AlphaMode.Ignore,
            });
            factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAll);

            using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var p);
            _winrtDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(p);
            Marshal.Release(p);
        }
        AdapterChanged?.Invoke();
    }

    static GraphicsCaptureItem CreateItemForMonitor(IntPtr hmon)
    {
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        WindowsCreateString(cls, cls.Length, out var hs);
        try
        {
            RoGetActivationFactory(hs, typeof(IGraphicsCaptureItemInterop).GUID, out var pf);
            var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(pf);
            Marshal.Release(pf);
            var p = interop.CreateForMonitor(hmon, new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"));
            try { return GraphicsCaptureItem.FromAbi(p); }
            finally { Marshal.Release(p); }
        }
        finally { WindowsDeleteString(hs); }
    }

    void Teardown(bool full)
    {
        try { _held?.Dispose(); } catch { }
        try { _session?.Dispose(); } catch { }
        try { _pool?.Dispose(); } catch { }
        _held = null; _session = null; _pool = null; _hmon = 0;
        if (!full) return;
        try { _winrtDevice?.Dispose(); } catch { }
        _winrtDevice = null;
        _swap?.Dispose(); _swap = null;
        if (_ctx != null) { _ctx.ClearState(); _ctx.Flush(); _ctx.Dispose(); _ctx = null; }
        _device?.Dispose(); _device = null;
        _adapterLuid = 0;
    }

    public void Dispose()
    {
        _quit = true;
        _wake.Set();
        _thread.Join(2000);
    }
}
