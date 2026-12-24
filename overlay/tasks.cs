// The task list a click on the owl or its hidden icon opens: today's Claude sessions, grouped by what they need, and
// the tasks the user typed in. It only reads Claude's own files; its size, the on-top switch, the
// ticks and the typed tasks are kept in tasks.json.
//
// Made on open and disposed on close, so it costs nothing while hidden. The whole list is drawn
// on one window; the only child control is the box a task is typed in, while it is open.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

sealed class TaskSession
{
    public DateTime Stamp;
    public string Id = "", Key = "", Label = "", Title = "", Category, Detail, Live;
    public long Last;
    public bool Archived;
}

// A task typed in by the user. It stays until it is ticked off, and then for the rest of that day.
sealed class OwnTask
{
    public long Created, Done; // Unix milliseconds; Done is 0 until ticked off
    public string Title = "";
}

enum TaskGroup { ToDo, NeedsYou, Working, Ready, Done }

// One line of work: a ticket with all its sessions, a single session without a ticket, or a typed task.
sealed class TaskCard
{
    public string Key, Id, Title, Detail;
    public TaskGroup Group;
    public int Count;
    public long Last;
    public bool Archived;
    public OwnTask Own;

    public bool CanTick { get { return Group != TaskGroup.Working && !Archived; } }
}

// Walks JSON straight from the file's bytes, so big files are never turned into objects.
sealed class Json
{
    readonly byte[] buffer;
    readonly int length;
    int pos;

    // The buffer is the caller's, and is reused and grown from file to file.
    public Json(string path, ref byte[] buffer)
    {
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
        {
            int size = (int)file.Length, got;
            if (buffer.Length < size) buffer = new byte[size];
            while (length < size && (got = file.Read(buffer, length, size - length)) > 0) length += got;
        }
        this.buffer = buffer;
        if (length > 2 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) pos = 3;
    }

    // The whole file must be one complete object; a file caught mid-write throws.
    public void Root(Action<string> field)
    {
        Object(field);
        while (pos < length)
        {
            if (buffer[pos++] > ' ') throw Bad();
        }
    }

    // Calls field for each name; field must read or skip the value.
    public void Object(Action<string> field)
    {
        if (Peek() != '{')
        {
            Skip();
            return;
        }
        pos++;
        if (TryEnd('}')) return;
        do
        {
            string name = Text(true);
            Expect(':');
            field(name);
        }
        while (More('}'));
    }

    public string String() { return Value(true) as string; }
    public double Number() { return (Value(true) as double?) ?? 0; }
    public bool Bool() { return (Value(true) as bool?) ?? false; }
    public void Skip() { Value(false); }

    // Returns a string, double or bool; null for null, objects and lists.
    object Value(bool keep)
    {
        byte c = Peek();
        if (c == '"') return Text(keep);
        if (c == '{' || c == '[')
        {
            char end = c == '{' ? '}' : ']';
            pos++;
            if (TryEnd(end)) return null;
            do
            {
                if (c == '{')
                {
                    Text(false);
                    Expect(':');
                }
                Value(false);
            }
            while (More(end));
            return null;
        }

        int start = pos;
        while (pos < length && buffer[pos] > ' ' && buffer[pos] != ',' && buffer[pos] != '}' && buffer[pos] != ']') pos++;
        if (!keep) return null;
        string word = Encoding.ASCII.GetString(buffer, start, pos - start);
        if (word == "true") return true;
        if (word == "false") return false;
        if (word == "null") return null;
        return double.Parse(word, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    string Text(bool keep)
    {
        Expect('"');
        int start = pos;
        bool escaped = false;
        while (true)
        {
            if (pos >= length) throw Bad();
            if (buffer[pos] == '"') break;
            if (buffer[pos] == '\\')
            {
                escaped = true;
                pos++;
            }
            pos++;
        }
        int end = pos++;
        if (!keep) return null;
        string raw = Encoding.UTF8.GetString(buffer, start, end - start);
        if (!escaped) return raw;

        var text = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\')
            {
                text.Append(raw[i]);
                continue;
            }
            char c = raw[++i];
            if (c == 'u')
            {
                text.Append((char)int.Parse(raw.Substring(i + 1, 4), NumberStyles.HexNumber));
                i += 4;
            }
            else text.Append(c == 'n' ? '\n' : c == 't' ? '\t' : c == 'r' ? '\r' : c == 'b' ? '\b' : c == 'f' ? '\f' : c);
        }
        return text.ToString();
    }

    byte Peek()
    {
        while (pos < length && buffer[pos] <= ' ') pos++;
        if (pos >= length) throw Bad();
        return buffer[pos];
    }

    void Expect(char c)
    {
        if (Peek() != c) throw Bad();
        pos++;
    }

    bool TryEnd(char end)
    {
        if (Peek() != end) return false;
        pos++;
        return true;
    }

