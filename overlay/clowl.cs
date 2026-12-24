// clowl: an owl icon in the taskbar's hidden icons that opens today's task list, and an
// optional always-on-top desktop owl that mirrors Claude's sessions.
// Each session's clowl mod writes <sessions dir>/<id>.txt, one field per line:
// desktop session id, engine process id, mood, detail, folder, title.
// Click the desktop owl for today's task list (tasks.cs). Press and hold it for a radial menu of
// running sessions; pick one to open it.
//
// Built for low memory: per-pixel-alpha layered windows drawn into one reused DIB each,
// native menus, no JSON library, and the working set trimmed after start-up.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length < 1) return;

        bool created;
        using (var mutex = new Mutex(false, @"Local\Clowl", out created))
        {
            if (!created) return;
            Native.SetProcessDPIAware();
            var owl = new OwlWindow(args[0]);
            owl.FormClosed += (s, e) => Application.ExitThread();
            // Without the form: Run(owl) would show the owl, which is hidden by default.
            Application.Run();
        }
    }
}

sealed class Session
{
    public string HostId, Mood, Detail, Folder, Title;
}

// A layered window's pixels: one top-down 32-bit DIB shared with a GDI+ Bitmap, so a frame
// is drawn and shown with no allocation.
sealed class LayeredCanvas : IDisposable
{
    public readonly Graphics G;
    public readonly int Width, Height;
    readonly IntPtr screenDc, memDc, dib, oldBitmap;
    readonly Bitmap bitmap;

    public LayeredCanvas(int width, int height, float scale)
    {
        Width = width;
        Height = height;
        screenDc = Native.GetDC(IntPtr.Zero);
        memDc = Native.CreateCompatibleDC(screenDc);
        var info = new Native.BITMAPINFO();
        info.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFO));
        info.biWidth = width;
        info.biHeight = -height;
        info.biPlanes = 1;
        info.biBitCount = 32;
        IntPtr bits;
        dib = Native.CreateDIBSection(memDc, ref info, 0, out bits, IntPtr.Zero, 0);
        oldBitmap = Native.SelectObject(memDc, dib);
        bitmap = new Bitmap(width, height, width * 4, PixelFormat.Format32bppPArgb, bits);
        G = Graphics.FromImage(bitmap);
        G.SmoothingMode = SmoothingMode.AntiAlias;
        G.TextRenderingHint = TextRenderingHint.AntiAlias;
        G.ScaleTransform(scale, scale);
    }

    public void Present(IntPtr hwnd, int x, int y)
    {
        G.Flush(FlushIntention.Sync);
        var size = new Native.SIZE { cx = Width, cy = Height };
        var src = new Native.POINT();
        var dst = new Native.POINT { x = x, y = y };
        var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
        Native.UpdateLayeredWindow(hwnd, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
    }

    public void Dispose()
    {
        G.Dispose();
        bitmap.Dispose();
        Native.SelectObject(memDc, oldBitmap);
        Native.DeleteObject(dib);
        Native.DeleteDC(memDc);
        Native.ReleaseDC(IntPtr.Zero, screenDc);
    }
}

static class Look
{
    public static readonly Color Ink = Color.FromArgb(0x0b, 0x1a, 0x33);
    public static readonly Color Eye = Color.FromArgb(0x7f, 0xdb, 0xca);

    public static Color MoodColor(string mood)
    {
        if (mood == "working") return Color.FromArgb(0xff, 0xcb, 0x8b);
        if (mood == "done") return Color.FromArgb(0xad, 0xdb, 0x67);
        return Color.FromArgb(0x8a, 0xa1, 0xb8);
    }

    public static Pen RoundPen(Color color, float width)
    {
        var pen = new Pen(color, width);
        pen.StartCap = LineCap.Round;
        pen.EndCap = LineCap.Round;
        pen.LineJoin = LineJoin.Round;
        return pen;
    }

    public static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
    {
        float d = r * 2;
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

abstract class LayeredForm : Form
{
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected LayeredForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
    }
}

sealed class OwlWindow : LayeredForm
{
    // The drawing is laid out on a 120 x 124 grid, shown at 96 x 100 logical pixels.
    const float GridW = 120f, GridH = 124f, ShownScale = 0.8f;
    const int FrameMs = 50, HoldMs = 350, DragSlop = 5;

