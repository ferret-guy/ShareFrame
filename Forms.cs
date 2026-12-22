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

    // When the frame is dragged against the top of a monitor the label "flips" inside the frame
    // (the empty strip it used to occupy hangs off-screen), so the shared area reaches the very
    // top edge. The label is part of the frame window, which is excluded from capture, so viewers
    // still never see it.
    int? _flipTop;
    bool Flipped => _flipTop == Top;
    Rectangle TabRect => Flipped ? new(Border, Tab + Border, TabWidth, Tab) : new(0, 0, TabWidth, Tab);
    Rectangle CloseRect { get { var t = TabRect; return new(t.Right - Tab, t.Top, Tab, Tab); } }

    /// <summary>The shared area, in client coordinates.</summary>
    Rectangle Interior => new(Border, Tab + Border, Width - 2 * Border, Height - Tab - 2 * Border);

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
        // Self-test without touching the user's mouse: pretend a drag proposed a spot near the
        // monitor top, then one lower down, and dump the resulting geometry and rendering.
        if (Environment.GetEnvironmentVariable("SHAREFRAME_SELFTEST") is { Length: > 0 } dir)
        {
            int step = 0;
            var timer = new System.Windows.Forms.Timer { Interval = 700 };
            timer.Tick += (_, _) =>
            {
                int monTop = Screen.FromControl(this).Bounds.Top;
                if (step == 0 || step == 2)
                {
                    int top = step == 0 ? monTop + 5 : monTop + 200;
                    var rc = new RECT { Left = Left, Top = top, Right = Right, Bottom = top + Height };
                    Snap(ref rc, monTop);
                    SetBounds(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
                }
                else
                {
                    using var bmp = new Bitmap(Width, Height);
                    DrawToBitmap(bmp, new Rectangle(Point.Empty, Size));
                    using var crop = bmp.Clone(new Rectangle(0, 0, 420, 110), bmp.PixelFormat);
                    crop.Save(Path.Combine(dir, $"selftest{step}.png"));
                    File.AppendAllText(Path.Combine(dir, "selftest.txt"),
                        $"step {step}: monTop={monTop} bounds={Bounds} flipped={Flipped} tab={TabRect} shared={RectangleToScreen(Interior)} mirror={_mirrorForm.Bounds}\n");
                    if (step == 3) Close();
                }
                step++;
            };
            timer.Start();
        }
#endif
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _mirror?.Dispose();
        base.OnFormClosed(e);
    }

    protected override void OnMove(EventArgs e) { base.OnMove(e); Sync(); }
    protected override void OnResize(EventArgs e) { base.OnResize(e); Sync(); }

    void Sync()
    {
        if (!IsHandleCreated || WindowState != FormWindowState.Normal) return;

        // Window shape = tab + border ring; the interior is not part of the window at all.
        using (var path = new GraphicsPath(FillMode.Alternate))
        {
            path.AddRectangle(new Rectangle(0, Tab, Width, Height - Tab));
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
                Size = new Size(w + 2 * Border, h + Tab + 2 * Border));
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
            case WM_MOVING:
                SnapToMonitorTop(m.LParam);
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

    /// <summary>Called for every step of a drag with the proposed window rectangle.</summary>
    void SnapToMonitorTop(IntPtr lParam)
    {
        var rc = Marshal.PtrToStructure<RECT>(lParam);
        Snap(ref rc, Screen.FromPoint(Cursor.Position).Bounds.Top);
        Marshal.StructureToPtr(rc, lParam, false);
    }

    void Snap(ref RECT rc, int monTop)
    {
        int snap = (int)Math.Round(12 * Scale96);
        if (rc.Top <= monTop + snap)
        {
            // Park the label strip and the top border just above the monitor, so the shared area
            // starts at the very first pixel row.
            int h = rc.Bottom - rc.Top;
            rc.Top = monTop - Tab - Border;
            rc.Bottom = rc.Top + h;
            _flipTop = rc.Top;
        }
        else _flipTop = null;
    }

    int HitTest(Point p)
    {
        if (TabRect.Contains(p)) return CloseRect.Contains(p) ? HTCLIENT : HTCAPTION;
        if (p.Y < Tab) return HTNOWHERE;
        int grip = (int)Math.Round(18 * Scale96);
        bool l = p.X < grip, r = p.X >= Width - grip, t = p.Y < Tab + grip, b = p.Y >= Height - grip;
        bool onL = p.X < Border, onR = p.X >= Width - Border, onT = p.Y < Tab + Border, onB = p.Y >= Height - Border;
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
