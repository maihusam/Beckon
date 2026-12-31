// Beckon: a tiny status island for Claude Code.
//   Beckon.exe              installs itself, or shows the island once installed
//   Beckon.exe --uninstall  removes it again
//   Beckon.exe hook         called by Claude Code to record a session's status
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("Beckon")]
[assembly: AssemblyProduct("Beckon")]
[assembly: AssemblyVersion("1.0.0.0")]

public class Session
{
    public string id { get; set; }
    public string cwd { get; set; }
    public string state { get; set; }   // idle | working | needs | done | error
    public string detail { get; set; }
    public string tool { get; set; }    // tool that is waiting on you
    public string agent { get; set; }   // subagent that is waiting on you ("" = main)
    public int pid { get; set; }        // Claude Code process, to drop dead sessions
    public long since { get; set; }     // when this state began (UTC ticks)
    public long started { get; set; }   // when first seen; fixes the row order
    public string task { get; set; }    // your latest prompt, shortened
}

static class Store
{
    public static readonly string Root = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Beckon");
    public static readonly string Dir = System.IO.Path.Combine(Root, "sessions");

    public static string PathFor(string id)
    {
        foreach (char c in System.IO.Path.GetInvalidFileNameChars()) id = id.Replace(c, '_');
        return System.IO.Path.Combine(Dir, id + ".json");
    }

    public static Session Read(string path)
    {
        try { return new JavaScriptSerializer().Deserialize<Session>(File.ReadAllText(path, Encoding.UTF8)); }
        catch { return null; }
    }

    // Hooks can run in parallel, so every read-modify-write holds this lock.
    public static void Locked(Action action)
    {
        using (var m = new Mutex(false, "Beckon.Store"))
        {
            try { m.WaitOne(2000); } catch (AbandonedMutexException) { }
            try { action(); } finally { try { m.ReleaseMutex(); } catch { } }
        }
    }

    public static void Write(Session s)
    {
        Directory.CreateDirectory(Dir);
        string path = PathFor(s.id), temp = path + ".tmp";
        File.WriteAllText(temp, new JavaScriptSerializer().Serialize(s), new UTF8Encoding(false));
        try { if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path); }
        catch (IOException) { File.Copy(temp, path, true); File.Delete(temp); }
    }
}

static class Hook
{
    public static void Run()
    {
        var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        Dictionary<string, object> e;
        using (var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
            e = json.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());

        string id = Get(e, "session_id");
        if (id == "") return;
        Store.Locked(delegate { Apply(e, id); });
    }

    static string Get(Dictionary<string, object> e, string key)
    {
        object v;
        return e.TryGetValue(key, out v) && v != null ? v.ToString() : "";
    }

