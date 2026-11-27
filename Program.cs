using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NetSpeedBar;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "NetSpeedBar_SingleInstance", out bool created);
        if (!created) return;
        ApplicationConfiguration.Initialize();
        Application.Run(new MeterForm());
    }
}

class MeterForm : Form
{
    const int WS_EX_TOOLWINDOW = 0x80;
    const int WS_EX_NOACTIVATE = 0x08000000;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly NotifyIcon tray = new();
    readonly ToolTip tip = new();
    readonly string cfgDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetSpeedBar");
    string CfgFile => Path.Combine(cfgDir, "settings.txt");

    long lastRx, lastTx, startRx, startTx;
    DateTime lastTime;
    double downBps, upBps;
    bool useBits = false;
    string adapterId = ""; // empty = all active adapters
    Point dragStart;
    bool dragging;
    int tick;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation => true;

    public MeterForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(24, 24, 24);
        Opacity = 0.9;
        Size = new Size(118, 38);
        DoubleBuffered = true;

        LoadSettings();
        if (Location == Point.Empty || !Screen.AllScreens.Any(s => s.Bounds.Contains(Location)))
            PlaceOnTaskbar();

        BuildMenu();

        var (rx, tx) = ReadTotals();
        lastRx = startRx = rx;
        lastTx = startTx = tx;
        lastTime = DateTime.UtcNow;

