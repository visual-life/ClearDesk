using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace ClearDesk
{
    /// <summary>2.4.6: finds a program's own notification icon by asking the shell where it is (Shell_NotifyIconGetRect with the window and id the
    /// program registered the icon with). This needs no tooltip and no picture, and it works while 完全隐藏任务栏 keeps the taskbar off screen:
    /// QQNT's icon has no name, so before 2.4.6 the Dock could only recognise it from a screen copy, which fails while the taskbar is hidden.
    /// The answer is the icon's place on the taskbar, its place in the open 「显示隐藏的图标」 panel, or (panel closed) the place of that panel's button.</summary>
    internal static class TrayIconLocator
    {
        [StructLayout(LayoutKind.Sequential)] struct NOTIFYICONIDENTIFIER { public uint cbSize; public IntPtr hWnd; public uint uID; public Guid guidItem; }
        [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER id, out Native.RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);

        internal const uint MaxId = 40, MaxIdOther = 10;
        /// <summary>Tests: answers for (window, id) instead of the shell.</summary>
        internal static Func<IntPtr, uint, Rect?> Query = ShellQuery;
        /// <summary>Tests: the windows of a process (top-level and message-only) with their class names.</summary>
        internal static Func<ICollection<uint>, List<KeyValuePair<IntPtr, string>>> WindowsOf = ProcessWindows;
        internal static int Scans;      // tests / diagnostics: full searches (a remembered icon is checked first)

        // icons found earlier, per process: checking them again is one call each instead of a search
        static readonly Dictionary<uint, List<KeyValuePair<IntPtr, uint>>> known = new Dictionary<uint, List<KeyValuePair<IntPtr, uint>>>();

        static Rect? ShellQuery(IntPtr window, uint id)
        {
            var nid = new NOTIFYICONIDENTIFIER { cbSize = (uint)Marshal.SizeOf(typeof(NOTIFYICONIDENTIFIER)), hWnd = window, uID = id };
            Native.RECT r;
            if (Shell_NotifyIconGetRect(ref nid, out r) != 0 || r.R <= r.L || r.B <= r.T) return null;
            return new Rect(r.L, r.T, r.R - r.L, r.B - r.T);
        }

        static List<KeyValuePair<IntPtr, string>> ProcessWindows(ICollection<uint> pids)
        {
            var found = new List<KeyValuePair<IntPtr, string>>();
            Native.EnumWindows((h, unused) =>
            {
                uint pid; Native.GetWindowThreadProcessId(h, out pid);
                if (pids.Contains(pid)) found.Add(new KeyValuePair<IntPtr, string>(h, Native.Class(h)));
                return true;
            }, IntPtr.Zero);
            // tray icons are often owned by a message-only window, which EnumWindows does not list
            IntPtr m = IntPtr.Zero, HWND_MESSAGE = new IntPtr(-3);
            for (int i = 0; i < 4096 && (m = FindWindowEx(HWND_MESSAGE, m, null, null)) != IntPtr.Zero; i++)
            {
                uint pid; Native.GetWindowThreadProcessId(m, out pid);
                if (pids.Contains(pid)) found.Add(new KeyValuePair<IntPtr, string>(m, Native.Class(m)));
            }
            return found;
        }

        internal static void Forget() { lock (known) known.Clear(); }

        /// <summary>Where the shell shows the notification icons of these processes, right now. Empty when it knows none.</summary>
        internal static List<Rect> Locate(ICollection<uint> pids) { return LocateIcons(pids).Select(i => i.Value).ToList(); }

        /// <summary>Like Locate, with the window each icon belongs to (2.4.6 TrayBlink).</summary>
        internal static List<KeyValuePair<IntPtr, Rect>> LocateIcons(ICollection<uint> pids)
        {
            var rects = new List<KeyValuePair<IntPtr, Rect>>();
            if (pids == null || pids.Count == 0) return rects;
            lock (known)
            {
                // 1. icons found before (same window, same id)
                bool stale = false;
                foreach (uint pid in pids)
                {
                    List<KeyValuePair<IntPtr, uint>> icons;
                    if (!known.TryGetValue(pid, out icons)) { stale = true; continue; }
                    foreach (var icon in icons)
                    {
                        var r = Query(icon.Key, icon.Value);
                        if (r.HasValue) rects.Add(new KeyValuePair<IntPtr, Rect>(icon.Key, r.Value)); else stale = true;
                    }
                }
                if (!stale && rects.Count > 0) return rects;

                // 2. search: windows whose class says tray / notify first (Electron_NotifyIconHostWindow, Qt…TrayIconMessageWindowClass), every id up to 40;
                //    then the program's other windows, ids up to 10
                Scans++; rects.Clear();
                foreach (uint pid in pids) known.Remove(pid);
                var windows = WindowsOf(pids);
                Func<string, bool> trayLike = c => c != null && (c.IndexOf("notify", StringComparison.OrdinalIgnoreCase) >= 0 || c.IndexOf("tray", StringComparison.OrdinalIgnoreCase) >= 0);
                foreach (var pass in new[] { true, false })
                {
                    foreach (var w in windows.Where(w => trayLike(w.Value) == pass))
                        for (uint id = 0; id <= (pass ? MaxId : MaxIdOther); id++)
                        {
                            var r = Query(w.Key, id);
                            if (!r.HasValue) continue;
                            rects.Add(new KeyValuePair<IntPtr, Rect>(w.Key, r.Value));
                            uint pid; Native.GetWindowThreadProcessId(w.Key, out pid);
                            if (pid == 0) pid = pids.First();
                            List<KeyValuePair<IntPtr, uint>> list;
                            if (!known.TryGetValue(pid, out list)) known[pid] = list = new List<KeyValuePair<IntPtr, uint>>();
                            list.Add(new KeyValuePair<IntPtr, uint>(w.Key, id));
                        }
                    if (rects.Count > 0) break;
                }
                return rects;
            }
        }

        /// <summary>The one button that sits where the shell shows the icon. -1: none there; -2: more than one (never guess).</summary>
        internal static int Pick(Rect icon, IList<Rect> buttons)
        {
            int found = -1;
            for (int i = 0; i < buttons.Count; i++)
            {
                if (!Same(icon, buttons[i])) continue;
                if (found >= 0) return -2;
                found = i;
            }
            return found;
        }

        /// <summary>Same place: centres within 4 px and sizes within 6 px (the shell and UI Automation round differently).</summary>
        internal static bool Same(Rect a, Rect b)
        {
            if (a.IsEmpty || b.IsEmpty) return false;
            double ax = a.X + a.Width / 2, ay = a.Y + a.Height / 2, bx = b.X + b.Width / 2, by = b.Y + b.Height / 2;
            return Math.Abs(ax - bx) <= 4 && Math.Abs(ay - by) <= 4 && Math.Abs(a.Width - b.Width) <= 6 && Math.Abs(a.Height - b.Height) <= 6;
        }
    }
}