    // After a value: true past a comma, false past the closing bracket.
    bool More(char end)
    {
        if (TryEnd(',')) return true;
        Expect(end);
        return false;
    }

    static Exception Bad() { return new FormatException("unreadable JSON"); }
}

// Reads the desktop app's session files and turns today's into cards.
sealed class TaskData
{
    static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Card key to the time it was ticked off, in Unix milliseconds.
    public readonly Dictionary<string, long> Ticks = new Dictionary<string, long>();

    public readonly List<OwnTask> Own = new List<OwnTask>();

    readonly Dictionary<string, TaskSession> cache = new Dictionary<string, TaskSession>();
    List<TaskSession> sessions = new List<TaskSession>();
    DateTime cacheDay;
    byte[] buffer = new byte[0];

    public static long Ms(DateTime time) { return (long)(time.ToUniversalTime() - Epoch).TotalMilliseconds; }

    public Json Open(string path) { return new Json(path, ref buffer); }

    public void Refresh()
    {
        var live = LiveStatus();
        DateTime midnight = DateTime.Today.ToUniversalTime();
        if (cacheDay != DateTime.Today)
        {
            cache.Clear();
            cacheDay = DateTime.Today;
        }

        var roots = new List<string>(Folders(Variable("LOCALAPPDATA") + @"\Claude-Data"));
        roots.Add(Variable("APPDATA") + @"\Claude");

        var found = new List<TaskSession>();
        int files = 0;
        foreach (var root in roots)
        foreach (var account in Folders(root + @"\claude-code-sessions"))
        foreach (var folder in Folders(account))
        foreach (var file in Files(folder, "local_*.json"))
        {
            files++;
            string status;
            live.TryGetValue(Path.GetFileNameWithoutExtension(file.Name), out status);
            // A file not written today can't hold activity from today, so it is never opened.
            if (file.LastWriteTimeUtc < midnight && status != "busy") continue;

            TaskSession session;
            cache.TryGetValue(file.FullName, out session);
            if (session == null || session.Stamp != file.LastWriteTimeUtc)
            {
                // A file caught mid-write fails to parse: keep the last good copy, retry next time.
                try { cache[file.FullName] = session = Read(file); }
                catch { if (session == null) continue; }
            }
            live.TryGetValue(session.Id, out session.Live);
            found.Add(session);
        }
        if (files == 0) throw new IOException("Claude session files not found");
        sessions = found;
    }

    public List<TaskCard> Cards()
    {
        long midnight = Ms(DateTime.Today);
        var byKey = new Dictionary<string, List<TaskSession>>();
        foreach (var s in sessions)
        {
            if (s.Last < midnight && s.Live != "busy") continue;
            List<TaskSession> same;
            if (!byKey.TryGetValue(s.Key, out same)) byKey[s.Key] = same = new List<TaskSession>();
            same.Add(s);
        }

        var cards = new List<TaskCard>();
        foreach (var pair in byKey)
        {
            TaskSession newest = null, busy = null;
            foreach (var s in pair.Value)
            {
                if (newest == null || s.Last > newest.Last) newest = s;
                if (s.Live == "busy" && (busy == null || s.Last > busy.Last)) busy = s;
            }
            var show = busy ?? newest;
            long tick;
            // New activity after a tick brings the card back.
            bool ticked = Ticks.TryGetValue(pair.Key, out tick) && tick >= newest.Last;
            cards.Add(new TaskCard
            {
                Key = pair.Key, Id = show.Id, Title = (show.Label + "  " + show.Title).Trim(), Detail = show.Detail ?? "",
                Group = busy != null ? TaskGroup.Working
                    : ticked || show.Archived ? TaskGroup.Done
                    : show.Live == "waiting" || show.Category == "blocked" ? TaskGroup.NeedsYou : TaskGroup.Ready,
                Count = pair.Value.Count, Last = show.Last, Archived = show.Archived,
            });
        }
        foreach (var own in Own)
        {
            if (own.Done > 0 && own.Done < midnight) continue;
            cards.Add(new TaskCard
            {
                Key = "own_" + own.Created, Id = "", Title = own.Title, Detail = "",
                Group = own.Done > 0 ? TaskGroup.Done : TaskGroup.ToDo,
                Count = 1, Last = own.Created, Own = own,
            });
        }
        cards.Sort((a, b) =>
        {
            int order = a.Group.CompareTo(b.Group);
            if (order == 0) order = b.Last.CompareTo(a.Last);
            return order != 0 ? order : string.CompareOrdinal(a.Key, b.Key);
        });
        return cards;
    }

    // Desktop session id to "busy", "waiting" or "idle", for every engine still running.
    Dictionary<string, string> LiveStatus()
    {
        var live = new Dictionary<string, string>();
        foreach (var file in Files(Variable("USERPROFILE") + @"\.claude\sessions", "*.json"))
        {
            string host = null, status = null;
            int pid = 0;
            try
            {
                var json = Open(file.FullName);
                json.Root(name =>
                {
                    if (name == "hostSessionId") host = json.String();
                    else if (name == "status") status = json.String();
                    else if (name == "pid") pid = (int)json.Number();
                    else json.Skip();
                });
            }
            catch { continue; }
            if (!string.IsNullOrEmpty(host) && Native.IsAlive(pid)) live[host] = status;
        }
        return live;
    }

