using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using static ShareFrame.Native;

namespace ShareFrame;

/// <summary>
/// The window you pick in Teams / Zoom / Discord / Meet. It is borderless, exactly the size of
/// the region, pinned to the bottom of the Z-order and almost fully transparent on screen
/// (window capture still sees it at full opacity), so it never gets in your way.
/// </summary>
sealed class MirrorForm : Form
{
    public const string Title = "Region Share (share this window)";

    public MirrorForm()
    {
        Text = Title;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        BackColor = Color.Black;
        AutoScaleMode = AutoScaleMode.None;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_APPWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetLayeredWindowAttributes(Handle, 0, 1, 0x2 /* LWA_ALPHA */);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }   // swap chain owns the pixels

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_WINDOWPOSCHANGING)
        {
            // Always stay at the bottom of the Z-order.
            var wp = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
            wp.hwndInsertAfter = HWND_BOTTOM;
            wp.flags &= ~SWP_NOZORDER;
            Marshal.StructureToPtr(wp, m.LParam, false);
        }
        base.WndProc(ref m);
    }
}

/// <summary>
/// The on-screen frame: a coloured border plus a small drag tab. The interior is cut out of the
/// window (clicks go straight through) and the whole frame is excluded from screen capture,
/// so viewers never see it.
/// </summary>
sealed class FrameForm : Form
{
    static readonly Color Accent = Color.FromArgb(255, 72, 0);
    readonly MirrorForm _mirrorForm = new();
    Mirror? _mirror;
    bool _cursor = true;

    public FrameForm()
    {
        Text = "Region Share frame";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Accent;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        var wa = Screen.PrimaryScreen!.WorkingArea;
        Size = new Size(Math.Min(1280, wa.Width - 80) + 2 * Border, Math.Min(720, wa.Height - 120) + Tab + 2 * Border);
        Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);
        MinimumSize = new Size(TabWidth + 20, Tab + 2 * Border + 60);
    }

    float Scale96 => DeviceDpi / 96f;
    int Border => (int)Math.Round(4 * Scale96);
    int Tab => (int)Math.Round(26 * Scale96);
    int TabWidth => (int)Math.Round(250 * Scale96);

    // Normally the label sits above the frame's top-left corner. When the frame is dragged (or
    // its top edge resized) against the top of a monitor there is no room for it there, so the
    // layout "flips": the top border disappears, the shared area starts at the monitor's first
    // pixel row, and the label hangs below the bottom-left corner instead. The window itself never
    // leaves the screen. The label is part of the frame window, which is excluded from capture,
    // so viewers never see it in either position.
    bool _flipped;
    bool _dragStartFlipped;

    int TopInset => _flipped ? 0 : Tab + Border;            // window top    -> shared area top
    int BottomInset => _flipped ? Border + Tab : Border;    // window bottom -> shared area bottom

    /// <summary>The shared area, in client coordinates.</summary>
    Rectangle Interior => new(Border, TopInset, Width - 2 * Border, Height - TopInset - BottomInset);

    /// <summary>The border ring's outer rectangle (the window minus the label strip).</summary>
    Rectangle Ring => new(0, _flipped ? 0 : Tab, Width, Height - Tab);

    Rectangle TabRect
    {
        get
        {
            if (!_flipped) return new(0, 0, TabWidth, Tab);
            // No room below the frame either (it spans the whole monitor height): tuck it inside.
            bool offScreen = Bottom > Screen.FromRectangle(Bounds).Bounds.Bottom;
            return offScreen ? new(Border, Interior.Bottom - Tab, TabWidth, Tab) : new(0, Height - Tab, TabWidth, Tab);
        }
    }
    Rectangle CloseRect { get { var t = TabRect; return new(t.Right - Tab, t.Top, Tab, Tab); } }

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= WS_EX_TOOLWINDOW; return cp; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
#if DEBUG
        if (Environment.GetEnvironmentVariable("SHAREFRAME_VISIBLE_TO_CAPTURE") == "1") return;   // for screenshots while testing
#endif
        SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _mirrorForm.FormClosed += (_, _) => Close();
        _mirrorForm.Show();
        _mirror = new Mirror(_mirrorForm.Handle);
        _mirror.AdapterChanged += () => { try { BeginInvoke(Invalidate); } catch { } };
        Sync();