    static void Apply(Dictionary<string, object> e, string id)
    {
        string ev = Get(e, "hook_event_name"), tool = Get(e, "tool_name"), agent = Get(e, "agent_id");
        string path = Store.PathFor(id);
        if (ev == "SessionEnd") { File.Delete(path); return; }

        Session s = Store.Read(path) ?? new Session { id = id, state = "idle", detail = "Ready" };
        if (s.cwd == null || agent == "") s.cwd = Get(e, "cwd");
        if (s.started == 0) s.started = DateTime.UtcNow.Ticks;
        s.pid = Native.ParentOf(Process.GetCurrentProcess().Id);
        bool blocked = s.state == "needs";

        switch (ev)
        {
            case "SessionStart":
                if (Get(e, "source") == "clear") s.task = "";
                if (Get(e, "source") != "compact") Set(s, "idle", "Ready", "", "");
                break;
            case "UserPromptSubmit":
                s.task = Title(Get(e, "prompt"), s.task);
                Set(s, "working", "Thinking", "", "");
                break;
            case "PreToolUse":
                if (tool == "AskUserQuestion") Set(s, "needs", "Has a question for you", tool, agent);
                else if (tool == "ExitPlanMode") Set(s, "needs", "Plan is ready for approval", tool, agent);
                // Another agent's work must not hide a prompt that is still open.
                else if (!blocked || s.agent == agent) Set(s, "working", "Running " + Short(tool), "", "");
                break;
            case "PostToolUse":
            case "PostToolUseFailure":
                if (!blocked || (s.agent == agent && (s.tool == "" || s.tool == tool)))
                    Set(s, "working", "Thinking", "", "");
                break;
            case "PermissionRequest":
                if (tool != "AskUserQuestion" && tool != "ExitPlanMode")
                    Set(s, "needs", "Needs permission: " + Short(tool), tool, agent);
                break;
            case "Elicitation":
                Set(s, "needs", "Needs your input", "", agent);
                break;
            case "ElicitationResult":
                Set(s, "working", "Thinking", "", "");
                break;
            case "Notification":
                string kind = Get(e, "notification_type");
                if (!blocked && (kind == "permission_prompt" || kind.StartsWith("elicitation_dialog") || kind == "elicitation_url_dialog"))
                    Set(s, "needs", "Needs your input", "", "");
                break;
            case "Stop":
                Set(s, "done", "Task complete", "", "");
                break;
            case "StopFailure":
                Set(s, "error", "Stopped by an error: " + Get(e, "error"), "", "");
                break;
            case "Interrupt":
                Set(s, "idle", "Interrupted", "", "");
                break;
            default:
                return;
        }
        Store.Write(s);
    }

    static string Title(string prompt, string previous)
    {
        // Background-task notices arrive as prompts too; they are not your task.
        if (prompt.StartsWith("<task-notification")) return previous;
        string text = Regex.Replace(Regex.Replace(prompt, "<[^<>]*>", " "), @"\s+", " ").Trim();
        if (text == "") return previous;
        return text.Length > 140 ? text.Substring(0, 140) + "…" : text;
    }

    static string Short(string tool)
    {
        // mcp__server__do_thing -> do_thing
        int i = tool.LastIndexOf("__", StringComparison.Ordinal);
        return i >= 0 ? tool.Substring(i + 2) : tool;
    }

    static void Set(Session s, string state, string detail, string tool, string agent)
    {
        // Keep the timer running across tool calls; restart it only on a real change.
        if (s.state != state || state != "working") s.since = DateTime.UtcNow.Ticks;
        s.state = state; s.detail = detail; s.tool = tool; s.agent = agent;
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    struct BasicInfo { public IntPtr R1, Peb, R2, R3, Pid, ParentPid; }

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr h, int cls, ref BasicInfo info, int len, out int ret);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr h, bool altTab);

    public static int ParentOf(int pid)
    {
        try
        {
            var info = new BasicInfo();
            int len;
            using (var p = Process.GetProcessById(pid))
                return NtQueryInformationProcess(p.Handle, 0, ref info, Marshal.SizeOf(info), out len) == 0
                    ? info.ParentPid.ToInt32() : 0;
        }
        catch { return 0; }
    }

    public static bool Alive(int pid)
    {
        try { using (var p = Process.GetProcessById(pid)) return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch { return true; }
    }

    // Walk up from Claude Code to the first process that owns a window: your terminal or editor.
    public static void FocusTerminal(int pid)
    {
        for (int i = 0; i < 8 && pid > 0; i++, pid = ParentOf(pid))
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (p.ProcessName == "explorer") return;
                    if (p.MainWindowHandle != IntPtr.Zero) { SwitchToThisWindow(p.MainWindowHandle, true); return; }
                }
            }
            catch { return; }
        }
    }
}