    TaskSession Read(FileInfo file)
    {
        var session = new TaskSession { Stamp = file.LastWriteTimeUtc };
        var json = Open(file.FullName);
        json.Root(name =>
        {
            if (name == "sessionId") session.Id = json.String() ?? "";
            else if (name == "title") session.Title = json.String() ?? "";
            else if (name == "lastActivityAt") session.Last = (long)json.Number();
            else if (name == "isArchived") session.Archived = json.Bool();
            else if (name == "postTurnSummary")
            {
                json.Object(inner =>
                {
                    if (inner == "status_category") session.Category = json.String();
                    else if (inner == "status_detail") session.Detail = json.String();
                    else json.Skip();
                });
            }
            else json.Skip();
        });

        session.Key = session.Id;
        session.Title = WithoutDate(session.Title);
        int end;
        string ticket = Ticket(session.Title, out end);
        if (ticket != null)
        {
            session.Key = ticket;
            session.Label = char.IsDigit(ticket[0]) ? "#" + ticket : ticket;
            session.Title = session.Title.Substring(end);
        }
        return session;
    }

    // Drops a trailing " D-M-YY".
    static string WithoutDate(string title)
    {
        int i = title.Length;
        int[] least = { 2, 1, 1 };
        for (int part = 0; part < 3; part++)
        {
            int digits = 0;
            while (digits < 2 && i > 0 && IsDigit(title[i - 1])) { i--; digits++; }
            if (digits < least[part]) return title;
            if (part < 2 && (i == 0 || title[--i] != '-')) return title;
        }
        string rest = title.Substring(0, i).TrimEnd();
        return rest.Length == i ? title : rest;
    }

    // A ticket number at the start: 27082, #27082, z8 + 8 characters, or PAT-1234.
    static string Ticket(string title, out int end)
    {
        int i = 0;
        end = 0;
        while (i < title.Length && char.IsWhiteSpace(title[i])) i++;
        if (i < title.Length && title[i] == '#') i++;
        int start = i;
        while (i < title.Length && IsDigit(title[i])) i++;
        if (i - start != 5)
        {
            i = start;
            if (string.CompareOrdinal(title, i, "z8", 0, 2) == 0)
            {
                while (i < title.Length && i < start + 10 && (IsDigit(title[i]) || (title[i] >= 'a' && title[i] <= 'z'))) i++;
                if (i != start + 10) return null;
            }
            else
            {
                while (i < title.Length && title[i] >= 'A' && title[i] <= 'Z') i++;
                if (i - start < 2 || i >= title.Length || title[i] != '-') return null;
                int digits = ++i;
                while (i < title.Length && IsDigit(title[i])) i++;
                if (i == digits) return null;
            }
        }
        if (i < title.Length && (char.IsLetterOrDigit(title[i]) || title[i] == '_')) return null;
        string ticket = title.Substring(start, i - start);
        while (i < title.Length && (char.IsWhiteSpace(title[i]) || title[i] == ':' || title[i] == '-')) i++;
        end = i;
        return ticket;
    }

    static bool IsDigit(char c) { return c >= '0' && c <= '9'; }

    static string Variable(string name) { return Environment.GetEnvironmentVariable(name) ?? ""; }

    static string[] Folders(string path)
    {
        try { return Directory.GetDirectories(path); }
        catch { return new string[0]; }
    }

    static FileInfo[] Files(string path, string pattern)
    {
        try { return new DirectoryInfo(path).GetFiles(pattern); }
        catch { return new FileInfo[0]; }
    }
}

sealed class TaskList : Form
{
    // Logical pixels.
    const int DefaultW = 340, DefaultH = 560, MinW = 260, MinH = 200, OwlGap = 8;
    const int HeaderH = 36, ListTop = 79, FooterH = 27, ResizeEdge = 6, Margins = 12, Button = 28, InputH = 32, WheelStep = 48;
    const int RefreshMs = 5000;

    const TextFormatFlags Plain = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
    const TextFormatFlags Wrapped = Plain | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;
    const TextFormatFlags OneLine = Plain | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
    const TextFormatFlags Centred = Plain | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter;