#if DEBUG
        if (Environment.GetEnvironmentVariable("SHAREFRAME_SELFTEST") is { Length: > 0 } dir) SelfTest(dir);
#endif
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _mirror?.Dispose();
        base.OnFormClosed(e);
    }

#if DEBUG
    /// <summary>
    /// Drives the same WM_MOVING / WM_SIZING messages a real drag produces (no mouse involved),
    /// then photographs the frame as it actually appears on screen.
    /// </summary>
    void SelfTest(string dir)
    {
        int step = 0;
        var timer = new System.Windows.Forms.Timer { Interval = 700 };
        void Propose(int msg, int edge, RECT rc)
        {
            SendMessage(Handle, WM_ENTERSIZEMOVE, 0, 0);
            IntPtr mem = Marshal.AllocHGlobal(Marshal.SizeOf<RECT>());
            Marshal.StructureToPtr(rc, mem, false);
            SendMessage(Handle, msg, edge, mem);
            rc = Marshal.PtrToStructure<RECT>(mem);
            Marshal.FreeHGlobal(mem);
            SetBounds(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
        }
        timer.Tick += (_, _) =>
        {
            int monTop = Screen.FromControl(this).Bounds.Top;
            try { Run(monTop); }
            catch (Exception ex) { File.AppendAllText(Path.Combine(dir, "selftest.txt"), $"step {step}: {ex}\n"); timer.Stop(); Close(); }
            step++;
        };
        void Run(int monTop)
        {
            switch (step)
            {
                case 0: Propose(WM_MOVING, 0, new RECT { Left = Left, Top = monTop + 5, Right = Right, Bottom = monTop + 5 + Height }); break;
                case 2: Propose(WM_MOVING, 0, new RECT { Left = Left, Top = monTop + 200, Right = Right, Bottom = monTop + 200 + Height }); break;
                case 4: Propose(WM_SIZING, 3 /* WMSZ_TOP */, new RECT { Left = Left, Top = monTop + 3, Right = Right, Bottom = Bottom }); break;
                default:
                    const int w = 420, h = 70;
                    using (var bmp = new Bitmap(w, 2 * h + 10))
                    {
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.Clear(Color.Magenta);
                            var op = CopyPixelOperation.SourceCopy;
                            g.CopyFromScreen(Left, Top, 0, 0, new Size(w, h), op);
                            g.CopyFromScreen(Left, Bottom - h, 0, h + 10, new Size(w, h), op);
                        }
                        bmp.Save(Path.Combine(dir, $"selftest{step}.png"));
                    }
                    File.AppendAllText(Path.Combine(dir, "selftest.txt"),
                        $"step {step}: bounds={Bounds} flipped={_flipped} tab={TabRect} shared={RectangleToScreen(Interior)} mirror={_mirrorForm.Bounds}\n");
                    if (step == 5) Close();
                    break;
            }
        }
        timer.Start();
    }