    readonly string sessionsDir, posPath, tasksPath, showOwlPath;
    readonly float dpiScale, scale;
    readonly LayeredCanvas canvas;
    readonly Graphics g;
    readonly ToolTip tip = new ToolTip();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly MenuItem showOwlItem = new MenuItem("Show owl on desktop");
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly System.Windows.Forms.Timer holdTimer = new System.Windows.Forms.Timer();
    readonly Stopwatch clock = Stopwatch.StartNew();

    readonly SolidBrush earBrush = new SolidBrush(Color.FromArgb(0x5f, 0x7f, 0xe0));
    readonly SolidBrush wingBrush = new SolidBrush(Color.FromArgb(0x6c, 0x8f, 0xf0));
    readonly SolidBrush bellyBrush = new SolidBrush(Color.FromArgb(0xb4, 0xcc, 0xff));
    readonly SolidBrush inkBrush = new SolidBrush(Look.Ink);
    readonly SolidBrush beakBrush = new SolidBrush(Color.FromArgb(0xff, 0xcb, 0x8b));
    readonly SolidBrush eyeBrush = new SolidBrush(Look.Eye);
    readonly SolidBrush whiteBrush = new SolidBrush(Color.White);
    readonly SolidBrush cheekBrush = new SolidBrush(Color.FromArgb(178, 0xf7, 0x8c, 0x6c));
    readonly SolidBrush shadowBrush = new SolidBrush(Color.FromArgb(89, 0, 0, 0));
    readonly SolidBrush effectBrush = new SolidBrush(Color.Transparent);
    readonly LinearGradientBrush skinBrush;
    readonly GraphicsPath bodyPath, visorPath;
    readonly Pen eyePen = Look.RoundPen(Look.Eye, 3.5f);
    readonly Pen inkPen = Look.RoundPen(Look.Ink, 3f);
    readonly Pen zPen = Look.RoundPen(Color.FromArgb(0xa7, 0xbc, 0xd3), 2f);

    List<Session> sessions = new List<Session>();
    string mood = "idle";
    string tipText = "";
    int frame;

    // Press-and-hold state: where the press began, and the menu it opened.
    Point pressAt;
    bool pressed;
    RadialMenu menu;

    // A plain click toggles the task list, unless it only dismissed the menu.
    bool clickOpensTasks, dismissedMenu;
    TaskList tasks;

    public OwlWindow(string sessionsDir)
    {
        this.sessionsDir = sessionsDir;
        string dir = Path.GetDirectoryName(sessionsDir.TrimEnd('\\', '/'));
        posPath = Path.Combine(dir, "position-px.txt");
        tasksPath = Path.Combine(dir, "tasks.json");
        showOwlPath = Path.Combine(dir, "show-owl");

        using (var probe = CreateGraphics()) dpiScale = probe.DpiX / 96f;
        scale = dpiScale * ShownScale;
        canvas = new LayeredCanvas((int)Math.Ceiling(GridW * scale), (int)Math.Ceiling(GridH * scale), scale);
        g = canvas.G;
        Size = new Size(canvas.Width, canvas.Height);
        Text = "clowl";

        skinBrush = new LinearGradientBrush(new PointF(0, 20), new PointF(0, 108),
            Color.FromArgb(0x9d, 0xbc, 0xff), Color.FromArgb(0x6c, 0x8f, 0xf0));
        bodyPath = Look.RoundRect(22, 20, 76, 88, 36);
        visorPath = Look.RoundRect(30, 34, 60, 36, 17);

        var context = new ContextMenu();
        context.MenuItems.Add("Move to corner", (s, e) => { MoveToCorner(); SavePosition(); });
        context.MenuItems.Add("Hide owl", (s, e) => ShowOwl(false));
        ContextMenu = context;

        PlaceWindow();
        ReadSessions();

        timer.Interval = FrameMs;
        timer.Tick += (s, e) => Tick();
        holdTimer.Interval = HoldMs;
        holdTimer.Tick += (s, e) => { holdTimer.Stop(); OpenMenu(); };

        AddTrayIcon();
        ShowOwl(File.Exists(showOwlPath));
    }