    // The Night Owl Dark theme's colours, as in hooks/register.tsx.
    static readonly Color HeaderBack = Color.FromArgb(0x00, 0x0d, 0x1a);
    static readonly Color Back = Color.FromArgb(0x02, 0x16, 0x28);
    static readonly Color CardBack = Color.FromArgb(0x06, 0x1f, 0x36);
    static readonly Color Primary = Color.FromArgb(0xd6, 0xde, 0xeb);
    static readonly Color Secondary = Color.FromArgb(0xa7, 0xbc, 0xd3);
    static readonly Color Muted = Color.FromArgb(0x8a, 0xa1, 0xb8);
    static readonly Color Accent = Color.FromArgb(0x82, 0xaa, 0xff);
    static readonly Color Success = Color.FromArgb(0xad, 0xdb, 0x67);
    static readonly Color Warning = Color.FromArgb(0xff, 0xcb, 0x8b);
    static readonly Color Purple = Color.FromArgb(0xc7, 0x92, 0xea);
    static readonly Color Line = Color.FromArgb(0x1a, 0xe6, 0xea, 0xf3);
    static readonly Color Thumb = Color.FromArgb(0x40, 0xe6, 0xea, 0xf3);
    static readonly Color HotBack = Color.FromArgb(0x40, 0x80, 0x80, 0x80);

    static readonly string[] GroupNames = { "TO DO", "NEEDS YOU", "WORKING NOW", "READY TO CHECK", "DONE TODAY" };
    static readonly Color[] GroupColors = { Purple, Warning, Success, Accent, Muted };

    enum Part { None, Add, Pin, Close, Card, Tick }

    // A group heading (no card) or a card, placed in the scrolled list's own pixels.
    sealed class Row
    {
        public TaskCard Card;
        public string Text;
        public Color Color;
        public Rectangle Bounds, Tick;
        public int TextW, TitleH, DetailH;
    }

    readonly string settingsPath;
    readonly float scale;
    readonly TaskData data = new TaskData();
    readonly List<Row> rows = new List<Row>();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly ToolTip tip = new ToolTip();
    readonly Font titleFont, summaryFont, groupFont, textFont, smallFont, closeFont, tickFont;

    Rectangle addBox, pinBox, closeBox, inputBox;
    TextBox input; // open while a task is typed
    OwnTask editing; // the task being changed, or null for a new one
    string footer = "", tipText = "";
    int done, total, scroll, contentH;

    // What the pointer is over, and what the button went down on.
    Part hot, pressed;
    Row hotRow, pressedRow;
    int thumbGrab = -1; // where in the scroll thumb it was grabbed, or -1

    public TaskList(string settingsPath, Rectangle owl, float dpiScale)
    {
        this.settingsPath = settingsPath;
        scale = dpiScale;
        Text = "clowl tasks";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Back;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);

        titleFont = MakeFont("Segoe UI Semibold", 13, FontStyle.Regular);
        summaryFont = MakeFont("Segoe UI Semibold", 14, FontStyle.Regular);
        groupFont = MakeFont("Segoe UI", 12, FontStyle.Bold);
        textFont = MakeFont("Segoe UI", 12, FontStyle.Regular);
        smallFont = MakeFont("Segoe UI", 11, FontStyle.Regular);
        closeFont = MakeFont("Segoe UI Symbol", 13, FontStyle.Regular);
        tickFont = MakeFont("Segoe UI Symbol", 16, FontStyle.Regular);
        tip.BackColor = CardBack;
        tip.ForeColor = Primary;
        tip.AutoPopDelay = 30000;

        MinimumSize = new Size(Px(MinW), Px(MinH));
        TopMost = true;
        var size = LoadSettings();
        PlaceBeside(owl, size);
        RefreshCards();