#endif

    protected override void OnMove(EventArgs e) { base.OnMove(e); Sync(); }
    protected override void OnResize(EventArgs e) { base.OnResize(e); Sync(); }

    void Sync()
    {
        if (!IsHandleCreated || WindowState != FormWindowState.Normal) return;

        // Window shape = label + border ring; the interior is not part of the window at all.
        using (var path = new GraphicsPath(FillMode.Alternate))
        {
            path.AddRectangle(Ring);
            path.AddRectangle(Interior);
            var rgn = new Region(path);
            rgn.Union(TabRect);
            Region = rgn;
        }
        Invalidate();

        if (_mirror == null) return;
        var r = RectangleToScreen(Interior);
        SetWindowPos(_mirrorForm.Handle, HWND_BOTTOM, r.X, r.Y, r.Width, r.Height, SWP_NOACTIVATE);
        _mirror.SetRegion(r);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        using var font = new Font("Segoe UI", 9f, FontStyle.Bold);
        var i = Interior;
        var tab = TabRect; tab.Width -= Tab;
        TextRenderer.DrawText(g, $"  ⠿ Region Share  {i.Width}×{i.Height}", font, tab, Color.White,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, "✕", font, CloseRect, Color.White,
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && CloseRect.Contains(e.Location)) Close();
    }

    void ShowMenu(Point screen)
    {
        var menu = new ContextMenuStrip();
        foreach (var (w, h) in new[] { (1280, 720), (1600, 900), (1920, 1080), (2560, 1440) })
            menu.Items.Add($"{w} × {h}", null, (_, _) =>
                Size = new Size(w + 2 * Border, h + TopInset + BottomInset));
        menu.Items.Add(new ToolStripSeparator());
        var cur = new ToolStripMenuItem("Show mouse cursor to viewers") { Checked = _cursor };
        cur.Click += (_, _) => { _cursor = !_cursor; _mirror?.SetCursor(_cursor); };
        menu.Items.Add(cur);
        menu.Items.Add(new ToolStripMenuItem($"GPU: {_mirror?.AdapterName}") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Close());
        menu.Show(screen);
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_NCHITTEST:
                var p = PointToClient(new Point((short)(m.LParam.ToInt64() & 0xFFFF), (short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
                m.Result = HitTest(p);
                return;
            case WM_ENTERSIZEMOVE:
                _dragStartFlipped = _flipped;
                break;
            case WM_MOVING:
            case WM_SIZING:
                var rc = Marshal.PtrToStructure<RECT>(m.LParam);
                FlipNearMonitorTop(ref rc, sizing: m.Msg == WM_SIZING, Screen.FromPoint(Cursor.Position).Bounds.Top);
                Marshal.StructureToPtr(rc, m.LParam, false);
                m.Result = 1;
                return;
            case WM_NCLBUTTONDBLCLK:
                return;     // no maximise on double-click
            case WM_NCRBUTTONUP:
                ShowMenu(Cursor.Position);
                return;
        }
        base.WndProc(ref m);
    }

    /// <summary>
    /// Called for every step of a move or resize with the rectangle Windows proposes. Windows
    /// always proposes "where the drag started + how far the mouse moved", so the proposal is in
    /// the layout the drag started with; work out the shared area it implies, decide whether the
    /// label still fits above it, and hand back the window rectangle for the right layout.
    /// </summary>
    void FlipNearMonitorTop(ref RECT rc, bool sizing, int monTop)
    {
        int top = rc.Top + (_dragStartFlipped ? 0 : Tab + Border);          // proposed shared area
        int bottom = rc.Bottom - (_dragStartFlipped ? Border + Tab : Border);
        int snap = (int)Math.Round(12 * Scale96);

        _flipped = top - Border - Tab <= monTop + snap;                     // would the label touch the top?
        if (_flipped)
        {
            if (!sizing) bottom += monTop - top;                            // moving keeps the size
            rc.Top = monTop;
            rc.Bottom = bottom + Border + Tab;
        }
        else
        {
            rc.Top = top - Border - Tab;
            rc.Bottom = bottom + Border;
        }
    }

    int HitTest(Point p)
    {
        if (TabRect.Contains(p)) return CloseRect.Contains(p) ? HTCLIENT : HTCAPTION;
        var o = Ring;
        if (!o.Contains(p)) return HTNOWHERE;
        int grip = (int)Math.Round(18 * Scale96);
        bool hasTop = !_flipped;    // flipped: the monitor edge is the top border
        bool l = p.X < grip, r = p.X >= o.Right - grip, t = hasTop && p.Y < o.Top + grip, b = p.Y >= o.Bottom - grip;
        bool onL = p.X < Border, onR = p.X >= o.Right - Border, onT = hasTop && p.Y < o.Top + Border, onB = p.Y >= o.Bottom - Border;
        if ((onT || onL) && t && l) return HTTOPLEFT;
        if ((onT || onR) && t && r) return HTTOPRIGHT;
        if ((onB || onL) && b && l) return HTBOTTOMLEFT;
        if ((onB || onR) && b && r) return HTBOTTOMRIGHT;
        if (onL) return HTLEFT;
        if (onR) return HTRIGHT;
        if (onT) return HTTOP;
        if (onB) return HTBOTTOM;
        return HTCLIENT;
    }
}

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new FrameForm());
    }
}