    void AddTrayIcon()
    {
        using (var stream = typeof(OwlWindow).Assembly.GetManifestResourceStream("hoot.ico"))
            tray.Icon = new Icon(stream, SystemInformation.SmallIconSize);
        tray.Text = "clowl: today's tasks";
        tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleTasks(TrayCorner()); };

        var trayMenu = new ContextMenu();
        trayMenu.MenuItems.Add("Today's tasks", (s, e) => ToggleTasks(TrayCorner()));
        trayMenu.MenuItems.Add(showOwlItem);
        trayMenu.MenuItems.Add("Exit", (s, e) => Close());
        showOwlItem.Click += (s, e) => ShowOwl(!Visible);
        tray.ContextMenu = trayMenu;
        tray.Visible = true;
    }

    static Rectangle TrayCorner()
    {
        var area = Screen.FromPoint(Control.MousePosition).WorkingArea;
        return new Rectangle(area.Right - 1, area.Bottom - 1, 1, 1);
    }

    // The file "show-owl" remembers the choice between starts.
    void ShowOwl(bool show)
    {
        showOwlItem.Checked = show;
        try
        {
            if (show) File.WriteAllText(showOwlPath, "");
            else File.Delete(showOwlPath);
        }
        catch { }

        if (show)
        {
            Show();
            ReadSessions();
            Tick();
            timer.Start();
        }
        else
        {
            timer.Stop();
            CloseMenu();
            Hide();
        }
        // Start-up touches far more pages than the loop needs; give them back.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
    }

