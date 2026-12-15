using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ClearDesk
{
    // 2.4.6: the Dock wakes QQ / WeChat only through their own tray icon (found by the shell's place for it), and never shows their hidden windows itself.
    internal static class V246Tests
    {
        public static void Rules(Action<bool, string> check)
        {
            // ---- matching the shell's place with a tray button
            var bar = new List<Rect> { new Rect(1503, 1032, 32, 48), new Rect(1535, 1032, 32, 48), new Rect(1631, 1032, 32, 48) };
            check(TrayIconLocator.Pick(new Rect(1631, 1032, 32, 48), bar) == 2 && TrayIconLocator.Pick(new Rect(1632.5, 1033, 31, 47), bar) == 2,
                "2.4.6 tray: the button at the shell's place is picked (small rounding differences allowed)");
            check(TrayIconLocator.Pick(new Rect(1471, 1032, 32, 48), bar) == -1 && TrayIconLocator.Pick(Rect.Empty, bar) == -1,
                "2.4.6 tray: a place where no icon button is (the 显示隐藏的图标 button) picks nothing");
            check(TrayIconLocator.Pick(new Rect(10, 10, 32, 48), new List<Rect> { new Rect(10, 10, 32, 48), new Rect(11, 11, 32, 48) }) == -2,
                "2.4.6 tray: two buttons at one place: never guess");
            check(!TrayIconLocator.Same(new Rect(0, 0, 32, 48), new Rect(0, 0, 40, 40)) && TrayIconLocator.Same(new Rect(1387, 935, 40, 40), new Rect(1387, 935, 40, 40)),
                "2.4.6 tray: a taskbar-sized place does not match a panel-sized button at the same corner");

            // ---- finding the icon: tray-like windows first, remembered afterwards
            var oldQuery = TrayIconLocator.Query; var oldWindows = TrayIconLocator.WindowsOf;
            try
            {
                var asked = new List<string>();
                var trayHost = (IntPtr)0x7FFE1001; var main = (IntPtr)0x7FFE1003; var helper = (IntPtr)0x7FFE1005;      // not real windows
                Rect? answer = new Rect(1631, 1032, 32, 48);
                TrayIconLocator.WindowsOf = pids => new List<KeyValuePair<IntPtr, string>> { new KeyValuePair<IntPtr, string>(main, "Chrome_WidgetWin_1"), new KeyValuePair<IntPtr, string>(trayHost, "Electron_NotifyIconHostWindow"), new KeyValuePair<IntPtr, string>(helper, "Chrome_WidgetWin_0") };
                TrayIconLocator.Query = (w, id) => { asked.Add(w.ToInt64().ToString("X") + ":" + id); return w == trayHost && id == 3 ? answer : null; };
                TrayIconLocator.Forget(); int scans = TrayIconLocator.Scans;
                var found = TrayIconLocator.Locate(new uint[] { 4242 });
                check(found.Count == 1 && found[0] == answer.Value && asked.First() == "7FFE1001:0" && asked.Count == 41 && TrayIconLocator.Scans == scans + 1,
                    "2.4.6 tray: the icon is found on the program's tray window (Electron_NotifyIconHostWindow, id 3) before any other window is asked (" + asked.Count + " questions)");
                asked.Clear();
                found = TrayIconLocator.Locate(new uint[] { 4242 });
                check(found.Count == 1 && asked.Count == 1 && TrayIconLocator.Scans == scans + 1, "2.4.6 tray: the next time one question is enough (the icon is remembered)");
                answer = null; asked.Clear();
                found = TrayIconLocator.Locate(new uint[] { 4242 });
                check(found.Count == 0 && TrayIconLocator.Scans == scans + 2 && asked.Count == 1 + 41 + 2 * 11, "2.4.6 tray: an icon that went away is searched for again, other windows only up to id 10 (" + asked.Count + ")");
                check(TrayIconLocator.Locate(new uint[0]).Count == 0, "2.4.6 tray: no process, no question");
            }
            finally { TrayIconLocator.Query = oldQuery; TrayIconLocator.WindowsOf = oldWindows; TrayIconLocator.Forget(); }

            // ---- resources (2.4.6)
            check(RunningApps.PollMs == 2000 && TrayPage234.IdleEvery * 2 == 30, "2.4.6 resources: the Dock's running apps are polled every 2 s (window events do the rest); the tray count every 30 s while its page is closed");
            BlinkRules(check);
        }

        /// <summary>2.4.6: when a tray icon counts as blinking (QQ in the tray has no other way to tell of a message).</summary>
        static void BlinkRules(Action<bool, string> check)
        {
            var calls = new List<string>();
            var t0 = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
            var qqPlace = new Rect(1631, 1032, 32, 48); var wechatPlace = new Rect(1599, 1032, 32, 48);
            Func<uint, IntPtr, Rect, DateTime, TrayBlink.Icon> icon = (pid, w, place, startedAt) => new TrayBlink.Icon { Window = w, Pid = pid, Exe = @"c:\program files\tencent\qqnt\qq.exe", Place = place, ProcessStarted = startedAt };
            var watcher = new TrayBlink.Watcher { Raise = (w, on) => { calls.Add(w.ToInt64().ToString("X") + (on ? "+" : "-")); return true; } };
            var qq = icon(22800, new IntPtr(0x30C52), qqPlace, t0.AddHours(-1));
            watcher.SetIcons(new[] { qq });
            Func<double, DateTime> at = sec => t0.AddSeconds(sec);

            watcher.OnPlace(qqPlace, at(0), 1, null); watcher.OnPlace(qqPlace, at(0.4), 1, null);
            watcher.Evaluate(at(5), 1, null);
            check(calls.Count == 0 && !qq.On, "2.4.6 tray blink: one or two icon changes (a tooltip update, the icon set again) are no alert");

            calls.Clear(); qq.Hits.Clear();
            for (int i = 0; i < 4; i++) watcher.OnPlace(qqPlace, at(10 + i * 0.25), 1, null);
            bool early = qq.On;
            watcher.OnPlace(qqPlace, at(11), 1, null);
            check(!early && qq.On && calls.SequenceEqual(new[] { "30C52+" }), "2.4.6 tray blink: four changes within a second are not enough; still changing after a second, QQ's icon is blinking → its alert is on, once");
            for (int i = 1; i <= 8; i++) watcher.OnPlace(qqPlace, at(11 + i * 0.5), 1, null);
            check(calls.Count == 1 && qq.On, "2.4.6 tray blink: more blinking does not raise it again");
            watcher.Evaluate(at(15 + 2.9), 1, null);
            bool stillOn = qq.On;
            watcher.Evaluate(at(15 + 3.1), 1, null);
            check(stillOn && !qq.On && calls.SequenceEqual(new[] { "30C52+", "30C52-" }), "2.4.6 tray blink: the alert ends 3 s after the icon stopped changing (the message was read)");

            calls.Clear(); qq.Hits.Clear();
            for (int i = 0; i < 4; i++) watcher.OnPlace(qqPlace, at(30 + i * 1.2), 1, null);
            check(qq.On, "2.4.6 tray blink: a slow blink (one change every 1.2 s) counts too");
            watcher.Evaluate(at(40), 1, null);

            calls.Clear(); qq.Hits.Clear();
            for (int i = 0; i < 12; i++) watcher.OnPlace(wechatPlace, at(50 + i * 0.25), 1, null);
            check(calls.Count == 0 && !qq.On && qq.Hits.Count == 0, "2.4.6 tray blink: the icon next to QQ's (WeChat, 32 px left) blinking says nothing about QQ");

            calls.Clear();
            for (int i = 0; i < 8; i++) watcher.OnPlace(qqPlace, at(60 + i * 0.3), 22800, null);
            bool front = qq.On;
            watcher.Evaluate(at(62.5), 999, @"c:\program files\tencent\qqnt\qq.exe");
            bool frontExe = qq.On;
            watcher.Evaluate(at(62.6), 999, @"c:\windows\explorer.exe");
            check(!front && !frontExe && qq.On, "2.4.6 tray blink: no alert while QQ is in front (same process or another QQ.exe process); it comes when QQ is not in front");

            watcher.SetIcons(new[] { icon(22800, new IntPtr(0x30C52), new Rect(1663, 1032, 32, 48), t0.AddHours(-1)) });
            check(watcher.Icons.Count == 1 && watcher.Icons[0] == qq && qq.On && qq.Place.X == 1663, "2.4.6 tray blink: the icon moving on the taskbar keeps its state and its new place is used");
            calls.Clear();
            watcher.SetIcons(new TrayBlink.Icon[0]);
            check(watcher.Icons.Count == 0 && calls.SequenceEqual(new[] { "30C52-" }), "2.4.6 tray blink: QQ quitting (its icon gone) ends its alert");

            calls.Clear();
            var young = icon(23000, new IntPtr(0x40000), qqPlace, at(70));
            watcher.SetIcons(new[] { young });
            for (int i = 0; i < 20; i++) watcher.OnPlace(qqPlace, at(75 + i * 0.25), 1, null);
            check(calls.Count == 0, "2.4.6 tray blink: no alert in the first 30 s of the program (QQ animates its icon while it signs in)");
            for (int i = 0; i < 6; i++) watcher.OnPlace(qqPlace, at(101 + i * 0.3), 1, null);
            check(calls.SequenceEqual(new[] { "40000+" }), "2.4.6 tray blink: after that its blinking counts");
            check(DockTrayWake.TrayProcessNames.Contains("QQ") && DockTrayWake.TrayProcessNames.Contains("Weixin") && DockTrayWake.TrayProcessNames.Contains("WeChat"),
                "2.4.6 tray blink: QQ and WeChat (both program names) are watched");
        }

        /// <summary>2.4.6: QQ closed to the tray (no Dock icon yet) blinks its tray icon: the alert reaches the Dock through Attention.Raise, the Dock
        /// gives QQ its icon and lights it; when the blinking stops the light goes out. A copy of the flash helper named QQ.exe plays QQ (its hidden
        /// window stands for QQ's tray icon window); the taskbar's events are fed in (a new test icon would sit in the hidden-icons panel).</summary>
        public static async Task TrayBlinkAlert(Action<bool, string> check)
        {
            var dock = Program.OpenWindows.OfType<DockWindow>().FirstOrDefault(d => !d.WasClosed);
            bool created = false;
            if (dock == null) { dock = new DockWindow(); Program.AddWindow(dock); created = true; await Task.Delay(500); }
            var monitor = dock.TestRunning; var oldPins = Program.S.Pins; bool oldAttention = Program.S.DockAttention;
            string folder = Path.Combine(Program.Base, "tray-alert-fixture", "QQ"); Directory.CreateDirectory(folder);
            string exe = Path.Combine(folder, "QQ.exe");
            File.Copy(Path.Combine(Program.Base, "ClearDesk.exe"), exe, true);
            File.Copy(Path.Combine(Program.Base, "ClearDesk.exe.config"), exe + ".config", true);
            string ctl = Path.Combine(folder, "blink-" + Guid.NewGuid().ToString("N") + ".ctl");
            Process p = null; var watcher = new TrayBlink.Watcher();
            Func<int> index = () => dock.TestEntries.FindIndex(e => e.Running != null && e.Running.InTray && string.Equals(e.Running.Identity.Exe, AppIdentity.Normalize(exe), StringComparison.OrdinalIgnoreCase));
            try
            {
                Program.S.Pins = new List<string>(); Program.S.DockAttention = true;
                p = Process.Start(new ProcessStartInfo(exe, "--flash-helper \"QQ\" \"" + ctl + "\" 60") { UseShellExecute = false });
                check(await V233Tests.Until(() => File.Exists(ctl + ".ready"), 10000), "2.4.6 tray blink live: the QQ stand-in is up");
                var hwnd = new IntPtr(long.Parse(File.ReadAllText(ctl + ".ready").Trim()));
                File.AppendAllText(ctl, "hide" + Environment.NewLine);
                await V233Tests.Until(() => !Native.IsWindowVisible(hwnd), 3000);
                monitor.TestForgetResidents(); await monitor.RequestRefresh(); dock.Rebuild(); await Task.Delay(300);
                check(index() < 0, "2.4.6 tray blink live: QQ is in the tray and the Dock has no icon for it");
                var place = new Rect(1631, 1032, 32, 48); var now = DateTime.UtcNow;
                watcher.SetIcons(new[] { new TrayBlink.Icon { Window = hwnd, Pid = (uint)p.Id, Exe = AppIdentity.Normalize(exe), Place = place, ProcessStarted = now.AddMinutes(-5) } });
                int adopted = monitor.Adopted;
                for (int i = 0; i < 6; i++) watcher.OnPlace(place, now.AddSeconds(i * 0.3), 1, null);
                bool shown = await V233Tests.Until(() => { int i = index(); return i >= 0 && dock.ItemAttention(i); }, 8000);
                check(shown && monitor.Adopted == adopted + 1, "2.4.6 tray blink live: QQ's blinking tray icon gives it a Dock icon, and the icon shows the alert (bounces and glows)");
                watcher.Evaluate(now.AddSeconds(1.5 + 3.5), 1, null);
                check(await V233Tests.Until(() => { int i = index(); return i >= 0 && !dock.ItemAttention(i); }, 4000), "2.4.6 tray blink live: when the blinking stops the alert goes out, the icon stays (QQ still runs in the tray)");
                File.AppendAllText(ctl, "exit" + Environment.NewLine);
                check(p.WaitForExit(6000) && await V233Tests.Until(() => { monitor.Refresh(); dock.Rebuild(); return index() < 0; }, 6000), "2.4.6 tray blink live: when QQ exits its Dock icon goes away");
            }
            finally
            {
                watcher.Off();
                try { if (p != null && !p.HasExited) p.Kill(); } catch { }
                Attention.Clear();
                Program.S.Pins = oldPins; Program.S.DockAttention = oldAttention; dock.Rebuild();
                try { File.Delete(ctl); File.Delete(ctl + ".ready"); } catch { }
                if (created) dock.Close();
            }
        }

        /// <summary>2.4.6: WeChat already in the tray when ClearDesk started (so the Dock never saw its window) flashes its hidden window on a new
        /// message: the Dock gives it its icon and the alert shows on it. A copy of the flash helper named Weixin.exe plays WeChat.</summary>
        public static async Task TrayAlert(Action<bool, string> check)
        {
            var dock = Program.OpenWindows.OfType<DockWindow>().FirstOrDefault(d => !d.WasClosed);
            bool created = false;
            if (dock == null) { dock = new DockWindow(); Program.AddWindow(dock); created = true; await Task.Delay(500); }
            var monitor = dock.TestRunning; var oldPins = Program.S.Pins; bool oldAttention = Program.S.DockAttention;
            string folder = Path.Combine(Program.Base, "tray-alert-fixture", "Weixin"); Directory.CreateDirectory(folder);
            string exe = Path.Combine(folder, "Weixin.exe");
            File.Copy(Path.Combine(Program.Base, "ClearDesk.exe"), exe, true);
            File.Copy(Path.Combine(Program.Base, "ClearDesk.exe.config"), exe + ".config", true);
            string ctl = Path.Combine(folder, "alert-" + Guid.NewGuid().ToString("N") + ".ctl");
            Process p = null; bool startedHook = false;
            Func<int> index = () => dock.TestEntries.FindIndex(e => e.Running != null && e.Running.InTray && string.Equals(e.Running.Identity.Exe, AppIdentity.Normalize(exe), StringComparison.OrdinalIgnoreCase));
            try
            {
                Program.S.Pins = new List<string>(); Program.S.DockAttention = true;
                p = Process.Start(new ProcessStartInfo(exe, "--flash-helper \"微信\" \"" + ctl + "\" 60") { UseShellExecute = false });
                check(await V233Tests.Until(() => File.Exists(ctl + ".ready"), 10000), "2.4.6 tray alert: the WeChat stand-in is up");
                var hwnd = new IntPtr(long.Parse(File.ReadAllText(ctl + ".ready").Trim()));
                File.AppendAllText(ctl, "hide" + Environment.NewLine);
                await V233Tests.Until(() => !Native.IsWindowVisible(hwnd), 3000);
                monitor.TestForgetResidents(); await monitor.RequestRefresh(); dock.Rebuild(); await Task.Delay(300);
                check(!Native.IsWindowVisible(hwnd) && index() < 0, "2.4.6 tray alert: WeChat is in the tray and the Dock has no icon for it (ClearDesk started after it went there)");
                startedHook = Attention.Start();
                int adopted = monitor.Adopted;
                File.AppendAllText(ctl, "flash" + Environment.NewLine);
                bool shown = await V233Tests.Until(() => { int i = index(); return i >= 0 && dock.ItemAttention(i); }, 8000);
                check(shown && monitor.Adopted == adopted + 1, "2.4.6 tray alert: WeChat flashing from the tray gets a Dock icon, and the icon shows the alert");
                File.AppendAllText(ctl, "exit" + Environment.NewLine);
                check(p.WaitForExit(6000) && await V233Tests.Until(() => { monitor.Refresh(); dock.Rebuild(); return index() < 0; }, 6000), "2.4.6 tray alert: when WeChat exits its Dock icon goes away");
            }
            finally
            {
                try { if (p != null && !p.HasExited) p.Kill(); } catch { }
                if (startedHook) Attention.Stop();
                Attention.Clear();
                Program.S.Pins = oldPins; Program.S.DockAttention = oldAttention; dock.Rebuild();
                try { File.Delete(ctl); File.Delete(ctl + ".ready"); } catch { }
                if (created) dock.Close();
            }
        }

        /// <summary>2.4.6: smoothness and resources, live (needs the dispatcher running).</summary>
        public static async Task Smooth(Action<bool, string> check)
        {
            // ---- frame clock
            int calls = 0; var times = new List<long>();
            Func<bool> step = () => { times.Add(Stopwatch.GetTimestamp()); return ++calls < 30; };
            FrameClock.Run(step); FrameClock.Run(step);
            bool busyWhileMoving = MemoryTrim.Busy();
            for (int i = 0; i < 60 && FrameClock.Running(step); i++) await Task.Delay(50);
            var gaps = times.Skip(1).Select((t, i) => (t - times[i]) * 1000.0 / Stopwatch.Frequency).OrderBy(g => g).ToList();
            double median = gaps.Count > 0 ? gaps[gaps.Count / 2] : 0;
            check(calls == 30 && !FrameClock.Running(step), "2.4.6 frame clock: a step runs once per frame until it is done, also when added twice (" + calls + " calls)");
            check(median >= 4 && median <= 40, "2.4.6 frame clock: steps come at the screen's pace (median " + median.ToString("0.0") + " ms)");
            check(busyWhileMoving, "2.4.6 memory trim waits while something slides");

            // ---- one recycle-bin answer for all organizers
            var oldFull = SystemItems.RecycleBinFull; int asked = 0; bool? changedTo = null;
            Action<bool> changed = v => changedTo = v;
            RecycleBinWatch.Changed += changed;
            try
            {
                SystemItems.RecycleBinFull = () => { System.Threading.Interlocked.Increment(ref asked); return true; };
                RecycleBinWatch.Reset();
                var first = RecycleBinWatch.Request(); var second = RecycleBinWatch.Request();
                for (int i = 0; i < 40 && changedTo == null; i++) await Task.Delay(25);
                check(first == null && second == null && asked == 1 && changedTo == true && RecycleBinWatch.Request() == true && asked == 1,
                    "2.4.6 recycle bin: asked once (off the UI thread) however many organizers want it; the answer arrives on the UI thread (" + asked + ")");
                RecycleBinWatch.Invalidate();
                SystemItems.RecycleBinFull = () => { System.Threading.Interlocked.Increment(ref asked); return false; };
                RecycleBinWatch.Request();
                for (int i = 0; i < 40 && changedTo != false; i++) await Task.Delay(25);
                check(asked == 2 && changedTo == false, "2.4.6 recycle bin: after a change it asks again");

                SystemItems.RecycleBinFull = SystemItems.ShellRecycleBinFull;
                RecycleBinWatch.Reset();
                RecycleBinWatch.Request();
                for (int i = 0; i < 80 && RecycleBinWatch.Request() == null; i++) await Task.Delay(25);
                string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
                int folders = DriveInfo.GetDrives().Count(d => { try { return d.DriveType == DriveType.Fixed && d.IsReady && Directory.Exists(Path.Combine(d.RootDirectory.FullName, "$Recycle.Bin", sid)); } catch { return false; } });
                int before = RecycleBinWatch.Queries;
                for (int i = 0; i < 5; i++) { RecycleBinWatch.Request(); await Task.Delay(20); }
                check(RecycleBinWatch.Watched == folders && (folders == 0 || RecycleBinWatch.Queries == before),
                    "2.4.6 recycle bin: the user's recycle-bin folders are watched (" + folders + "), so nothing is asked again while they do not change");
            }
            finally { SystemItems.RecycleBinFull = oldFull; RecycleBinWatch.Changed -= changed; RecycleBinWatch.Reset(); }

            // ---- the Dock sees a new window at once (window event), not at the next poll
            using (var running = new RunningApps())
            {
                running.Start();
                await running.RequestRefresh(); await Task.Delay(300);
                int scans = running.EventScans;
                using (var child = Process.Start(new ProcessStartInfo(Path.Combine(Program.Base, "ClearDesk.exe"), "--dock-fixture") { UseShellExecute = false }))
                {
                    string marker = DockBehaviorTest.FixtureHandleFile(child.Id);
                    try
                    {
                        for (int i = 0; i < 100 && !File.Exists(marker); i++) await Task.Delay(50);
                        var handle = File.Exists(marker) ? new IntPtr(long.Parse(File.ReadAllText(marker))) : IntPtr.Zero;
                        var watch = Stopwatch.StartNew();
                        while (watch.ElapsedMilliseconds < 1500 && !running.Apps.Any(a => a.Windows.Contains(handle))) await Task.Delay(25);
                        check(handle != IntPtr.Zero && running.Apps.Any(a => a.Windows.Contains(handle)) && running.EventScans > scans,
                            "2.4.6 Dock: a new program window is picked up through a window event (" + (running.EventScans - scans) + " event scans), not only by the 2 s poll");
                        Native.PostMessage(handle, 0x10, IntPtr.Zero, IntPtr.Zero);
                        watch.Restart(); int eventsBefore = running.EventScans;
                        while (watch.ElapsedMilliseconds < 1500 && running.Apps.Any(a => a.Windows.Contains(handle))) await Task.Delay(25);
                        check(!running.Apps.Any(a => a.Windows.Contains(handle)) && running.EventScans > eventsBefore,
                            "2.4.6 Dock: a closed window disappears through a window event (" + watch.ElapsedMilliseconds + " ms)");
                    }
                    finally { if (!child.WaitForExit(3000)) try { child.Kill(); } catch { } try { File.Delete(marker); } catch { } }
                }
            }
        }

        static AppIdentity Identity(string exe) { return new AppIdentity { Key = exe, Exe = AppIdentity.Normalize(exe), LaunchPath = exe }; }

        /// <summary>A real nameless tray icon of a process called QQ.exe: the Dock finds it by place (on the taskbar or in the hidden-icons panel) and
        /// clicks it; the window is shown by the program itself.</summary>
        public static async Task Run(Action<bool, string> check)
        {
            string folder = Path.Combine(Program.Base, "tray-icon-fixture", "QQ");
            Directory.CreateDirectory(folder);
            string exe = Path.Combine(folder, "QQ.exe");
            File.Copy(Path.Combine(Program.Base, "ClearDesk.exe"), exe, true);
            File.Copy(Path.Combine(Program.Base, "ClearDesk.exe.config"), exe + ".config", true);
            using (var child = Process.Start(new ProcessStartInfo(exe, "--dock-fixture --tray-resident-fixture --tray-icon-fixture") { UseShellExecute = false }))
            {
                string marker = Path.Combine(folder, "dock-fixture-" + child.Id + ".hwnd");
                try
                {
                    for (int i = 0; i < 80 && !File.Exists(marker); i++) await Task.Delay(50);
                    check(File.Exists(marker), "2.4.6 tray fixture (QQ.exe with a nameless tray icon) started");
                    var main = new IntPtr(long.Parse(File.ReadAllText(marker)));
                    Native.PostMessage(main, 0x10, IntPtr.Zero, IntPtr.Zero);      // close: the fixture hides itself, like QQ
                    for (int i = 0; i < 40 && Native.IsWindowVisible(main); i++) await Task.Delay(50);
                    check(!Native.IsWindowVisible(main), "2.4.6 tray fixture closed to the tray");

                    List<Rect> places = null;
                    for (int i = 0; i < 40; i++) { places = TrayIconLocator.Locate(new[] { (uint)child.Id }); if (places.Count == 1) break; await Task.Delay(100); }
                    check(places != null && places.Count == 1, "2.4.6 the shell tells where the fixture's tray icon is (" + (places != null && places.Count > 0 ? places[0].ToString() : "nothing") + ")");

                    var entry = new DockEntry { Identity = Identity(exe), PinPath = exe };
                    int onBar = TrayAccess.LocatedOnBar, inPanel = TrayAccess.LocatedInPanel;
                    var result = await Task.Run(() => DockTrayWake.TryWake(entry, null));
                    await Task.Delay(150);
                    check(result == TrayWakeResult.Woken && Native.IsWindowVisible(main) && File.Exists(marker + ".shown")
                        && TrayAccess.LocatedOnBar + TrayAccess.LocatedInPanel == onBar + inPanel + 1,
                        "2.4.6 Dock: a nameless tray icon is found by place " + (TrayAccess.LocatedInPanel > inPanel ? "in the hidden-icons panel" : "on the taskbar") + " and clicked; the program shows its own window (" + result + ")");
                    try { TrayAccess.CloseFlyout(); } catch { }
                }
                finally
                {
                    try { File.WriteAllText(marker + ".quit", "quit"); } catch { }
                    if (!child.WaitForExit(3000)) try { child.Kill(); } catch { }
                }
            }
        }
    }
}