class Row
{
    public Session Data;
    public readonly Border Box = new Border { Height = 22, CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 0, 7, 0), Background = Brushes.Transparent };
    readonly Ellipse dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock name = Ui.Text(11.5, FontWeights.Normal, Color.FromRgb(230, 230, 235));
    readonly TextBlock status = Ui.Text(10.5, FontWeights.Normal, Ui.Dim);
    string painted = "", pulsing = "";

    public Row()
    {
        var line = new DockPanel();
        name.VerticalAlignment = status.VerticalAlignment = VerticalAlignment.Center;
        status.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(dot, Dock.Left);
        DockPanel.SetDock(status, Dock.Right);
        line.Children.Add(dot);
        line.Children.Add(status);
        line.Children.Add(name); // fills the rest, and is what gets trimmed
        Box.Child = line;
        Box.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
    }

    // Updates in place, so nothing flickers or moves and the pulse keeps its rhythm.
    public void Show(Session s)
    {
        Data = s;
        // A session that is only waiting for your next prompt stays out of sight.
        Box.Visibility = s.state == "idle" ? Visibility.Collapsed : Visibility.Visible;
        status.Text = Word(s);
        string key = s.state + "|" + s.detail + "|" + s.task + "|" + s.cwd;
        if (key == painted) return;
        painted = key;

        Color c = Ui.ColorOf(s.state);
        dot.Fill = new SolidColorBrush(c);
        name.Text = Ui.Project(s);
        bool loud = s.state == "needs" || s.state == "error" || s.state == "done";
        status.Foreground = new SolidColorBrush(loud ? c : Ui.Dim);
        Box.ToolTip = s.detail + (string.IsNullOrEmpty(s.task) ? "" : "\n" + s.task);
        Box.Background = new SolidColorBrush(Color.FromArgb((byte)(s.state == "needs" ? 48 : 0), c.R, c.G, c.B));

        string pulse = s.state == "needs" || s.state == "working" ? s.state : "";
        if (pulse == pulsing) return;
        pulsing = pulse;
        Ui.Pulse(dot, pulse);
    }

    // One word on the right: what you need to do, or how long it has been working.
    static string Word(Session s)
    {
        switch (s.state)
        {
            case "needs":
                return s.tool == "AskUserQuestion" ? "Question" : s.tool == "ExitPlanMode" ? "Review plan"
                    : (s.detail ?? "").StartsWith("Needs permission") ? "Allow?" : "Input";
            case "working": return Ui.Age(s);
            case "done": return "Done";
            case "error": return "Error";
            default: return ""; // idle rows are hidden
        }
    }
}

static class Ui
{
    public static readonly Color Grey = Color.FromRgb(150, 150, 160);
    public static readonly Color Dim = Color.FromRgb(110, 110, 120);

    public static TextBlock Text(double size, FontWeight weight, Color color)
    {
        return new TextBlock
        {
            FontSize = size, FontWeight = weight, Foreground = new SolidColorBrush(color),
            FontFamily = new FontFamily("Segoe UI"), TextTrimming = TextTrimming.CharacterEllipsis
        };
    }

    public static Color ColorOf(string state)
    {
        switch (state)
        {
            case "needs": return Color.FromRgb(255, 176, 32);
            case "error": return Color.FromRgb(255, 82, 82);
            case "done": return Color.FromRgb(52, 211, 120);
            case "working": return Color.FromRgb(80, 160, 255);
            default: return Color.FromRgb(130, 130, 138);
        }
    }

    // Fast blink when it needs you, slow breathing while it works, steady otherwise.
    public static void Pulse(UIElement element, string state)
    {
        element.BeginAnimation(UIElement.OpacityProperty, state != "needs" && state != "working" ? null :
            new DoubleAnimation(1, 0.25, TimeSpan.FromSeconds(state == "needs" ? 0.45 : 1.2))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
    }

    public static string Project(Session s)
    {
        string dir = (s.cwd ?? "").TrimEnd('\\', '/');
        string name = dir.Substring(dir.LastIndexOfAny(new[] { '\\', '/' }) + 1);
        return name == "" ? "Claude" : name;
    }

    public static string Age(Session s)
    {
        if (s.state == "idle") return "";
        TimeSpan t = TimeSpan.FromTicks(Math.Max(0, DateTime.UtcNow.Ticks - s.since));
        return t.TotalMinutes < 1 ? t.Seconds + "s" : t.TotalHours < 1 ? (int)t.TotalMinutes + "m" : (int)t.TotalHours + "h";
    }
}

class Island : Window
{
    const double PanelWidth = 200;
    static readonly string PositionFile = System.IO.Path.Combine(Store.Root, "position");
    static readonly string MuteFile = System.IO.Path.Combine(Store.Root, "muted");