    protected override void WndProc(ref Message m)
    {
        // Comes before the click takes focus from the menu, which closes it.
        if (m.Msg == Native.WM_MOUSEACTIVATE) dismissedMenu = menu != null;
        base.WndProc(ref m);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        // The second press of a double click must not close the list again.
        clickOpensTasks = !dismissedMenu && menu == null && e.Clicks == 1;
        dismissedMenu = false;
        if (e.Button != MouseButtons.Left) return;
        CloseMenu();
        pressed = true;
        pressAt = Control.MousePosition;
        Capture = true;
        holdTimer.Start();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!pressed) return;
        var at = Control.MousePosition;
        if (menu != null)
        {
            menu.HoverAt(at);
            return;
        }
        if (Math.Abs(at.X - pressAt.X) > DragSlop || Math.Abs(at.Y - pressAt.Y) > DragSlop)
        {
            // Moved before the hold finished: it is a drag, as before.
            holdTimer.Stop();
            pressed = false;
            Capture = false;
            Native.ReleaseCapture();
            Native.SendMessage(Handle, Native.WM_NCLBUTTONDOWN, (IntPtr)Native.HTCAPTION, IntPtr.Zero);
            SavePosition();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !pressed) return;
        holdTimer.Stop();
        pressed = false;
        Capture = false;
        if (menu != null)
        {
            // Let go without choosing: the menu stays open for a click.
            if (!menu.ReleaseAt(Control.MousePosition)) menu.WaitForClick();
        }
        else if (clickOpensTasks) ToggleTasks(Bounds);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Stop();
        CloseMenu();
        if (tasks != null) tasks.Close();
        tray.Dispose();
        canvas.Dispose();
        base.OnFormClosed(e);
    }

    void ToggleTasks(Rectangle beside)
    {
        if (tasks != null)
        {
            tasks.Close();
            return;
        }
        tasks = new TaskList(tasksPath, beside, dpiScale);
        tasks.FormClosed += (s, e) =>
        {
            tasks = null;
            GC.Collect();
            Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
        };
        tasks.Show();
        tasks.Activate();
    }

    void OpenMenu()
    {
        clickOpensTasks = false;
        ReadSessions();
        var center = new Point(Left + (int)(60 * scale), Top + (int)(62 * scale));
        menu = new RadialMenu(sessions, center, dpiScale);
        menu.FormClosed += (s, e) =>
        {
            menu = null;
            // The menu's fonts and bitmap are gone; hand their pages back too.
            Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
        };
        menu.Show();
        menu.HoverAt(Control.MousePosition);
    }

    void CloseMenu()
    {
        if (menu != null) menu.Close();
    }

    void PlaceWindow()
    {
        MoveToCorner();
        try
        {
            var parts = File.ReadAllText(posPath).Split(',');
            var spot = new Point(int.Parse(parts[0]), int.Parse(parts[1]));
            // Ignore a saved spot that is off every screen now (a monitor was unplugged).
            if (SystemInformation.VirtualScreen.Contains(new Rectangle(spot, new Size(40, 40))))
                Location = spot;
        }
        catch { }
    }

    void MoveToCorner()
    {
        var area = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(area.Right - canvas.Width - 24, area.Bottom - canvas.Height - 24);
    }

    void SavePosition()
    {
        try { File.WriteAllText(posPath, Left + "," + Top); } catch { }
    }

    // Reads every session's file, drops those whose engine has exited, and sets the owl's
    // mood from all of them: working if any works, else done if any just finished.
    void ReadSessions()
    {
        var found = new List<Session>();
        string[] files;
        try { files = Directory.GetFiles(sessionsDir, "*.txt"); }
        catch { files = new string[0]; }

        foreach (var path in files)
        {
            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch { continue; }
            int pid;
            if (lines.Length < 5 || !int.TryParse(lines[1], out pid) || !Native.IsAlive(pid))
            {
                try { File.Delete(path); } catch { }
                continue;
            }
            found.Add(new Session
            {
                HostId = lines[0], Mood = lines[2], Detail = lines[3], Folder = lines[4],
                Title = lines.Length > 5 ? lines[5] : "",
            });
        }

        // Busy sessions first: they are the ones most worth jumping to.
        found.Sort((a, b) => Rank(a.Mood).CompareTo(Rank(b.Mood)));
        sessions = found;

        int working = found.FindAll(s => s.Mood == "working").Count;
        mood = working > 0 ? "working" : found.Exists(s => s.Mood == "done") ? "done" : "idle";

        string text = found.Count == 0 ? "Claude: no running sessions"
            : "Claude: " + found.Count + (found.Count == 1 ? " session" : " sessions")
              + (working > 0 ? ", " + working + " working" : "") + "\nClick for today's tasks, hold to pick a session";
        if (text != tipText)
        {
            tipText = text;
            tip.SetToolTip(this, text);
        }
    }

    static int Rank(string mood)
    {
        return mood == "working" ? 0 : mood == "done" ? 1 : 2;
    }

    void Tick()
    {
        if (++frame % 10 == 0) ReadSessions();

        double t = clock.Elapsed.TotalSeconds;
        g.Clear(Color.Transparent);
        g.FillEllipse(shadowBrush, 34, 114, 52, 8);

        float bob;
        if (mood == "working") bob = (float)(-3 * Wave(t, 0.9));
        else if (mood == "done")
        {
            double p = (t % 1.6) / 1.6;
            bob = p < 0.4 ? (float)(-7 * Math.Sin(Math.PI * p / 0.4)) : 0f;
        }
        else bob = (float)(2 * Wave(t, 4.0));

        g.TranslateTransform(0, bob);
        DrawBody();
        if (mood == "working") DrawWorkingFace(t);
        else if (mood == "done") DrawDoneFace();
        else DrawIdleFace();
        g.TranslateTransform(0, -bob);

        if (mood == "done")
        {
            DrawSpark(t, 104, 22, 8, Color.FromArgb(0xad, 0xdb, 0x67));
            DrawSpark(t + 0.8, 12, 29.5f, 5.5f, Color.FromArgb(0xff, 0xcb, 0x8b));
        }
        else if (mood == "idle")
        {
            DrawZ(t, 98, 16, 8, 2f);
            DrawZ(t + 1.5, 106, 4, 6, 1.6f);
        }

        canvas.Present(Handle, Left, Top);
    }

    void DrawBody()
    {
        g.FillPolygon(earBrush, new[] { new PointF(32, 34), new PointF(36, 8), new PointF(52, 28) });
        g.FillPolygon(earBrush, new[] { new PointF(88, 34), new PointF(84, 8), new PointF(68, 28) });
        g.FillEllipse(wingBrush, 13, 55, 18, 38);
        g.FillEllipse(wingBrush, 89, 55, 18, 38);
        g.FillPath(skinBrush, bodyPath);
        g.FillEllipse(bellyBrush, 38, 69, 44, 34);
        g.FillPath(inkBrush, visorPath);
        g.FillPolygon(beakBrush, new[] { new PointF(55, 72), new PointF(65, 72), new PointF(60, 79) });
        g.FillEllipse(beakBrush, 41, 105.5f, 14, 7);
        g.FillEllipse(beakBrush, 65, 105.5f, 14, 7);
    }

    void DrawIdleFace()
    {
        // Closed eyes: the SVG's quadratic curves, as the matching cubic Béziers.
        g.DrawBezier(eyePen, 40, 52, 44, 56, 48, 56, 52, 52);
        g.DrawBezier(eyePen, 68, 52, 72, 56, 76, 56, 80, 52);
    }

    void DrawWorkingFace(double t)
    {
        double p = (t % 3.2) / 3.2;
        float look = (float)(p < 0.25 ? -4 * p / 0.25 : p < 0.6 ? -4 + 8 * (p - 0.25) / 0.35 : 4 - 4 * (p - 0.6) / 0.4);
        double b = (t % 3.6) / 3.6;
        float open = (float)(b < 0.92 ? 1 : b < 0.95 ? 1 - 0.9 * (b - 0.92) / 0.03 : 0.1 + 0.9 * (b - 0.95) / 0.05);

        // A blink squashes the eyes toward their middle line (y = 52).
        g.FillEllipse(eyeBrush, 39 + look, 52 - 7 * open, 14, 14 * open);
        g.FillEllipse(eyeBrush, 67 + look, 52 - 7 * open, 14, 14 * open);
        float glintY = 52 - 2 * open - 2.2f * open;
        g.FillEllipse(whiteBrush, 45.8f + look, glintY, 4.4f, 4.4f * open);
        g.FillEllipse(whiteBrush, 73.8f + look, glintY, 4.4f, 4.4f * open);

        g.DrawLines(inkPen, new[] { new PointF(50, 81), new PointF(56, 85), new PointF(50, 89) });
        if (t % 1.0 < 0.5) g.DrawLine(inkPen, 59, 90, 69, 90);
    }

    void DrawDoneFace()
    {
        g.DrawLines(eyePen, new[] { new PointF(40, 56), new PointF(46, 48), new PointF(52, 56) });
        g.DrawLines(eyePen, new[] { new PointF(68, 56), new PointF(74, 48), new PointF(80, 56) });
        g.FillEllipse(cheekBrush, 34, 62, 8, 4);
        g.FillEllipse(cheekBrush, 78, 62, 8, 4);
    }

    void DrawZ(double t, float x, float y, float size, float thickness)
    {
        double p = (t % 3.0) / 3.0;
        double alpha = p < 0.3 ? 0.9 * p / 0.3 : 0.9 * (1 - (p - 0.3) / 0.7);
        float dx = (float)(6 * p), dy = (float)(6 - 14 * p);
        zPen.Width = thickness;
        zPen.Color = Color.FromArgb((int)(alpha * 255), 0xa7, 0xbc, 0xd3);
        g.DrawLines(zPen, new[] {
            new PointF(x + dx, y + dy), new PointF(x + size + dx, y + dy),
            new PointF(x + dx, y + size + dy), new PointF(x + size + dx, y + size + dy) });
    }

    void DrawSpark(double t, float cx, float cy, float r, Color color)
    {
        double v = Math.Sin(Math.PI * ((t % 1.6) / 1.6));
        float s = (float)(0.6 + 0.4 * v) * r, k = s * 0.25f;
        effectBrush.Color = Color.FromArgb((int)((0.2 + 0.8 * v) * 255), color);
        g.FillPolygon(effectBrush, new[] {
            new PointF(cx, cy - s), new PointF(cx + k, cy - k), new PointF(cx + s, cy), new PointF(cx + k, cy + k),
            new PointF(cx, cy + s), new PointF(cx - k, cy + k), new PointF(cx - s, cy), new PointF(cx - k, cy - k) });
    }

    static double Wave(double t, double period)
    {
        return (1 - Math.Cos(2 * Math.PI * ((t % period) / period))) / 2;
    }
}