        timer.Tick += (_, _) => OnTick();
        timer.Start();
    }

    void PlaceOnTaskbar()
    {
        var s = Screen.PrimaryScreen!;
        int tbH = s.Bounds.Bottom - s.WorkingArea.Bottom;
        int x = s.Bounds.Right - Width - 330;
        int y = tbH > 10 ? s.WorkingArea.Bottom + (tbH - Height) / 2 : s.Bounds.Bottom - Height - 4;
        Location = new Point(x, y);
    }

    IEnumerable<NetworkInterface> Adapters()
    {
        var all = NetworkInterface.GetAllNetworkInterfaces().Where(n =>
            n.OperationalStatus == OperationalStatus.Up &&
            n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
            n.NetworkInterfaceType != NetworkInterfaceType.Tunnel);
        if (adapterId != "") all = all.Where(n => n.Id == adapterId);
        return all;
    }

    (long rx, long tx) ReadTotals()
    {
        long rx = 0, tx = 0;
        foreach (var n in Adapters())
        {
            try
            {
                var st = n.GetIPv4Statistics();
                rx += st.BytesReceived;
                tx += st.BytesSent;
            }
            catch { }
        }
        return (rx, tx);
    }

    void OnTick()
    {
        var (rx, tx) = ReadTotals();
        var now = DateTime.UtcNow;
        double dt = Math.Max(0.001, (now - lastTime).TotalSeconds);
        // if adapters changed, counters may drop; avoid negative values
        downBps = rx >= lastRx ? (rx - lastRx) / dt : 0;
        upBps = tx >= lastTx ? (tx - lastTx) / dt : 0;
        if (rx < lastRx || tx < lastTx) { startRx = rx; startTx = tx; }
        lastRx = rx; lastTx = tx; lastTime = now;

        tray.Text = Trim($"↓ {Fmt(downBps)}  ↑ {Fmt(upBps)}");
        tip.SetToolTip(this, $"الإجمالي منذ التشغيل:\n↓ {FmtSize(lastRx - startRx)}\n↑ {FmtSize(lastTx - startTx)}");

        // keep above the taskbar
        if (++tick % 3 == 0)
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        Invalidate();
    }

    static string Trim(string s) => s.Length > 63 ? s[..63] : s;

    string Fmt(double bytesPerSec)
    {
        if (useBits)
        {
            double b = bytesPerSec * 8;
            if (b >= 1_000_000) return $"{b / 1_000_000:0.00} Mbps";
            if (b >= 1_000) return $"{b / 1_000:0.0} Kbps";
            return $"{b:0} bps";
        }
        if (bytesPerSec >= 1024 * 1024) return $"{bytesPerSec / 1024 / 1024:0.00} MB/s";
        if (bytesPerSec >= 1024) return $"{bytesPerSec / 1024:0.0} KB/s";
        return $"{bytesPerSec:0} B/s";
    }

    static string FmtSize(long b)
    {
        double v = b;
        if (v >= 1024.0 * 1024 * 1024) return $"{v / 1024 / 1024 / 1024:0.00} GB";
        if (v >= 1024 * 1024) return $"{v / 1024 / 1024:0.0} MB";
        if (v >= 1024) return $"{v / 1024:0} KB";
        return $"{v:0} B";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        using var f = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        using var down = new SolidBrush(Color.FromArgb(80, 220, 120));
        using var up = new SolidBrush(Color.FromArgb(255, 170, 60));
        var fmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
        g.DrawString("↓", f, down, new RectangleF(2, 0, 16, Height / 2f), new StringFormat { LineAlignment = StringAlignment.Center });
        g.DrawString("↑", f, up, new RectangleF(2, Height / 2f, 16, Height / 2f), new StringFormat { LineAlignment = StringAlignment.Center });
        g.DrawString(Fmt(downBps), f, down, new RectangleF(16, 0, Width - 20, Height / 2f), fmt);
        g.DrawString(Fmt(upBps), f, up, new RectangleF(16, Height / 2f, Width - 20, Height / 2f), fmt);
    }

    // ---- dragging ----
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { dragging = true; dragStart = e.Location; }
        base.OnMouseDown(e);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging) Location = new Point(Left + e.X - dragStart.X, Top + e.Y - dragStart.Y);
        base.OnMouseMove(e);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (dragging) { dragging = false; SaveSettings(); }
        base.OnMouseUp(e);
    }
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); } catch { }
        base.OnMouseDoubleClick(e);
    }

    // ---- menu ----
    void BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Opening += (_, _) => RefreshMenu(menu);
        ContextMenuStrip = menu;

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            g.FillEllipse(Brushes.SeaGreen, 2, 2, 28, 28);
            using var p = new Pen(Color.White, 3);
            g.DrawLine(p, 11, 10, 11, 22); g.DrawLine(p, 11, 22, 7, 18); g.DrawLine(p, 11, 22, 15, 18);
            g.DrawLine(p, 21, 22, 21, 10); g.DrawLine(p, 21, 10, 17, 14); g.DrawLine(p, 21, 10, 25, 14);
        }
        tray.Icon = Icon.FromHandle(bmp.GetHicon());
        tray.Text = "NetSpeedBar";
        tray.ContextMenuStrip = menu;
        tray.Visible = true;
    }

    void RefreshMenu(ContextMenuStrip m)
    {
        m.Items.Clear();

        var unit = new ToolStripMenuItem("الوحدة");
        var bytesItem = new ToolStripMenuItem("بايت (KB/s, MB/s)") { Checked = !useBits };
        var bitsItem = new ToolStripMenuItem("بت (Kbps, Mbps)") { Checked = useBits };
        bytesItem.Click += (_, _) => { useBits = false; SaveSettings(); };
        bitsItem.Click += (_, _) => { useBits = true; SaveSettings(); };
        unit.DropDownItems.AddRange(new ToolStripItem[] { bytesItem, bitsItem });
        m.Items.Add(unit);

        var ad = new ToolStripMenuItem("كرت الشبكة");
        var allItem = new ToolStripMenuItem("كل الكروت النشطة") { Checked = adapterId == "" };
        allItem.Click += (_, _) => { adapterId = ""; ResetTotals(); SaveSettings(); };
        ad.DropDownItems.Add(allItem);
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                     n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                     n.NetworkInterfaceType != NetworkInterfaceType.Tunnel))
        {
            var id = n.Id;
            var it = new ToolStripMenuItem(n.Name) { Checked = adapterId == id };
            it.Click += (_, _) => { adapterId = id; ResetTotals(); SaveSettings(); };
            ad.DropDownItems.Add(it);
        }
        m.Items.Add(ad);

        var resetTotals = new ToolStripMenuItem("تصفير الإجمالي");
        resetTotals.Click += (_, _) => ResetTotals();
        m.Items.Add(resetTotals);

        var resetPos = new ToolStripMenuItem("إعادة الموضع إلى شريط المهام");
        resetPos.Click += (_, _) => { PlaceOnTaskbar(); SaveSettings(); };
        m.Items.Add(resetPos);

        var startup = new ToolStripMenuItem("التشغيل مع ويندوز") { Checked = IsStartup() };
        startup.Click += (_, _) => SetStartup(!IsStartup());
        m.Items.Add(startup);

        m.Items.Add(new ToolStripSeparator());
        var exit = new ToolStripMenuItem("خروج");
        exit.Click += (_, _) => { tray.Visible = false; Application.Exit(); };
        m.Items.Add(exit);
    }

    void ResetTotals()
    {
        var (rx, tx) = ReadTotals();
        lastRx = startRx = rx; lastTx = startTx = tx; lastTime = DateTime.UtcNow;
    }

    // ---- startup ----
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static bool IsStartup()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue("NetSpeedBar") != null;
    }
    static void SetStartup(bool on)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (k == null) return;
        if (on) k.SetValue("NetSpeedBar", $"\"{Application.ExecutablePath}\"");
        else k.DeleteValue("NetSpeedBar", false);
    }

    // ---- settings ----
    void LoadSettings()
    {
        try
        {
            if (!File.Exists(CfgFile)) return;
            foreach (var line in File.ReadAllLines(CfgFile))
            {
                var p = line.Split('=', 2);
                if (p.Length != 2) continue;
                switch (p[0])
                {
                    case "x": if (int.TryParse(p[1], out int x)) Left = x; break;
                    case "y": if (int.TryParse(p[1], out int y)) Top = y; break;
                    case "bits": useBits = p[1] == "1"; break;
                    case "adapter": adapterId = p[1]; break;
                }
            }
        }
        catch { }
    }

    void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(cfgDir);
            File.WriteAllLines(CfgFile, new[]
            {
                $"x={Left}", $"y={Top}", $"bits={(useBits ? 1 : 0)}", $"adapter={adapterId}"
            });
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { tray.Visible = false; tray.Dispose(); timer.Dispose(); tip.Dispose(); }
        base.Dispose(disposing);
    }
}