    readonly Border panel = new Border { Width = PanelWidth, Padding = new Thickness(3) };
    readonly StackPanel list = new StackPanel();
    // Folded away, the island is just this line: one colored piece per session.
    readonly UniformGrid strip = new UniformGrid { Rows = 1, Height = 2 };
    // Nearly invisible, but it catches the mouse, so the thin line is easy to hover.
    readonly Border hover = new Border { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };
    readonly DispatcherTimer foldSoon = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
    bool folded = true;
    int shown; // sessions on the island; idle ones don't count
    string striped = "";
    readonly Dictionary<string, Row> rows = new Dictionary<string, Row>();
    readonly Dictionary<string, long> seen = new Dictionary<string, long>();
    bool muted = File.Exists(MuteFile);
    bool first = true, pressed, dragged;
    Point grab, origin;

    public Island()
    {
        Title = "Beckon";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Width = PanelWidth;
        Place();

        // The rows and the line share one spot and cross-fade while the panel slides.
        var body = new Grid();
        list.Margin = new Thickness(3);
        list.VerticalAlignment = strip.VerticalAlignment = VerticalAlignment.Top;
        list.Opacity = 0;
        list.IsHitTestVisible = false;
        body.Children.Add(list);
        body.Children.Add(strip);
        panel.Padding = new Thickness(0);
        panel.ClipToBounds = true;
        panel.Height = 3;
        panel.Background = new SolidColorBrush(Color.FromRgb(10, 10, 12)) { Opacity = 0 };
        panel.BorderBrush = new SolidColorBrush(Color.FromRgb(42, 42, 48)) { Opacity = 0 };
        panel.Child = body;
        panel.Cursor = Cursors.Hand;
        hover.Child = panel;
        hover.VerticalAlignment = VerticalAlignment.Top;
        hover.Padding = new Thickness(0, 0, 0, 9);
        Content = hover;
        Shape();

        hover.MouseEnter += delegate { foldSoon.Stop(); Fold(false); };
        hover.MouseLeave += delegate { foldSoon.Start(); };
        // A short delay, so brushing past the edge doesn't make it snap shut.
        foldSoon.Tick += delegate
        {
            if (pressed || (panel.ContextMenu != null && panel.ContextMenu.IsOpen)) return;
            foldSoon.Stop();
            if (!hover.IsMouseOver) Fold(true);
        };

        panel.MouseLeftButtonDown += Press;
        panel.MouseMove += Drag;
        panel.MouseLeftButtonUp += Release;
        panel.MouseRightButtonUp += delegate { ShowMenu(); };
        SourceInitialized += delegate
        {
            // Never steal keyboard focus, and stay out of Alt+Tab.
            IntPtr h = new WindowInteropHelper(this).Handle;
            Native.SetWindowLong(h, -20, Native.GetWindowLong(h, -20) | 0x08000000 | 0x80);
        };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += delegate { Poll(); };
        timer.Start();
        Poll();
    }

    // ---- position: docked at top centre until you drag it somewhere else

    void Place()
    {
        Left = (SystemParameters.PrimaryScreenWidth - PanelWidth) / 2;
        Top = 0;
        try
        {
            string[] p = File.ReadAllText(PositionFile).Split(' ');
            double x = double.Parse(p[0], CultureInfo.InvariantCulture), y = double.Parse(p[1], CultureInfo.InvariantCulture);
            MoveWithinScreen(x, y);
        }
        catch { }
    }