// The ring of sessions around the owl. Made when a hold opens it and disposed when it closes,
// so it costs nothing while hidden.
sealed class RadialMenu : LayeredForm
{
    // Logical pixels: bubbles sit on a ring this far from the owl's centre.
    const float Ring = 118, BubbleW = 132, BubbleH = 42, Hole = 44, Edge = 8;
    const int MaxSessions = 7;
    const string NewSessionUrl = "claude://code/new";

    sealed class Item
    {
        public string Title, Sub, Url;
        public Color Dot;
        public PointF Center;
        public double Angle;
    }

    readonly List<Item> items = new List<Item>();
    readonly LayeredCanvas canvas;
    readonly float scale, half;
    readonly PointF owl; // the owl's centre in this window's logical pixels
    int hovered = -1;
    bool waitingForClick;

    public RadialMenu(List<Session> sessions, Point owlCenter, float dpiScale)
    {
        scale = dpiScale;
        half = Ring + BubbleW / 2 + Edge;
        int side = (int)Math.Ceiling(half * 2 * scale);
        canvas = new LayeredCanvas(side, side, scale);
        Size = new Size(side, side);
        KeyPreview = true;

        // Keep the whole ring on the owl's screen; the owl then sits off centre in it.
        var area = Screen.FromPoint(owlCenter).WorkingArea;
        int x = Math.Max(area.Left, Math.Min(owlCenter.X - side / 2, area.Right - side));
        int y = Math.Max(area.Top, Math.Min(owlCenter.Y - side / 2, area.Bottom - side));
        Location = new Point(x, y);
        owl = new PointF((owlCenter.X - x) / scale, (owlCenter.Y - y) / scale);

        int count = Math.Min(sessions.Count, MaxSessions);
        for (int i = 0; i < count; i++)
        {
            var s = sessions[i];
            string title = s.Title.Length > 0 ? s.Title : s.Folder;
            string sub = s.Detail.Length > 0 ? s.Folder + " · " + s.Mood + ", " + s.Detail : s.Folder + " · " + s.Mood;
            string url = s.HostId.StartsWith("local_") ? "claude://code/continue?session=" + Uri.EscapeDataString(s.HostId) : null;
            items.Add(new Item { Title = title, Sub = sub, Url = url, Dot = Look.MoodColor(s.Mood) });
        }
        items.Add(new Item { Title = "+ New session", Sub = "Claude Code", Url = NewSessionUrl, Dot = Look.Eye });

        // Spread the bubbles evenly, the first straight above the owl, and pull each one in
        // so it stays inside the window when the owl sits near a screen edge.
        for (int i = 0; i < items.Count; i++)
        {
            double angle = -Math.PI / 2 + i * 2 * Math.PI / items.Count;
            float cx = owl.X + (float)(Ring * Math.Cos(angle));
            float cy = owl.Y + (float)(Ring * Math.Sin(angle));
            float edge = half * 2 - Edge;
            cx = Math.Max(Edge + BubbleW / 2, Math.Min(cx, edge - BubbleW / 2));
            cy = Math.Max(Edge + BubbleH / 2, Math.Min(cy, edge - BubbleH / 2));
            items[i].Center = new PointF(cx, cy);
            items[i].Angle = Math.Atan2(cy - owl.Y, cx - owl.X);
        }
    }

