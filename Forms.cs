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
/// The on-screen frame: a coloured border with a tiny handle (drag grip + close) tucked inside
/// its top-left corner. The interior is cut out of the window, so clicks go straight through,
/// and the whole frame is excluded from screen capture, so viewers never see any of it.
/// </summary>
sealed class FrameForm : Form
{
    static readonly Color Accent = Color.FromArgb(255, 72, 0);
    readonly MirrorForm _mirrorForm = new();
    Mirror? _mirror;
    bool _cursor = true;
    bool _atTop;        // frame is touching the top of its monitor
    Size _grab;         // where inside the window the mouse grabbed it, for the current drag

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
        Size = new Size(Math.Min(1280, wa.Width - 80) + 2 * Border, Math.Min(720, wa.Height - 120) + 2 * Border);
        Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);
        MinimumSize = new Size(2 * Cell + 2 * Border + 40, Cell + 2 * Border + 40);
    }

    float Scale96 => DeviceDpi / 96f;
    int Border => (int)Math.Round(4 * Scale96);
    int Cell => (int)Math.Round(20 * Scale96);

    /// <summary>The hole in the window (client coordinates).</summary>
    Rectangle Hole => new(Border, Border, Width - 2 * Border, Height - 2 * Border);

    /// <summary>
    /// The shared area (client coordinates). Normally it is exactly the hole. When the frame
    /// touches the top of the monitor it also takes in the strip under the top border, so the
    /// share reaches the screen's very first pixel row while the border stays grabbable.
    /// </summary>
    Rectangle Shared => _atTop ? new(Border, 0, Width - 2 * Border, Height - Border) : Hole;

    Rectangle GripRect => new(Border, Border, Cell, Cell);
    Rectangle CloseRect => new(Border + Cell, Border, Cell, Cell);
    Rectangle HandleRect => Rectangle.Union(GripRect, CloseRect);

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
    /// Replays the positions a drag would produce (no mouse involved) and photographs the frame
    /// as it actually appears on screen.
    /// </summary>
    void SelfTest(string dir)
    {
        int step = 0;
        var timer = new System.Windows.Forms.Timer { Interval = 700 };
        timer.Tick += (_, _) =>
        {
            var mon = Screen.FromControl(this).Bounds;
            _grab = new Size(Border + Cell / 2, Border + Cell / 2);     // as if grabbed by the grip
            switch (step)
            {
                // drag up until the mouse is 6 px from the top, hold and wiggle, then drag away
                case 0: foreach (int y in new[] { 300, 120, 30, 6, 6, 8, 6 }) Location = DragTo(new Point(Left + _grab.Width + 3, mon.Top + y), mon); break;
                case 2: Location = DragTo(new Point(Left + _grab.Width, mon.Top + 220), mon); break;
                default:
                    const int w = 300, h = 60;
                    using (var bmp = new Bitmap(w, h))
                    {
                        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(Left, Top, 0, 0, new Size(w, h));
                        bmp.Save(Path.Combine(dir, $"selftest{step}.png"));
                    }
                    File.AppendAllText(Path.Combine(dir, "selftest.txt"),
                        $"step {step}: bounds={Bounds} atTop={_atTop} shared={RectangleToScreen(Shared)} mirror={_mirrorForm.Bounds}\n");
                    if (step == 3) Close();
                    break;
            }
            step++;
        };
        timer.Start();
    }