    void MoveWithinScreen(double x, double y)
    {
        double minX = SystemParameters.VirtualScreenLeft, minY = SystemParameters.VirtualScreenTop;
        Left = Math.Max(minX, Math.Min(x, minX + SystemParameters.VirtualScreenWidth - PanelWidth));
        Top = Math.Max(minY, Math.Min(y, minY + SystemParameters.VirtualScreenHeight - 60));
    }

    void Shape()
    {
        bool docked = Top == 0;
        panel.CornerRadius = docked ? new CornerRadius(0, 0, 11, 11) : new CornerRadius(11);
        panel.BorderThickness = new Thickness(1, docked ? 0 : 1, 1, 1);
        // Round the line's ends; when docked, only the bottom corners show.
        strip.Clip = new RectangleGeometry(new Rect(0, docked ? -1 : 0, PanelWidth, docked ? 3 : 2), 1, 1);
    }

    void Fold(bool fold)
    {
        folded = fold;
        list.IsHitTestVisible = !fold;
        Glide(panel, FrameworkElement.HeightProperty, PanelHeight());
        Glide(list, UIElement.OpacityProperty, fold ? 0 : 1);
        Glide(strip, UIElement.OpacityProperty, fold ? 1 : 0);
        Glide(panel.Background, Brush.OpacityProperty, fold ? 0 : 1);
        Glide(panel.BorderBrush, Brush.OpacityProperty, fold ? 0 : 1);
    }

    double PanelHeight()
    {
        double border = panel.BorderThickness.Top + panel.BorderThickness.Bottom;
        return border + (folded ? 2 : shown * 22 + 6);
    }