    // Shown under the pointer while the button is still held, so it must not take focus.
    protected override bool ShowWithoutActivation { get { return true; } }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Draw();
    }

    public void HoverAt(Point screen)
    {
        float dx = (screen.X - Left) / scale - owl.X, dy = (screen.Y - Top) / scale - owl.Y;
        int next = -1;
        if (dx * dx + dy * dy > Hole * Hole)
        {
            // Pick the bubble whose direction is closest to the pointer's.
            double angle = Math.Atan2(dy, dx), best = double.MaxValue;
            for (int i = 0; i < items.Count; i++)
            {
                double gap = Math.Abs(Math.IEEERemainder(angle - items[i].Angle, 2 * Math.PI));
                if (gap < best) { best = gap; next = i; }
            }
        }
        if (next != hovered)
        {
            hovered = next;
            Draw();
        }
    }

    // Returns false when nothing was chosen.
    public bool ReleaseAt(Point screen)
    {
        HoverAt(screen);
        if (hovered < 0) return false;
        Choose(items[hovered]);
        return true;
    }

    public void WaitForClick()
    {
        waitingForClick = true;
        Activate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (waitingForClick) HoverAt(Control.MousePosition);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!waitingForClick || e.Button != MouseButtons.Left) return;
        HoverAt(Control.MousePosition);
        if (hovered >= 0) Choose(items[hovered]);
        else Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) Close();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (waitingForClick) Close();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        canvas.Dispose();
        base.OnFormClosed(e);
    }

    void Choose(Item item)
    {
        if (item.Url != null)
        {
            try { Process.Start(new ProcessStartInfo(item.Url) { UseShellExecute = true }); } catch { }
        }
        Close();
    }

    void Draw()
    {
        var g = canvas.G;
        g.Clear(Color.Transparent);

        // A dim ring behind the bubbles, open in the middle so the owl shows through. The ring
        // also catches clicks, since a layered window ignores the mouse where it is clear.
        float outer = Ring + BubbleH;
        using (var ring = new GraphicsPath())
        using (var shade = new SolidBrush(Color.FromArgb(150, 0x00, 0x0d, 0x1a)))
        {
            ring.FillMode = FillMode.Alternate;
            ring.AddEllipse(owl.X - outer, owl.Y - outer, outer * 2, outer * 2);
            ring.AddEllipse(owl.X - Hole, owl.Y - Hole, Hole * 2, Hole * 2);
            g.FillPath(shade, ring);
        }

        using (var titleFont = new Font("Segoe UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var subFont = new Font("Segoe UI", 10f, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var fit = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter })
        using (var titleBrush = new SolidBrush(Color.FromArgb(0xd6, 0xde, 0xeb)))
        using (var subBrush = new SolidBrush(Color.FromArgb(0xa7, 0xbc, 0xd3)))
        {
            if (hovered >= 0)
            {
                using (var pointer = Look.RoundPen(Color.FromArgb(160, Look.Eye), 2f))
                    g.DrawLine(pointer, owl, items[hovered].Center);
            }

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                bool isHot = i == hovered;
                float x = item.Center.X - BubbleW / 2, y = item.Center.Y - BubbleH / 2;
                using (var bubble = Look.RoundRect(x, y, BubbleW, BubbleH, 12))
                using (var fill = new SolidBrush(isHot ? Color.FromArgb(0x1d, 0x3b, 0x53) : Color.FromArgb(235, 0x06, 0x1f, 0x36)))
                using (var edge = new Pen(isHot ? Look.Eye : Color.FromArgb(0x2a, 0x4a, 0x6a), isHot ? 2f : 1f))
                using (var dot = new SolidBrush(item.Dot))
                {
                    g.FillPath(fill, bubble);
                    g.DrawPath(edge, bubble);
                    g.FillEllipse(dot, x + 10, y + 11, 8, 8);
                    g.DrawString(item.Title, titleFont, titleBrush, new RectangleF(x + 22, y + 5, BubbleW - 30, 17), fit);
                    g.DrawString(item.Sub, subFont, subBrush, new RectangleF(x + 22, y + 22, BubbleW - 30, 15), fit);
                }
            }
        }

        canvas.Present(Handle, Left, Top);
    }
}

static class Native
{
    public const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, ULW_ALPHA = 2;
    public const int CS_DROPSHADOW = 0x20000;
    public const int WM_MOUSEACTIVATE = 0x21, WM_NCHITTEST = 0x84, WM_NCLBUTTONDOWN = 0xA1;
    public const int HTCLIENT = 1, HTCAPTION = 2, HTLEFT = 10, HTTOP = 12, HTBOTTOM = 15;
    const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, STILL_ACTIVE = 259;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFO
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        public int bmiColors;
    }

    // Cheaper than Process.GetProcessById, which builds a whole Process object per call.
    public static bool IsAlive(int pid)
    {
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return false;
        int code;
        bool ok = GetExitCodeProcess(handle, out code);
        CloseHandle(handle);
        return ok && code == STILL_ACTIVE;
    }

    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] public static extern bool ReleaseCapture();
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] public static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process, out int code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
}