#endif

    protected override void OnMove(EventArgs e) { base.OnMove(e); Sync(); }
    protected override void OnResize(EventArgs e) { base.OnResize(e); Sync(); }

    void Sync()
    {
        if (!IsHandleCreated || WindowState != FormWindowState.Normal) return;
        _atTop = Top == Screen.FromRectangle(Bounds).Bounds.Top;

        // Window shape = border ring + handle; the rest of the interior is not part of the window.
        using (var path = new GraphicsPath(FillMode.Alternate))
        {
            path.AddRectangle(ClientRectangle);
            path.AddRectangle(Hole);
            var rgn = new Region(path);
            rgn.Union(HandleRect);
            Region = rgn;
        }
        Invalidate();

        if (_mirror == null) return;
        var r = RectangleToScreen(Shared);
        SetWindowPos(_mirrorForm.Handle, HWND_BOTTOM, r.X, r.Y, r.Width, r.Height, SWP_NOACTIVATE);
        _mirror.SetRegion(r);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // Grip: 2 x 3 dots.
        var grip = GripRect;
        float d = 2.2f * Scale96, gap = 5f * Scale96;
        float cx = grip.X + grip.Width / 2f, cy = grip.Y + grip.Height / 2f;
        for (int col = 0; col < 2; col++)
            for (int row = -1; row <= 1; row++)
                g.FillEllipse(Brushes.White, cx + (col - 0.5f) * gap - d / 2, cy + row * gap - d / 2, d, d);

        // Close: an X.
        var c = CloseRect;
        float m = 6f * Scale96;
        using var pen = new Pen(Color.White, 1.6f * Scale96);
        g.DrawLine(pen, c.Left + m, c.Top + m, c.Right - m, c.Bottom - m);
        g.DrawLine(pen, c.Right - m, c.Top + m, c.Left + m, c.Bottom - m);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (!CloseRect.Contains(e.Location)) return;
        if (e.Button == MouseButtons.Left) Close();
        else if (e.Button == MouseButtons.Right) ShowMenu(Cursor.Position);
    }

    void ShowMenu(Point screen)
    {
        var menu = new ContextMenuStrip();
        var shared = Shared;
        menu.Items.Add(new ToolStripMenuItem($"Sharing {shared.Width} × {shared.Height}") { Enabled = false });
        foreach (var (w, h) in new[] { (1280, 720), (1600, 900), (1920, 1080), (2560, 1440) })
            menu.Items.Add($"{w} × {h}", null, (_, _) =>
                Size = new Size(w + 2 * Border, h + (_atTop ? Border : 2 * Border)));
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
                _grab = new Size(Cursor.Position.X - Left, Cursor.Position.Y - Top);
                break;
            case WM_MOVING:
            {
                // Position the window from the mouse ourselves rather than adjusting the rectangle
                // Windows proposes: Windows carries any adjustment into its next proposal, which
                // makes snapping drift. Size is never touched here.
                var rc = Marshal.PtrToStructure<RECT>(m.LParam);
                int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
                var pos = DragTo(Cursor.Position, Screen.FromPoint(Cursor.Position).Bounds);
                rc.Left = pos.X; rc.Top = pos.Y; rc.Right = pos.X + w; rc.Bottom = pos.Y + h;
                Marshal.StructureToPtr(rc, m.LParam, false);
                m.Result = 1;
                return;
            }
            case WM_SIZING:
            {
                // Resizing the top edge up to the monitor top: land exactly on it.
                var rc = Marshal.PtrToStructure<RECT>(m.LParam);
                int monTop = Screen.FromPoint(Cursor.Position).Bounds.Top;
                if (rc.Top < monTop && rc.Top >= monTop - 2 * Border)
                {
                    rc.Top = monTop;
                    Marshal.StructureToPtr(rc, m.LParam, false);
                    m.Result = 1;
                    return;
                }
                break;
            }
            case WM_NCLBUTTONDBLCLK:
                return;     // no maximise on double-click
            case WM_NCRBUTTONUP:
                ShowMenu(Cursor.Position);
                return;
        }
        base.WndProc(ref m);
    }

    /// <summary>
    /// Where the window's top-left goes when the mouse (holding the window at _grab) is at
    /// <paramref name="cursor"/>. Near the top of the monitor the frame snaps onto the top edge.
    /// </summary>
    Point DragTo(Point cursor, Rectangle monitor)
    {
        int x = cursor.X - _grab.Width, y = cursor.Y - _grab.Height;
        int snap = (int)Math.Round(12 * Scale96);
        if (y <= monitor.Top + snap) y = monitor.Top;
        return new Point(x, y);
    }

    int HitTest(Point p)
    {
        if (CloseRect.Contains(p)) return HTCLIENT;
        if (GripRect.Contains(p)) return HTCAPTION;
        int grip = (int)Math.Round(18 * Scale96);
        bool l = p.X < grip, r = p.X >= Width - grip, t = p.Y < grip, b = p.Y >= Height - grip;
        bool onL = p.X < Border, onR = p.X >= Width - Border, onT = p.Y < Border, onB = p.Y >= Height - Border;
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
