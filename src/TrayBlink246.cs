using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace ClearDesk
{
    /// <summary>2.4.6: QQ closed to the tray tells of a new message only by blinking its notification icon. QQNT sends no taskbar flash
    /// (HSHELL_FLASH) while its window is closed, so the 2.3.3 Dock alert never heard of it. Each time a program changes its icon the Windows 11
    /// taskbar raises EVENT_OBJECT_NAMECHANGE for that icon's button, also while 完全隐藏任务栏 keeps the taskbar out of sight, and a blinking icon
    /// does that several times a second for as long as it blinks. This watches those events at the places of the QQ / WeChat icons (asked from
    /// the shell, see TrayIconLocator) and lights their Dock item while they blink. Only icons shown on the taskbar itself: an icon inside the
    /// 「显示隐藏的图标」 panel raises the events too, but the closed panel gives no place that tells whose icon it is.
    /// Everything runs on its own thread; the UI thread only hears Attention.Changed.</summary>
    internal static class TrayBlink
    {
        internal sealed class Icon
        {
            internal IntPtr Window; internal uint Pid; internal string Exe; internal Rect Place; internal DateTime ProcessStarted;
            internal readonly Queue<DateTime> Hits = new Queue<DateTime>();
            internal bool On;
        }

        internal const int StartHits = 4;
        internal static readonly TimeSpan StartWithin = TimeSpan.FromSeconds(5), MinSpread = TimeSpan.FromSeconds(1),
            Quiet = TimeSpan.FromSeconds(3), Young = TimeSpan.FromSeconds(30);

        /// <summary>The rule, on the caller's clock. Blinking: at least 4 picture changes within 5 s, spread over at least 1 s (a tooltip update, or an
        /// icon set twice, is not blinking), and still changing (the last one at most 3 s ago). Once on it stays on until the icon has been quiet for 3 s.
        /// Never in the first 30 s of the program (QQ animates its icon while it signs in).</summary>
        internal static bool Blinking(Icon icon, DateTime now)
        {
            while (icon.Hits.Count > 0 && now - icon.Hits.Peek() > StartWithin) icon.Hits.Dequeue();
            if (icon.Hits.Count == 0) return false;
            if (icon.ProcessStarted != DateTime.MinValue && now - icon.ProcessStarted < Young) return false;
            DateTime last = icon.Hits.Last();
            if (now - last > Quiet) return false;
            return icon.On || (icon.Hits.Count >= StartHits && last - icon.Hits.Peek() >= MinSpread);
        }

        /// <summary>The icons and their state. The live one lives on the blink thread; tests make their own and drive it on theirs.</summary>
        internal sealed class Watcher
        {
            internal readonly List<Icon> Icons = new List<Icon>();
            internal Func<IntPtr, bool, bool> Raise = Attention.Raise;
            internal int Hits;

            /// <summary>The icons found now; an icon seen before (same window and process) keeps its state, an icon gone is turned off.</summary>
            internal void SetIcons(IList<Icon> found)
            {
                var keep = new List<Icon>();
                foreach (var f in found)
                {
                    var old = Icons.FirstOrDefault(i => i.Window == f.Window && i.Pid == f.Pid);
                    if (old != null) { old.Place = f.Place; if (!keep.Contains(old)) keep.Add(old); } else keep.Add(f);
                }
                foreach (var gone in Icons.Where(i => !keep.Contains(i) && i.On).ToList()) { gone.On = false; Raise(gone.Window, false); }
                Icons.Clear(); Icons.AddRange(keep);
            }

            /// <summary>The taskbar button at this place changed its name (its program changed the icon). True when it is a watched icon.</summary>
            internal bool OnPlace(Rect place, DateTime now, uint foregroundPid, string foregroundExe)
            {
                bool any = false;
                foreach (var icon in Icons)
                    if (TrayIconLocator.Same(icon.Place, place)) { icon.Hits.Enqueue(now); while (icon.Hits.Count > 32) icon.Hits.Dequeue(); Hits++; any = true; }
                if (any) Evaluate(now, foregroundPid, foregroundExe);
                return any;
            }

            /// <summary>Turns each icon's alert on or off. While the program is in front (the user is looking at it) there is no alert.</summary>
            internal void Evaluate(DateTime now, uint foregroundPid, string foregroundExe)
            {
                foreach (var icon in Icons)
                {
                    bool front = foregroundPid != 0 && (foregroundPid == icon.Pid
                        || (!string.IsNullOrEmpty(foregroundExe) && string.Equals(foregroundExe, icon.Exe, StringComparison.OrdinalIgnoreCase)));
                    bool want = Blinking(icon, now) && !front;
                    if (want == icon.On) continue;
                    icon.On = want; Raise(icon.Window, want);
                }
            }

            internal void Off() { foreach (var icon in Icons.Where(i => i.On).ToList()) { icon.On = false; Raise(icon.Window, false); } }
        }

        // ---- the live watcher: its own thread with a message loop (out-of-context window events arrive through it)
        [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public UIntPtr wParam; public IntPtr lParam; public uint time; public int x, y; }
        [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
        [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, uint msg, UIntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern UIntPtr SetTimer(IntPtr h, UIntPtr id, uint ms, IntPtr proc);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string title);
        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
        [DllImport("oleacc.dll")] static extern int AccessibleObjectFromEvent(IntPtr hwnd, int idObject, int idChild,
            [MarshalAs(UnmanagedType.Interface)] out Accessibility.IAccessible acc, [MarshalAs(UnmanagedType.Struct)] out object child);
        const uint WM_TIMER = 0x113, WM_QUIT = 0x12, EVENT_OBJECT_NAMECHANGE = 0x800C, WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;

        static readonly Watcher live = new Watcher();
        static Thread thread; static uint threadId;
        static IntPtr hook, taskbar; static uint explorerPid;
        static Native.EventProc proc;
        static int ticks; static uint lastForeground; static string lastForegroundExe;
        internal static int Events, Placed;      // diagnostics: taskbar name changes heard / resolved to a place
        internal static bool Running { get { return thread != null; } }
        internal static int Watched { get { lock (live) return live.Icons.Count; } }

        static bool diag;
        /// <summary>ClearDesk.exe --tray-blink-diag [seconds] [file]: runs the watcher alone for a while and writes which QQ / WeChat icons it watches,
        /// what it heard and when an alert would go on or off (program file names and places only, never names or titles). Changes nothing, opens no window.</summary>
        internal static void RunDiag(string[] args)
        {
            int seconds = 30; if (args.Length > 1) int.TryParse(args[1], out seconds);
            string path = args.Length > 2 ? args[2] : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cd246-tray-blink-diag.txt");
            var lines = new List<string>(); var sw = System.Diagnostics.Stopwatch.StartNew();
            Action<string> say = s => { lock (lines) lines.Add(sw.Elapsed.TotalSeconds.ToString("0.0").PadLeft(6) + " s  " + s); };
            diag = true;
            live.Raise = (w, on) =>
            {
                var i = live.Icons.FirstOrDefault(x => x.Window == w);
                say((on ? "ALERT ON   " : "alert off  ") + (i == null ? "?" : System.IO.Path.GetFileName(i.Exe) + " pid " + i.Pid + " at " + i.Place.X + "," + i.Place.Y));
                return true;
            };
            Start();
            Thread.Sleep(1500);
            lock (live) foreach (var i in live.Icons) say("watching " + System.IO.Path.GetFileName(i.Exe) + " pid " + i.Pid + " icon at " + i.Place.X + "," + i.Place.Y + " " + i.Place.Width + "x" + i.Place.Height);
            if (Watched == 0) say("no QQ / WeChat icon on the taskbar (not running, or its icon is inside the hidden-icons panel)");
            Thread.Sleep(Math.Max(0, seconds * 1000 - 1500));
            int hits; lock (live) hits = live.Hits;
            say("taskbar name changes heard " + Events + ", with a place " + Placed + ", at a watched icon " + hits);
            Stop();
            lock (lines) System.IO.File.WriteAllLines(path, lines, new System.Text.UTF8Encoding(false));
        }

        internal static void Start()
        {
            if (thread != null) return;
            thread = new Thread(Run) { IsBackground = true, Name = "ClearDesk tray blink" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        internal static void Stop()
        {
            var t = thread; if (t == null) return;
            thread = null;
            if (threadId != 0) PostThreadMessage(threadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
            try { t.Join(1500); } catch { }
        }

        static void Run()
        {
            try
            {
                try { SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }       // shell places and button places both in physical pixels
                threadId = GetCurrentThreadId();
                proc = OnEvent;
                SetTimer(IntPtr.Zero, UIntPtr.Zero, 500, IntPtr.Zero);
                Tick();
                MSG m;
                while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0)
                    if (m.message == WM_TIMER && m.hwnd == IntPtr.Zero) Tick();
            }
            catch (Exception e) { Program.Log(e); }
            finally
            {
                Unhook();
                lock (live) live.Off();
                threadId = 0;
            }
        }

        static void Unhook() { if (hook != IntPtr.Zero) { Native.UnhookWinEvent(hook); hook = IntPtr.Zero; } }

        static void Tick()
        {
            try
            {
                bool enabled = diag || (Program.S != null && Program.S.DockAttention);
                if (!enabled) { lock (live) { live.Off(); live.SetIcons(new Icon[0]); } Unhook(); return; }
                if (ticks++ % 10 == 0) Refresh();         // every 5 s: which QQ / WeChat icons are on the taskbar, and where
                uint fg; string fgExe; Foreground(out fg, out fgExe);
                lock (live) live.Evaluate(DateTime.UtcNow, fg, fgExe);
            }
            catch (Exception e) { Program.Log(e); }
        }

        static void Foreground(out uint pid, out string exe)
        {
            pid = 0; Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
            if (pid != lastForeground) { lastForeground = pid; lastForegroundExe = pid == 0 ? null : ProcessTree.ExeOf(pid); }
            exe = lastForegroundExe;
        }

        // QQ runs as several processes and one of them owns the icon: the others are searched again only every 30 s (a search lists windows)
        static readonly Dictionary<uint, DateTime> noIcon = new Dictionary<uint, DateTime>();
        static readonly Dictionary<uint, DateTime> started = new Dictionary<uint, DateTime>();

        static void Refresh()
        {
            var found = new List<Icon>(); var now = DateTime.UtcNow;
            var processes = ProcessTree.Named(DockTrayWake.TrayProcessNames);
            foreach (var p in processes)
            {
                DateTime searched;
                if (noIcon.TryGetValue(p.Key, out searched) && now - searched < TimeSpan.FromSeconds(30)) continue;
                var icons = TrayIconLocator.LocateIcons(new[] { p.Key });
                if (icons.Count == 0) { noIcon[p.Key] = now; continue; }
                noIcon.Remove(p.Key);
                DateTime start; if (!started.TryGetValue(p.Key, out start)) started[p.Key] = start = ProcessTree.StartedUtc(p.Key);
                foreach (var icon in icons)
                    found.Add(new Icon { Window = icon.Key, Pid = p.Key, Exe = p.Value, Place = icon.Value, ProcessStarted = start });
            }
            var alive = new HashSet<uint>(processes.Select(p => p.Key));
            foreach (var gone in noIcon.Keys.Where(k => !alive.Contains(k)).ToList()) noIcon.Remove(gone);
            foreach (var gone in started.Keys.Where(k => !alive.Contains(k)).ToList()) started.Remove(gone);
            lock (live) live.SetIcons(found);

            // the taskbar (explorer restarts get a new one): hook its process only while there is an icon to watch
            IntPtr bar = FindWindowW("Shell_TrayWnd", null); uint pid = 0;
            if (bar != IntPtr.Zero) Native.GetWindowThreadProcessId(bar, out pid);
            if (found.Count == 0 || pid == 0) { Unhook(); taskbar = bar; return; }
            if (hook != IntPtr.Zero && pid == explorerPid) { taskbar = bar; return; }
            Unhook();
            taskbar = bar; explorerPid = pid;
            hook = Native.SetWinEventHook(EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, proc, pid, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }

        static void OnEvent(IntPtr h, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time)
        {
            try
            {
                Events++;
                if (hwnd == IntPtr.Zero || GetAncestor(hwnd, 2) != taskbar) return;      // GA_ROOT: the main taskbar holds the icons
                lock (live) if (live.Icons.Count == 0) return;
                Accessibility.IAccessible acc; object item;
                if (AccessibleObjectFromEvent(hwnd, obj, child, out acc, out item) != 0 || acc == null) return;
                int x, y, w, ht;
                try { acc.accLocation(out x, out y, out w, out ht, item); } finally { Marshal.ReleaseComObject(acc); }
                if (w <= 0 || ht <= 0) return;
                Placed++;
                uint fg; string fgExe; Foreground(out fg, out fgExe);
                lock (live) live.OnPlace(new Rect(x, y, w, ht), DateTime.UtcNow, fg, fgExe);
            }
            catch { }       // the button went away while asking: nothing to do
        }
    }
}