        timer.Interval = RefreshMs;
        timer.Tick += (s, e) => RefreshCards();
        timer.Start();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_TOOLWINDOW;
            cp.ClassStyle |= Native.CS_DROPSHADOW;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != Native.WM_NCHITTEST || (int)m.Result != Native.HTCLIENT) return;
        long at = (long)m.LParam;
        m.Result = (IntPtr)HitTest(PointToClient(new Point((short)at, (short)(at >> 16))));
    }

    // The edges resize, and everything above the cards but the two buttons drags.
    int HitTest(Point at)
    {
        int edge = Px(ResizeEdge);
        int side = at.X < edge ? 1 : at.X >= Width - edge ? 2 : 0;
        if (at.Y < edge) return Native.HTTOP + side;
        if (at.Y >= Height - edge) return Native.HTBOTTOM + side;
        if (side > 0) return Native.HTLEFT + side - 1;
        bool drags = at.Y < ListY && !addBox.Contains(at) && !pinBox.Contains(at) && !closeBox.Contains(at);
        return drags ? Native.HTCAPTION : Native.HTCLIENT;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutRows();
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        SaveSettings();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (e.X >= Width - Px(Margins) && e.Y >= ListY && contentH > ViewH)
        {
            var thumb = ThumbBox();
            if (e.Y < thumb.Top) ScrollTo(scroll - ViewH);
            else if (e.Y >= thumb.Bottom) ScrollTo(scroll + ViewH);
            else thumbGrab = e.Y - thumb.Top;
            return;
        }
        UpdateHot(e.Location);
        pressed = hot;
        pressedRow = hotRow;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (thumbGrab >= 0)
        {
            int free = ViewH - ThumbBox().Height;
            if (free > 0) ScrollTo((int)((long)(e.Y - thumbGrab - ListY) * (contentH - ViewH) / free));
            return;
        }
        UpdateHot(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        thumbGrab = -1;
        UpdateHot(e.Location);
        // A refresh may have remade the rows since the press, so match the card and not the row.
        bool same = pressed == hot && (hotRow == null || pressedRow.Card.Key == hotRow.Card.Key);
        pressed = Part.None;
        if (same) Press(hot, hotRow);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SetHot(Part.None, null);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        ScrollTo(scroll - e.Delta * Px(WheelStep) / SystemInformation.MouseWheelScrollDelta);
        UpdateHot(e.Location);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        KeepInput();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Dispose();
        tip.Dispose();
        base.OnFormClosed(e);
        foreach (var font in new[] { titleFont, summaryFont, groupFont, textFont, smallFont, closeFont, tickFont }) font.Dispose();
    }

    void Press(Part part, Row row)
    {
        if (part == Part.Close) Close();
        else if (part == Part.Add)
        {
            if (input == null) OpenInput(null);
            else KeepInput();
        }
        else if (part == Part.Pin)
        {
            TopMost = !TopMost;
            SaveSettings();
            UpdateTip();
            Invalidate();
        }
        else if (part == Part.Tick)
        {
            bool isDone = row.Card.Group == TaskGroup.Done;
            if (row.Card.Own != null) row.Card.Own.Done = isDone ? 0 : TaskData.Ms(DateTime.Now);
            else if (isDone) data.Ticks.Remove(row.Card.Key);
            else data.Ticks[row.Card.Key] = TaskData.Ms(DateTime.Now);
            SaveSettings();
            ShowCards();
        }
        else if (part == Part.Card)
        {
            if (row.Card.Own != null) OpenInput(row.Card.Own);
            else OpenSession(row.Card.Id);
        }
    }

    // Opens the typing box above the cards, for a new task or to change one.
    void OpenInput(OwnTask task)
    {
        KeepInput();
        editing = task;
        input = new TextBox
        {
            BorderStyle = BorderStyle.None, BackColor = CardBack, ForeColor = Primary, Font = titleFont,
            MaxLength = 300, Text = task != null ? task.Title : "",
        };
        input.KeyDown += (s, e) =>
        {
            if (e.KeyCode != Keys.Enter && e.KeyCode != Keys.Escape) return;
            e.SuppressKeyPress = true;
            if (e.KeyCode == Keys.Enter) SaveInput();
            else CloseInput();
        };
        LayoutRows();
        Controls.Add(input);
        input.Focus();
        input.SelectionStart = input.TextLength;
    }

    // Enter: adds the task and stays open for the next one, or changes the task. No text deletes it.
    void SaveInput()
    {
        string text = input.Text.Trim();
        if (editing == null && text.Length > 0)
        {
            long now = TaskData.Ms(DateTime.Now);
            while (data.Own.Exists(t => t.Created == now)) now++;
            data.Own.Add(new OwnTask { Created = now, Title = text });
            input.Clear();
            scroll = 0;
        }
        else
        {
            if (editing != null && text.Length > 0) editing.Title = text;
            else if (editing != null) data.Own.Remove(editing);
            CloseInput();
        }
        SaveSettings();
        ShowCards();
    }

    // Closing the box or the list any way but Esc keeps what was typed.
    void KeepInput()
    {
        if (input != null && input.Text.Trim().Length > 0) SaveInput();
        CloseInput();
    }

    void CloseInput()
    {
        if (input == null) return;
        var box = input;
        input = null;
        editing = null;
        Controls.Remove(box);
        box.Dispose();
        Focus();
        LayoutRows();
    }

    void OpenSession(string id)
    {
        if (!id.StartsWith("local_")) return;
        string url = "claude://code/continue?session=" + Uri.EscapeDataString(id);
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) { ShowProblem(e); }
    }

    void RefreshCards()
    {
        try
        {
            data.Refresh();
            footer = "Click a card to open it  ·  checked " + DateTime.Now.ToString("HH:mm");
            ShowCards();
        }
        catch (Exception e)
        {
            ShowCards();
            ShowProblem(e);
        }
        // Takes about a millisecond and keeps the heap from growing between checks.
        GC.Collect();
    }

    void ShowProblem(Exception e)
    {
        footer = "Problem: " + e.Message;
        Invalidate();
    }

    void ShowCards()
    {
        var cards = data.Cards();
        rows.Clear();
        total = cards.Count;
        done = cards.FindAll(c => c.Group == TaskGroup.Done).Count;
        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            int group = (int)card.Group;
            if (i == 0 || cards[i - 1].Group != card.Group)
            {
                int count = cards.FindAll(c => c.Group == card.Group).Count;
                rows.Add(new Row { Text = GroupNames[group] + "  " + count, Color = GroupColors[group] });
            }
            rows.Add(new Row { Card = card, Text = card.Title, Color = card.Group == TaskGroup.Done ? Muted : Primary });
        }
        LayoutRows();
        if (hot != Part.None) UpdateHot(PointToClient(Control.MousePosition));
    }

    // The cards start lower while a task is typed.
    int ListY { get { return Px(ListTop) + (input != null ? Px(InputH + 6) : 0); } }

    int ViewH { get { return Math.Max(0, Height - ListY - Px(FooterH)); } }

    void LayoutRows()
    {
        int button = Px(Button), buttonY = Px(4);
        closeBox = new Rectangle(Width - Px(6) - button, buttonY, button, button);
        int pinW = TextRenderer.MeasureText(PinText, textFont, Size.Empty, Centred).Width + Px(16);
        pinBox = new Rectangle(closeBox.Left - pinW, buttonY, pinW, button);

        int left = Px(Margins), width = Width - left * 2, y = Px(8);
        addBox = new Rectangle(left + width - button, Px(40), button, button);
        if (input != null)
        {
            inputBox = new Rectangle(left, Px(ListTop + 6), width, Px(InputH));
            input.SetBounds(left + Px(11), inputBox.Y + (inputBox.Height - input.Height) / 2, width - Px(22), input.Height);
        }
        foreach (var row in rows)
        {
            var card = row.Card;
            if (card == null)
            {
                row.Bounds = new Rectangle(left, y + Px(8), width, Px(16));
                y += Px(30);
                continue;
            }

            row.TextW = width - Px(11 + 7) - (card.CanTick ? button : 0);
            row.TitleH = TextHeight(row.Text, titleFont, row.TextW);
            bool hasDetail = card.Detail.Length > 0 && (card.Group == TaskGroup.NeedsYou || card.Group == TaskGroup.Ready);
            // At most two lines of detail.
            row.DetailH = hasDetail ? Math.Min(TextHeight("A\nA", textFont, row.TextW), TextHeight(card.Detail, textFont, row.TextW)) : 0;

            int body = row.TitleH;
            if (row.DetailH > 0) body += Px(3) + row.DetailH;
            if (card.Group != TaskGroup.Done) body += Px(3 + 15);
            if (card.CanTick) body = Math.Max(body, button);
            row.Bounds = new Rectangle(left, y, width, body + Px(18));
            row.Tick = card.CanTick ? new Rectangle(row.Bounds.Right - Px(7) - button, y + Px(9), button, button) : Rectangle.Empty;
            y += row.Bounds.Height + Px(6);
        }
        contentH = y + Px(8);
        scroll = Math.Max(0, Math.Min(scroll, contentH - ViewH));
        Invalidate();
    }

    void ScrollTo(int to)
    {
        to = Math.Max(0, Math.Min(to, contentH - ViewH));
        if (to == scroll) return;
        scroll = to;
        Invalidate();
    }

    Rectangle ThumbBox()
    {
        int height = Math.Max(Px(24), ViewH * ViewH / Math.Max(1, contentH));
        int top = contentH <= ViewH ? 0 : (int)((long)(ViewH - height) * scroll / (contentH - ViewH));
        return new Rectangle(Width - Px(10), ListY + top, Px(6), height);
    }

    void UpdateHot(Point at)
    {
        if (closeBox.Contains(at)) SetHot(Part.Close, null);
        else if (addBox.Contains(at)) SetHot(Part.Add, null);
        else if (pinBox.Contains(at)) SetHot(Part.Pin, null);
        else
        {
            bool inList = at.Y >= ListY && at.Y < ListY + ViewH;
            var spot = new Point(at.X, at.Y - ListY + scroll);
            var row = inList ? rows.Find(r => r.Card != null && r.Bounds.Contains(spot)) : null;
            SetHot(row == null ? Part.None : row.Tick.Contains(spot) ? Part.Tick : Part.Card, row);
        }
    }

    void SetHot(Part part, Row row)
    {
        if (part == hot && row == hotRow) return;
        hot = part;
        hotRow = row;
        Cursor = part == Part.None ? Cursors.Default : Cursors.Hand;
        UpdateTip();
        Invalidate();
    }

    void UpdateTip()
    {
        string text = hot == Part.Close ? "Close"
            : hot == Part.Add ? "Add a task"
            : hot == Part.Pin ? (TopMost ? "Stays above other windows. Click to turn off." : "Click to keep above other windows.")
            : hot == Part.Tick ? (hotRow.Card.Group == TaskGroup.Done ? "Not done after all" : "Mark as done")
            : hot == Part.Card ? (hotRow.Card.Own != null ? "Change or delete" : hotRow.Card.Detail.Length > 0 ? Fold(hotRow.Card.Detail) : "Open session") : "";
        if (text == tipText) return;
        tipText = text;
        tip.SetToolTip(this, text);
    }

    // Tooltips do not wrap by themselves.
    static string Fold(string text)
    {
        var folded = new StringBuilder();
        int line = 0;
        foreach (var word in text.Split(' '))
        {
            if (line > 0) folded.Append(line + word.Length > 60 ? '\n' : ' ');
            line = line + word.Length > 60 ? word.Length : line + word.Length + 1;
            folded.Append(word);
        }
        return folded.ToString();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int listTop = ListY, left = Px(Margins), width = Width - left * 2;
        g.Clear(Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        foreach (var row in rows)
        {
            var box = row.Bounds;
            box.Offset(0, listTop - scroll);
            if (box.Bottom <= listTop || box.Top >= listTop + ViewH) continue;
            if (row.Card == null) TextRenderer.DrawText(g, row.Text, groupFont, box, row.Color, OneLine);
            else DrawCard(g, row, box);
        }
        if (contentH > ViewH) FillRound(g, Thumb, ThumbBox(), 3);
        g.SmoothingMode = SmoothingMode.None;

        // The header and footer are drawn last, over cards scrolled part way out.
        Fill(g, Back, 0, 0, Width, listTop);
        Fill(g, Back, 0, Height - Px(FooterH), Width, Px(FooterH));
        Fill(g, HeaderBack, 0, 0, Width, Px(HeaderH));
        Fill(g, Line, 0, Px(HeaderH) - Px(1), Width, Px(1));
        string today = "Today  ·  " + DateTime.Now.ToString("ddd d MMM");
        TextRenderer.DrawText(g, today, titleFont, new Rectangle(left, Px(4), pinBox.Left - Px(6) - left, Px(Button)), Accent, OneLine);
        DrawButton(g, Part.Pin, PinText, textFont, pinBox, TopMost ? Success : Secondary);
        DrawButton(g, Part.Close, "\u2715", closeFont, closeBox, Secondary);
        DrawButton(g, Part.Add, "+", tickFont, addBox, Accent);

        string summary = total > 0 ? done + " of " + total + " done" : "No tasks yet today";
        TextRenderer.DrawText(g, summary, summaryFont, new Rectangle(left, Px(46), addBox.Left - left, Px(19)), Primary, OneLine);
        Fill(g, Line, left, Px(71), width, Px(6));
        if (total > 0) Fill(g, Success, left, Px(71), width * done / total, Px(6));
        if (input != null)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            DrawBox(g, inputBox, Accent);
        }
        string hint = input == null || footer.StartsWith("Problem") ? footer
            : editing == null ? "Enter adds it  ·  Esc cancels" : "Enter saves  ·  no text deletes  ·  Esc cancels";
        TextRenderer.DrawText(g, hint, smallFont, new Rectangle(left, Height - Px(FooterH - 6), width, Px(15)), Muted, OneLine);
    }

    void DrawCard(Graphics g, Row row, Rectangle box)
    {
        var card = row.Card;
        DrawBox(g, box, hotRow == row && hot == Part.Card ? Accent : Line);

        int x = box.X + Px(11), y = box.Y + Px(9);
        TextRenderer.DrawText(g, row.Text, titleFont, new Rectangle(x, y, row.TextW, row.TitleH), row.Color, Wrapped);
        y += row.TitleH + Px(3);
        if (row.DetailH > 0)
        {
            TextRenderer.DrawText(g, card.Detail, textFont, new Rectangle(x, y, row.TextW, row.DetailH), Secondary, Wrapped | TextFormatFlags.EndEllipsis);
            y += row.DetailH + Px(3);
        }
        if (card.Group != TaskGroup.Done)
        {
            string meta = card.Group == TaskGroup.Working ? "Claude is on it" : (card.Own != null ? "Added " : "") + Age(card.Last);
            if (card.Count > 1) meta += "  ·  " + card.Count + " sessions today";
            TextRenderer.DrawText(g, meta, smallFont, new Rectangle(x, y, row.TextW, Px(15)), Muted, OneLine);
        }
        if (!card.CanTick) return;

        var tick = row.Tick;
        tick.Offset(0, box.Y - row.Bounds.Y);
        if (hotRow == row && hot == Part.Tick) FillRound(g, HotBack, tick, 4);
        bool isDone = card.Group == TaskGroup.Done;
        TextRenderer.DrawText(g, isDone ? "\u2611" : "\u2610", tickFont, tick, isDone ? Success : Secondary, Centred);
    }

    void DrawBox(Graphics g, Rectangle box, Color line)
    {
        using (var shape = Look.RoundRect(box.X, box.Y, box.Width - 1, box.Height - 1, Px(6)))
        using (var fill = new SolidBrush(CardBack))
        using (var edge = new Pen(line))
        {
            g.FillPath(fill, shape);
            g.DrawPath(edge, shape);
        }
    }

    void DrawButton(Graphics g, Part part, string text, Font font, Rectangle box, Color color)
    {
        if (hot == part) FillRound(g, HotBack, box, 4);
        TextRenderer.DrawText(g, text, font, box, color, Centred);
    }

    void FillRound(Graphics g, Color color, Rectangle box, int radius)
    {
        using (var shape = Look.RoundRect(box.X, box.Y, box.Width, box.Height, Px(radius)))
        using (var fill = new SolidBrush(color))
            g.FillPath(fill, shape);
    }

    static void Fill(Graphics g, Color color, int x, int y, int width, int height)
    {
        using (var fill = new SolidBrush(color)) g.FillRectangle(fill, x, y, width, height);
    }

    string PinText { get { return (TopMost ? "\u2611" : "\u2610") + "  On top"; } }

    int Px(int logical) { return (int)Math.Round(logical * scale); }

    Font MakeFont(string family, int size, FontStyle style)
    {
        return new Font(family, size * scale, style, GraphicsUnit.Pixel);
    }

    static int TextHeight(string text, Font font, int width)
    {
        return TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue), Wrapped).Height;
    }

    static string Age(long ms)
    {
        long minutes = (TaskData.Ms(DateTime.Now) - ms) / 60000;
        if (minutes < 1) return "just now";
        if (minutes < 60) return minutes + "m ago";
        if (minutes < 24 * 60) return minutes / 60 + "h ago";
        return minutes / (24 * 60) + "d ago";
    }

    // On the side of the owl with more room, level with it, and all on the owl's screen.
    void PlaceBeside(Rectangle owl, Size size)
    {
        var area = Screen.FromRectangle(owl).WorkingArea;
        size = new Size(Math.Min(size.Width, area.Width), Math.Min(size.Height, area.Height));
        bool onRight = owl.Left + owl.Width / 2 > area.Left + area.Width / 2;
        int x = onRight ? owl.Left - Px(OwlGap) - size.Width : owl.Right + Px(OwlGap);
        x = Math.Max(area.Left, Math.Min(x, area.Right - size.Width));
        int y = Math.Max(area.Top, Math.Min(owl.Top, area.Bottom - size.Height));
        Bounds = new Rectangle(new Point(x, y), size);
    }

    Size LoadSettings()
    {
        double width = DefaultW, height = DefaultH;
        try
        {
            var json = data.Open(settingsPath);
            json.Root(name =>
            {
                if (name == "width") width = json.Number();
                else if (name == "height") height = json.Number();
                else if (name == "topmost") TopMost = json.Bool();
                else if (name == "ticks") json.Object(key => data.Ticks[key] = (long)json.Number());
                else if (name == "tasks") json.Object(key =>
                {
                    var own = new OwnTask { Created = long.Parse(key, CultureInfo.InvariantCulture) };
                    json.Object(inner =>
                    {
                        if (inner == "title") own.Title = json.String() ?? "";
                        else if (inner == "done") own.Done = (long)json.Number();
                        else json.Skip();
                    });
                    data.Own.Add(own);
                });
                else json.Skip();
            });
        }
        catch
        {
            // The next save replaces the file, so keep a copy of typed tasks that could not be read.
            try { File.Copy(settingsPath, settingsPath + ".bad", true); }
            catch { }
        }
        return new Size(Math.Max(MinimumSize.Width, (int)Math.Round(width * scale)), Math.Max(MinimumSize.Height, (int)Math.Round(height * scale)));
    }

    // Written beside the old file and swapped in, so a crash never leaves half a file.
    void SaveSettings()
    {
        long midnight = TaskData.Ms(DateTime.Today);
        var ticks = new List<string>();
        foreach (var tick in data.Ticks)
        {
            if (tick.Value >= midnight) ticks.Add(Quote(tick.Key) + ": " + tick.Value);
        }
        var tasks = new List<string>();
        foreach (var own in data.Own)
        {
            if (own.Done == 0 || own.Done >= midnight)
                tasks.Add("\"" + own.Created + "\": {\"title\": " + Quote(own.Title) + ", \"done\": " + own.Done + "}");
        }
        string text = string.Format(CultureInfo.InvariantCulture,
            "{{\"width\": {0}, \"height\": {1}, \"topmost\": {2}, \"ticks\": {{{3}}}, \"tasks\": {{{4}}}}}\r\n",
            Width / scale, Height / scale, TopMost ? "true" : "false", string.Join(", ", ticks), string.Join(", ", tasks));
        try
        {
            string temp = settingsPath + ".tmp";
            File.WriteAllText(temp, text);
            if (File.Exists(settingsPath)) File.Replace(temp, settingsPath, null);
            else File.Move(temp, settingsPath);
        }
        catch (Exception e) { ShowProblem(e); }
    }

    static string Quote(string text)
    {
        var quoted = new StringBuilder("\"");
        foreach (char c in text)
        {
            if (c < ' ') quoted.Append("\\u").Append(((int)c).ToString("x4"));
            else if (c == '"' || c == '\\') quoted.Append('\\').Append(c);
            else quoted.Append(c);
        }
        return quoted.Append('"').ToString();
    }
}