    // Starts from wherever it is now, so turning back halfway never jumps.
    static void Glide(IAnimatable target, DependencyProperty property, double to)
    {
        target.BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(280))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } });
    }

    void Stripe(List<Session> sessions)
    {
        var shown = sessions.Where(s => s.state != "idle").ToList();
        string key = string.Join("|", shown.Select(s => s.state));
        if (key == striped) return; // leave running pulses alone
        striped = key;
        strip.Children.Clear();
        foreach (Session s in shown)
        {
            var piece = new Rectangle { Fill = new SolidColorBrush(Ui.ColorOf(s.state)), Margin = new Thickness(strip.Children.Count == 0 ? 0 : 2, 0, 0, 0) };
            Ui.Pulse(piece, s.state);
            strip.Children.Add(piece);
        }
    }

    Point ScreenPoint()
    {
        Point p = PointToScreen(Mouse.GetPosition(this));
        return PresentationSource.FromVisual(this).CompositionTarget.TransformFromDevice.Transform(p);
    }

    void Press(object o, MouseButtonEventArgs a)
    {
        pressed = true; dragged = false;
        grab = ScreenPoint(); origin = new Point(Left, Top);
        panel.CaptureMouse();
    }

    void Drag(object o, MouseEventArgs a)
    {
        if (!pressed) return;
        Vector d = ScreenPoint() - grab;
        if (!dragged && d.Length < 5) return;
        dragged = true;
        double x = origin.X + d.X, y = origin.Y + d.Y;
        double centre = (SystemParameters.PrimaryScreenWidth - PanelWidth) / 2;
        if (Math.Abs(x - centre) < 24) x = centre; // magnetic centre and top edge
        if (Math.Abs(y) < 16) y = 0;
        MoveWithinScreen(x, y);
        Shape();
    }

    void Release(object o, MouseButtonEventArgs a)
    {
        if (!pressed) return;
        pressed = false;
        Point at = a.GetPosition(list);
        panel.ReleaseMouseCapture();
        foldSoon.Start(); // the pointer may have ended up outside
        if (dragged)
        {
            Directory.CreateDirectory(Store.Root);
            File.WriteAllText(PositionFile, string.Format(CultureInfo.InvariantCulture, "{0} {1}", Left, Top));
            return;
        }
        // A click (not a drag) opens the row under the pointer.
        foreach (Row row in rows.Values)
        {
            double y = row.Box.TranslatePoint(new Point(0, 0), list).Y;
            if (at.Y >= y && at.Y < y + row.Box.ActualHeight) { Open(row.Data); return; }
        }
    }

    // ---- sessions

    static int Rank(string state)
    {
        return state == "needs" ? 0 : state == "error" ? 1 : state == "done" ? 2 : 3;
    }

    void Poll()
    {
        var sessions = new List<Session>();
        if (Directory.Exists(Store.Dir))
            foreach (string file in Directory.GetFiles(Store.Dir, "*.json"))
            {
                Session s = Store.Read(file);
                Row known;
                // Caught mid-write: keep showing what we had.
                if (s == null && rows.TryGetValue(System.IO.Path.GetFileNameWithoutExtension(file), out known)) s = known.Data;
                if (s == null) continue;
                if (s.pid > 0 && !Native.Alive(s.pid)) { try { File.Delete(file); } catch { } continue; }
                sessions.Add(s);
            }
        // Oldest first and never re-sorted, so each session stays where you expect it.
        sessions = sessions.OrderBy(s => s.started).ThenBy(s => s.id).ToList();

        foreach (string gone in rows.Keys.Where(id => sessions.All(s => s.id != id)).ToList())
        {
            list.Children.Remove(rows[gone].Box);
            rows.Remove(gone);
        }

        string alert = null;
        for (int i = 0; i < sessions.Count; i++)
        {
            Session s = sessions[i];
            Row row;
            if (!rows.TryGetValue(s.id, out row))
            {
                rows[s.id] = row = new Row();
                list.Children.Insert(Math.Min(i, list.Children.Count), row.Box);
            }
            row.Show(s);

            long last;
            bool isNew = !seen.TryGetValue(s.id, out last) || last != s.since;
            seen[s.id] = s.since;
            if (!first && isNew && Rank(s.state) <= 2 && (alert == null || Rank(s.state) < Rank(alert)))
                alert = s.state;
        }
        first = false;
        Stripe(sessions);
        int count = sessions.Count(s => s.state != "idle");
        // Sized for the open island ahead of time: resizing a window mid-animation stutters.
        Height = count * 22 + 24;
        if (count != shown) { shown = count; Glide(panel, FrameworkElement.HeightProperty, PanelHeight()); }
        hover.Visibility = sessions.All(s => s.state == "idle") ? Visibility.Collapsed : Visibility.Visible; // nothing to show, nothing on screen
        if (alert != null && !muted) Chime(alert);

        IntPtr h = new WindowInteropHelper(this).Handle;
        if (h != IntPtr.Zero && (panel.ContextMenu == null || !panel.ContextMenu.IsOpen))
            Native.SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x13); // stay on top, don't activate
    }

    static void Chime(string state)
    {
        string name = state == "done" ? "Windows Notify Calendar.wav" : "Windows Notify System Generic.wav";
        string file = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", name);
        try { if (File.Exists(file)) new SoundPlayer(file).Play(); else SystemSounds.Exclamation.Play(); }
        catch { }
    }

    // Jump to the session's terminal. A finished or failed one counts as seen.
    void Open(Session s)
    {
        if (s.state == "done" || s.state == "error")
            Store.Locked(delegate
            {
                Session now = Store.Read(Store.PathFor(s.id));
                if (now == null || now.since != s.since) return;
                now.state = "idle"; now.detail = "Ready";
                Store.Write(now);
            });
        Native.FocusTerminal(s.pid);
        Poll();
    }

    void ShowMenu()
    {
        var menu = new ContextMenu();
        var mute = new MenuItem { Header = "Mute sounds", IsCheckable = true, IsChecked = muted };
        mute.Click += delegate
        {
            muted = mute.IsChecked;
            Directory.CreateDirectory(Store.Root);
            if (muted) File.WriteAllText(MuteFile, ""); else File.Delete(MuteFile);
        };
        var dock = new MenuItem { Header = "Move back to top centre" };
        dock.Click += delegate { File.Delete(PositionFile); Place(); Shape(); };
        var quit = new MenuItem { Header = "Quit" };
        quit.Click += delegate { Application.Current.Shutdown(); };
        menu.Items.Add(mute);
        menu.Items.Add(dock);
        menu.Items.Add(quit);
        menu.Closed += delegate { foldSoon.Start(); };
        panel.ContextMenu = menu;
        Native.SetForegroundWindow(new WindowInteropHelper(this).Handle); // so clicking away closes the menu
        menu.IsOpen = true;
    }
}

// Installing is just: copy the exe somewhere stable, hook it into Claude Code, start it with Windows.
static class Setup
{
    public static readonly string Exe = System.IO.Path.Combine(Store.Root, "Beckon.exe");
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly string[] Events =
    {
        "SessionStart", "SessionEnd", "UserPromptSubmit", "PreToolUse", "PostToolUse", "PostToolUseFailure",
        "PermissionRequest", "Notification", "Elicitation", "ElicitationResult", "Stop", "StopFailure", "Interrupt"
    };

    public static void Install()
    {
        string self = Process.GetCurrentProcess().MainModule.FileName;
        StopOthers();
        Directory.CreateDirectory(Store.Root);
        if (!self.Equals(Exe, StringComparison.OrdinalIgnoreCase))
        {
            foreach (string old in Directory.GetFiles(Store.Root, "Beckon.exe.old*"))
                try { File.Delete(old); } catch { }
            // A hook may be running the old copy: Windows lets us rename it, not overwrite it.
            if (File.Exists(Exe)) File.Move(Exe, Exe + ".old" + DateTime.UtcNow.Ticks);
            File.WriteAllBytes(Exe, File.ReadAllBytes(self));
        }
        UpdateSettings(true);
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey)) key.SetValue("Beckon", "\"" + Exe + "\"");
        Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = false });
    }

    public static void Uninstall()
    {
        UpdateSettings(false);
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey)) key.DeleteValue("Beckon", false);
        StopOthers();
        // We may be the installed exe, which can't delete itself, so let cmd do it a moment later.
        Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + Store.Root + "\"")
        { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = System.IO.Path.GetTempPath() });
    }

    static void StopOthers()
    {
        int me = Process.GetCurrentProcess().Id;
        foreach (Process p in Process.GetProcessesByName("Beckon"))
            if (p.Id != me)
                try { p.Kill(); p.WaitForExit(3000); } catch { }
    }

    // Adds or removes our hooks. Everything else in settings.json is kept.
    static void UpdateSettings(bool add)
    {
        string dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(dir))
            dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        string file = System.IO.Path.Combine(dir, "settings.json");

        var settings = new Dictionary<string, object>();
        if (File.Exists(file))
        {
            // If this doesn't parse we stop here, so a broken file is never overwritten.
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            settings = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
            File.Copy(file, file + ".beckon.bak", true);
        }
        else if (!add) return;

        object found;
        var hooks = settings.TryGetValue("hooks", out found) ? (Dictionary<string, object>)found : new Dictionary<string, object>();
        foreach (string name in hooks.Keys.ToList())
        {
            var groups = new ArrayList();
            foreach (Dictionary<string, object> group in (IEnumerable)hooks[name])
            {
                var list = ((IEnumerable)group["hooks"]).Cast<Dictionary<string, object>>().ToList();
                if (list.RemoveAll(IsOurs) > 0 && list.Count == 0) continue;
                group["hooks"] = list;
                groups.Add(group);
            }
            if (groups.Count == 0) hooks.Remove(name);
            else hooks[name] = groups;
        }

        if (add)
            foreach (string name in Events)
            {
                var hook = new Dictionary<string, object> { { "type", "command" }, { "command", Exe }, { "args", new[] { "hook" } }, { "timeout", 5 } };
                var group = new Dictionary<string, object> { { "hooks", new[] { hook } } };
                var groups = hooks.ContainsKey(name) ? (ArrayList)hooks[name] : new ArrayList();
                groups.Add(group);
                hooks[name] = groups;
            }

        if (hooks.Count > 0) settings["hooks"] = hooks;
        else settings.Remove("hooks");

        Directory.CreateDirectory(dir);
        var text = new StringBuilder();
        Pretty(text, settings, "");
        File.WriteAllText(file, text.Append('\n').ToString(), new UTF8Encoding(false));
    }

    static bool IsOurs(Dictionary<string, object> hook)
    {
        object command;
        return hook.TryGetValue("command", out command) && command != null
            && command.ToString().EndsWith("\\Beckon.exe", StringComparison.OrdinalIgnoreCase);
    }

    // The built-in serializer writes everything on one line, which is miserable to edit by hand.
    static void Pretty(StringBuilder to, object value, string indent)
    {
        string inner = indent + "  ";
        var map = value as IDictionary<string, object>;
        var list = value as IEnumerable;
        if (value is string) Quote(to, (string)value);
        else if (map != null)
        {
            to.Append('{');
            string comma = "";
            foreach (var pair in map)
            {
                to.Append(comma).Append('\n').Append(inner);
                Quote(to, pair.Key);
                to.Append(": ");
                Pretty(to, pair.Value, inner);
                comma = ",";
            }
            if (map.Count > 0) to.Append('\n').Append(indent);
            to.Append('}');
        }
        else if (list != null)
        {
            to.Append('[');
            string comma = "";
            foreach (object item in list)
            {
                to.Append(comma).Append('\n').Append(inner);
                Pretty(to, item, inner);
                comma = ",";
            }
            if (comma != "") to.Append('\n').Append(indent);
            to.Append(']');
        }
        else to.Append(new JavaScriptSerializer().Serialize(value));
    }

    static void Quote(StringBuilder to, string s)
    {
        to.Append('"');
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') to.Append('\\').Append(c);
            else if (c == '\n') to.Append("\\n");
            else if (c == '\r') to.Append("\\r");
            else if (c == '\t') to.Append("\\t");
            else if (c < ' ') to.Append("\\u").Append(((int)c).ToString("x4"));
            else to.Append(c);
        }
        to.Append('"');
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        string command = args.Length > 0 ? args[0] : "";
        bool quiet = args.Contains("--quiet");
        if (command == "hook")
        {
            // A status light must never block or fail Claude Code.
            try { Hook.Run(); } catch { }
            return;
        }

        bool installed = Process.GetCurrentProcess().MainModule.FileName.Equals(Setup.Exe, StringComparison.OrdinalIgnoreCase);
        if (command == "--uninstall")
        {
            if (quiet || Ask("Remove Beckon from this computer?")) Try(Setup.Uninstall, quiet, "Beckon has been removed.");
            return;
        }
        if (command == "--install" || !installed)
        {
            if (quiet || Ask("Install Beckon?\n\nIt adds a few hooks to your Claude Code settings and starts when you sign in."))
                Try(Setup.Install, quiet, "Beckon is running. It appears as soon as a Claude Code session does.");
            return;
        }

        // Only one island. During an update the old one may still be closing, so wait briefly.
        var only = new Mutex(false, "Beckon.Window");
        try { if (!only.WaitOne(3000)) return; } catch (AbandonedMutexException) { }
        new Application().Run(new Island());
        GC.KeepAlive(only);
    }

    static bool Ask(string question)
    {
        return MessageBox.Show(question, "Beckon", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    static void Try(Action action, bool quiet, string done)
    {
        try
        {
            action();
            if (!quiet) MessageBox.Show(done, "Beckon");
        }
        catch (Exception e)
        {
            Environment.ExitCode = 1;
            if (!quiet) MessageBox.Show("That didn't work: " + e.Message, "Beckon", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
