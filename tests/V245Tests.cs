using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace ClearDesk
{
    // 2.4.5: organizer references that are gone, moving references between organizers, 自动归纳, organizer resizing on any monitor,
    // the logon task for 开机自启动, and the calmer polling of 完全隐藏任务栏 and the Dock.
    internal static class V245Tests
    {
        static bool Same(IList<string> a, params string[] b) { return a.Count == b.Length && a.Zip(b, (x, y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase)).All(x => x); }

        /// <summary>A LogonTask that lives in memory (tests never touch the real Task Scheduler here).</summary>
        sealed class FakeTask : LogonTask
        {
            internal string Exe, Args; internal bool Exists, Enabled = true, Fail; internal int Writes, Deletes;
            internal FakeTask() : base("ClearDesk-Test") { }
            internal override bool Read(out string exe, out string arguments, out bool enabled) { exe = Exe; arguments = Args; enabled = Enabled; return Exists; }
            internal override bool Write(string exe, string arguments, string folder) { Writes++; if (Fail) return false; Exe = exe; Args = arguments; Exists = true; Enabled = true; return true; }
            internal override void Delete() { Deletes++; Exists = false; Exe = Args = null; }
        }

        public static void Rules(Action<bool, string> check)
        {
            var oldFile = OrganizerRefs.FileExists; var oldDir = OrganizerRefs.DirectoryExists; var oldTarget = OrganizerRefs.ReadShortcutTarget;
            try
            {
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Users\a\Desktop\here.docx", @"C:\Users\a\Desktop\Foo.lnk", @"C:\Users\a\Desktop\Bar.lnk", @"C:\Users\a\Desktop\Store.lnk", @"C:\Users\a\Desktop\Usb.lnk", @"C:\Program Files\Bar\bar.exe" };
                var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\", @"C:\Users\a\Desktop", @"C:\Program Files", @"C:\Program Files\Bar", @"\\nas\share\" };
                var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { @"C:\Users\a\Desktop\Foo.lnk", @"C:\Program Files\Foo\foo.exe" },      // uninstalled: program and its folder gone
                    { @"C:\Users\a\Desktop\Bar.lnk", @"C:\Program Files\Bar\bar.exe" },      // installed
                    { @"C:\Users\a\Desktop\Store.lnk", "" },                                // Store app / advertised shortcut: no file target
                    { @"C:\Users\a\Desktop\Usb.lnk", @"E:\Tools\tool.exe" },                // drive not plugged in
                };
                OrganizerRefs.FileExists = p => files.Contains(p); OrganizerRefs.DirectoryExists = p => dirs.Contains(p);
                OrganizerRefs.ReadShortcutTarget = p => { string t; return targets.TryGetValue(p, out t) ? t : null; };
                OrganizerRefs.ForgetTargets();

                // ---- 2. deleted files and uninstalled programs
                check(OrganizerRefs.Missing(@"C:\Users\a\Desktop\gone.docx") && !OrganizerRefs.Missing(@"C:\Users\a\Desktop\here.docx"), "2.4.5: a deleted file on an available drive is missing; an existing one is not");
                check(!OrganizerRefs.Missing(@"E:\Photos\x.jpg") && !OrganizerRefs.Missing(@"\\offline\share\a.txt"), "2.4.5: items on an unplugged drive or an offline share are kept (they come back with the drive)");
                check(!OrganizerRefs.Missing(SystemItems.RecycleBin.Path) && !OrganizerRefs.Missing("relative.txt") && !OrganizerRefs.Missing("") && !OrganizerRefs.Missing("https://example.com/"), "2.4.5: system icons, relative paths and links are never missing");
                check(OrganizerRefs.DeadShortcut(@"C:\Users\a\Desktop\Foo.lnk") && !OrganizerRefs.Visible(@"C:\Users\a\Desktop\Foo.lnk"), "2.4.5: a shortcut whose program and program folder are gone (uninstalled) is hidden");
                check(!OrganizerRefs.DeadShortcut(@"C:\Users\a\Desktop\Bar.lnk") && !OrganizerRefs.DeadShortcut(@"C:\Users\a\Desktop\Store.lnk") && !OrganizerRefs.DeadShortcut(@"C:\Users\a\Desktop\Usb.lnk"),
                    "2.4.5: installed programs, Store-app shortcuts and programs on an unplugged drive stay");
                targets[@"C:\Users\a\Desktop\Bar.lnk"] = @"C:\Program Files\Bar\renamed.exe"; OrganizerRefs.ForgetTargets();
                check(!OrganizerRefs.DeadShortcut(@"C:\Users\a\Desktop\Bar.lnk"), "2.4.5: a shortcut is only dead when the program's folder is gone too (an updater that renamed the exe does not hide it)");
                var box = new BoxData { Items = new List<string> { @"C:\Users\a\Desktop\here.docx", @"C:\Users\a\Desktop\gone.docx", @"E:\Photos\x.jpg", SystemItems.RecycleBin.Path }, Excluded = new List<string> { @"C:\Users\a\Desktop\old.txt", @"C:\Users\a\Desktop\here.docx" } };
                check(OrganizerRefs.Prune(box) && Same(box.Items, @"C:\Users\a\Desktop\here.docx", @"E:\Photos\x.jpg", SystemItems.RecycleBin.Path) && Same(box.Excluded, @"C:\Users\a\Desktop\here.docx") && !OrganizerRefs.Prune(box),
                    "2.4.5: pruning drops references and hidden entries of deleted files only, and is idempotent");

                // ---- renamed items keep their place
                OrganizerRefs.ForgetRenames();
                files.Add(@"C:\Users\a\Desktop\new name.docx");
                var rb = new BoxData { Items = new List<string> { @"C:\Users\a\Desktop\old name.docx", @"C:\Users\a\Desktop\here.docx" }, Excluded = new List<string>() };
                check(!OrganizerRefs.FollowRenames(rb), "2.4.5: no renames seen: nothing to follow");
                OrganizerRefs.Renamed(@"C:\Users\a\Desktop\old name.docx", @"C:\Users\a\Desktop\new name.docx");
                check(OrganizerRefs.FollowRenames(rb) && Same(rb.Items, @"C:\Users\a\Desktop\new name.docx", @"C:\Users\a\Desktop\here.docx"), "2.4.5: a renamed file keeps its place in its organizer under the new name");
                OrganizerRefs.Renamed(@"C:\Users\a\Desktop\here.docx", @"C:\Users\a\Desktop\~WRL0005.tmp");
                OrganizerRefs.Renamed(@"C:\Users\a\Desktop\~WRL1234.tmp", @"C:\Users\a\Desktop\here.docx");
                check(!OrganizerRefs.FollowRenames(rb) && rb.Items.Contains(@"C:\Users\a\Desktop\here.docx"), "2.4.5: saving in Word / WPS (original renamed away, new copy renamed back) does not move the reference to the temporary file");
                dirs.Add(@"C:\Users\a\Desktop\Fotos 2"); files.Add(@"C:\Users\a\Desktop\Fotos 2\x.jpg");
                var fb = new BoxData { Items = new List<string> { @"C:\Users\a\Desktop\Fotos\x.jpg" }, Excluded = new List<string> { @"C:\Users\a\Desktop\Fotos" } };
                OrganizerRefs.Renamed(@"C:\Users\a\Desktop\Fotos", @"C:\Users\a\Desktop\Fotos 2");
                check(OrganizerRefs.FollowRenames(fb) && Same(fb.Items, @"C:\Users\a\Desktop\Fotos 2\x.jpg") && Same(fb.Excluded, @"C:\Users\a\Desktop\Fotos 2"), "2.4.5: items inside a renamed folder follow it; a hidden desktop folder stays hidden under its new name");
                var gb = new BoxData { Items = new List<string> { @"C:\Users\a\Desktop\temp.docx" }, Excluded = new List<string>() };
                OrganizerRefs.Renamed(@"C:\Users\a\Desktop\temp.docx", @"C:\Users\a\Desktop\gone-too.tmp");
                check(!OrganizerRefs.FollowRenames(gb) && OrganizerRefs.Prune(gb) && gb.Items.Count == 0, "2.4.5: renamed to something that is gone as well: the reference is removed");
                var known = new List<BoxData> { new BoxData { Desktop = true, Excluded = new List<string> { @"C:\D\moved.png" } }, new BoxData { Items = new List<string> { @"C:\D\mine.docx" } } };
                check(OrganizerSort.Known(known, @"c:\d\MINE.docx") && OrganizerSort.Known(known, @"C:\D\moved.png") && !OrganizerSort.Known(known, @"C:\D\new.png"), "2.4.5: 自动归纳 only takes items no organizer lists or hides yet");
            }
            finally { OrganizerRefs.FileExists = oldFile; OrganizerRefs.DirectoryExists = oldDir; OrganizerRefs.ReadShortcutTarget = oldTarget; OrganizerRefs.ForgetTargets(); OrganizerRefs.ForgetRenames(); }

            // ---- 1. moving a reference to another organizer
            {
                var a = new BoxData { Id = "a", Items = new List<string> { "a1", "a2" } }; var b = new BoxData { Id = "b", Items = new List<string> { "b1", "b2" } };
                OrganizerRefs.Move(a, b, b.Items.ToList(), "a1", "b2");
                check(Same(a.Items, "a2") && Same(b.Items, "b1", "a1", "b2") && a.Excluded.Count == 0, "2.4.5: dropped on an item of another organizer: the reference moves there, in front of that item");
                var desk = new BoxData { Id = "d", Desktop = true, Items = new List<string>() };
                OrganizerRefs.Move(desk, b, b.Items.ToList(), "d1", null);
                check(desk.Excluded.Contains("d1") && Same(b.Items, "b1", "a1", "b2", "d1"), "2.4.5: from the desktop organizer: it stops showing there and goes to the end of the other organizer");
                OrganizerRefs.Move(b, desk, new List<string> { "x", "y" }, "d1", "y");
                check(!desk.Excluded.Contains("d1") && Same(desk.Items, "x", "d1", "y") && !b.Items.Contains("d1"), "2.4.5: dragged back: the desktop organizer shows it again, where it was dropped");
                OrganizerRefs.Move(a, a, new List<string> { "p", "q", "r" }, "p", null);
                check(Same(a.Items, "q", "r", "p"), "2.4.5: moving within one organizer only changes the order");
                OrganizerRefs.Move(a, b, b.Items.ToList(), "b1", "b1");
                check(Same(b.Items, "a1", "b2", "b1"), "2.4.5: dropping a reference onto itself puts it at the end, never twice");
            }

            // ---- 4. 自动归纳
            check(OrganizerKinds.Of(@"C:\d\a.PNG", false) == "image" && OrganizerKinds.Of(@"C:\d\b.docx", false) == "document" && OrganizerKinds.Of(@"C:\d\c.7z", false) == "archive" && OrganizerKinds.Of(@"C:\d\setup.exe", false) == "installer"
                && OrganizerKinds.Of(@"C:\d\v.mkv", false) == "video" && OrganizerKinds.Of(@"C:\d\s.flac", false) == "audio" && OrganizerKinds.Of(@"C:\d\app.lnk", false) == "shortcut" && OrganizerKinds.Of(@"C:\d\Folder", true) == "folder",
                "2.4.5: kinds by extension (case-insensitive) and folders");
            check(OrganizerKinds.Of(@"C:\d\file.crdownload", false) == null && OrganizerKinds.Of(@"C:\d\noext", false) == null && OrganizerKinds.Of(SystemItems.RecycleBin.Path, false) == null && OrganizerKinds.All.All(k => OrganizerKinds.Name(k) != k),
                "2.4.5: half-downloaded files, unknown files and system icons have no kind; every kind has a Chinese name");
            {
                var desk = new BoxData { Id = "d", Desktop = true }; var pics = new BoxData { Id = "p" }; var docs = new BoxData { Id = "o" }; var off = new BoxData { Id = "x", Enabled = false };
                var boxes = new List<BoxData> { desk, pics, docs, off };
                OrganizerSort.SetKind(boxes, off, "image", true);
                check(OrganizerSort.TargetFor(boxes, "image") == null, "2.4.5: a closed organizer does not collect anything");
                OrganizerSort.SetKind(boxes, docs, "image", true); OrganizerSort.SetKind(boxes, pics, "image", true); OrganizerSort.SetKind(boxes, docs, "document", true);
                check(OrganizerSort.TargetFor(boxes, "image") == pics && !docs.AutoKinds.Contains("image") && !off.AutoKinds.Contains("image") && OrganizerSort.TargetFor(boxes, "document") == docs, "2.4.5: one kind belongs to one organizer (switching it on elsewhere moves it)");
                var changed = OrganizerSort.Place(boxes, @"C:\Desktop\shot.png", "image");
                check(pics.Items.Contains(@"C:\Desktop\shot.png") && desk.Excluded.Contains(@"C:\Desktop\shot.png") && changed.Contains(pics) && changed.Contains(desk) && !changed.Contains(docs), "2.4.5: a new picture goes into the picture organizer and out of the desktop organizer");
                check(OrganizerSort.Place(boxes, @"C:\Desktop\shot.png", "image").Count == 0, "2.4.5: placing it again changes nothing");
                docs.Items.Add(@"C:\Desktop\shot2.png");
                OrganizerSort.Place(boxes, @"C:\Desktop\shot2.png", "image");
                check(!docs.Items.Contains(@"C:\Desktop\shot2.png") && pics.Items.Contains(@"C:\Desktop\shot2.png"), "2.4.5: a picture listed in another organizer moves to the picture organizer");
                check(OrganizerSort.Place(boxes, @"C:\Desktop\song.mp3", "audio").Count == 0 && OrganizerSort.Place(boxes, @"C:\Desktop\x", null).Count == 0, "2.4.5: kinds nobody collects stay where they are");
                OrganizerSort.SetKind(boxes, pics, "image", false);
                check(!OrganizerSort.Any(boxes.Where(x => x != docs)) && OrganizerSort.Any(boxes), "2.4.5: switching a kind off");
            }

            // ---- 3. width on any monitor
            check(OrganizerWindow.Limit(1700, 1920, 120) == 220 && OrganizerWindow.Limit(1850, 1920, 120) == double.MaxValue && OrganizerWindow.Limit(2400, 1920, 120) == double.MaxValue && OrganizerWindow.Limit(2000, 3840, 120) == 1840,
                "2.4.5: the size limit is the room left on the organizer's own monitor (a second monitor no longer pins it to the smallest width)");

            // ---- 5. logon task
            {
                string xml = LogonTask.Xml(@"PC\a&b", @"D:\新建 文件夹\ClearDesk.exe", "--startup", @"D:\新建 文件夹");
                var doc = new System.Xml.XmlDocument(); doc.LoadXml(xml);
                var ns = new System.Xml.XmlNamespaceManager(doc.NameTable); ns.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
                Func<string, string> v = q => { var n = doc.SelectSingleNode(q, ns); return n == null ? null : n.InnerText; };
                check(v("//t:LogonTrigger/t:UserId") == @"PC\a&b" && v("//t:Principal/t:LogonType") == "InteractiveToken" && v("//t:Principal/t:RunLevel") == "LeastPrivilege",
                    "2.4.5: the logon task runs only at this user's logon, without elevation");
                check(v("//t:Settings/t:Priority") == "4" && v("//t:Settings/t:ExecutionTimeLimit") == "PT0S" && v("//t:Settings/t:DisallowStartIfOnBatteries") == "false" && v("//t:Exec/t:Command") == @"D:\新建 文件夹\ClearDesk.exe" && v("//t:Exec/t:Arguments") == "--startup",
                    "2.4.5: normal priority (not the task default below-normal), no time limit, starts on battery, quoted path with Chinese and spaces");
            }

            // ---- 6. calmer polling
            check(TopTaskbar.Resting(true, true, false, false, false, false) && !TopTaskbar.Resting(false, true, false, false, false, false) && !TopTaskbar.Resting(true, true, true, false, false, false)
                && !TopTaskbar.Resting(true, true, false, true, false, false) && !TopTaskbar.Resting(true, true, false, false, true, false) && !TopTaskbar.Resting(true, true, false, false, false, true) && !TopTaskbar.Resting(true, false, false, false, false, false),
                "2.4.5: 完全隐藏任务栏 rests (250 ms) only while hidden and idle; out, sliding, held, waiting or top-edge auto-hide keep 40 ms");
            check(TopTaskbar.RestMs == 250 && TopTaskbar.FastMs == 40 && DesktopVisibility.FallbackMs == 200, "2.4.5: polling intervals");
            var l1 = new DesktopVisibility.Look { Foreground = (IntPtr)5, ForegroundRect = new Native.RECT { L = 1, T = 2, R = 3, B = 4 }, DockVisible = true };
            var l2 = l1; var l3 = l1; l3.ForegroundZoomed = true; var l4 = l1; l4.ForegroundRect.R = 9; var l5 = l1; l5.BlockerAlive = true;
            check(l1.SameAs(l2) && !l1.SameAs(l3) && !l1.SameAs(l4) && !l1.SameAs(l5), "2.4.5: the Dock re-checks when the foreground window is maximized, moved, or the window that hid it closes");
        }

        /// <summary>Autostart with an in-memory task and scratch registry keys.</summary>
        internal static void Startup(Action<bool, string> check)
        {
            const string scratch = @"Software\ClearDeskTest245";
            string run = scratch + @"\Run", appRun = scratch + @"\ApprovedRun", appFolder = scratch + @"\ApprovedFolder";
            // not under %TEMP%: autostart refuses temporary folders (StartupManager.IsTemporaryLocation)
            string root = Path.Combine(Program.Base, "v245-startup-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<string> runValue = () => { using (var k = Registry.CurrentUser.OpenSubKey(run)) return k == null ? null : k.GetValue("ClearDesk") as string; };
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "app")); Directory.CreateDirectory(Path.Combine(root, "startup"));
                string exe = Path.Combine(root, "app", "ClearDesk.exe"); File.WriteAllText(exe, "x");
                var task = new FakeTask();
                var m = StartupManager.WithTask(task, exe, run, appRun, appFolder, Path.Combine(root, "startup"));
                string message;
                check(m.Enable(out message) && task.Exists && task.Exe == exe && task.Args == "--startup" && runValue() == null && m.Query().Mode == StartupMode.Task && m.Query().PointsHere,
                    "2.4.5: turning autostart on creates the logon task and no Run entry (" + message + ")");
                check(m.Describe().Contains("登录 Windows 后立即启动"), "2.4.5: settings say it starts right at logon");
                m.Disable();
                check(!task.Exists && m.Query().Mode == StartupMode.None, "2.4.5: turning it off deletes the task");
                task.Fail = true;
                check(m.Enable(out message) && runValue() == "\"" + exe + "\" --startup" && m.Query().Mode == StartupMode.Registry, "2.4.5: when the task cannot be created, the Run key is used as before");
                task.Fail = false;
                check(m.Heal() && task.Exists && runValue() == null && m.Query().Mode == StartupMode.Task && m.Log.Contains("登录后立即启动"), "2.4.5: an existing Run entry moves to the logon task at the next start (" + m.Log + ")");
                check(!m.Heal(), "2.4.5: nothing to do the second time");
                m.Disable(); task.Fail = true; m.Enable(out message); task.Fail = false;
                using (var k = Registry.CurrentUser.CreateSubKey(appRun)) k.SetValue("ClearDesk", new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
                check(!m.Heal() && !task.Exists && runValue() != null, "2.4.5: a Run entry the user disabled in Windows is left alone (not turned into an enabled task)");
                m.Disable(); m.Enable(out message); task.Enabled = false; int writes = task.Writes;
                File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddMinutes(1)); task.Exe = Path.Combine(root, "old", "ClearDesk.exe");
                check(!m.Heal() && task.Writes == writes && !task.Enabled, "2.4.5: a task the user disabled is not switched back on");
                m.Disable();
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(scratch, false); } catch { }
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        }

        /// <summary>The real Task Scheduler with a throw-away task name (created, read back, deleted).</summary>
        internal static void RealTask(Action<bool, string> check)
        {
            var t = new LogonTask("ClearDesk-Test-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                string exe = Path.Combine(Program.Base, "ClearDesk.exe"), back, args; bool enabled;
                bool wrote = t.Write(exe, "--startup", Program.Base);
                check(wrote && t.Read(out back, out args, out enabled) && enabled && string.Equals(back, exe, StringComparison.OrdinalIgnoreCase) && args == "--startup", "2.4.5: a logon task can be created without administrator rights (" + t.LastError + ")");
            }
            finally
            {
                t.Delete(); string e, a; bool en;
                check(!t.Read(out e, out a, out en), "2.4.5: the test task is deleted again");
            }
        }

        public static async Task Run(Action<bool, string> check)
        {
            Startup(check);
            RealTask(check);
            string root = Path.Combine(Path.GetTempPath(), "ClearDesk-v245-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var opened = new List<OrganizerWindow>(); var added = new List<BoxData>();
            var oldDelay = OrganizerWindow.PruneDelay;
            try
            {
                Directory.CreateDirectory(root);
                Func<string, string> make = n => { string p = Path.Combine(root, n); File.WriteAllText(p, n); return p; };
                string a1 = make("a1.txt"), a2 = make("a2.txt"), b1 = make("b1.txt"), pic = make("photo.png");
                OrganizerWindow.PruneDelay = TimeSpan.FromMilliseconds(400);
                var A = new BoxData { Title = "测试 A", X = 60, Y = 60, Width = 360, Height = 300, Items = new List<string> { a1, a2 } };
                var B = new BoxData { Title = "测试 B", X = 460, Y = 60, Width = 360, Height = 300, Items = new List<string> { b1 } };
                Program.S.Boxes.Add(A); Program.S.Boxes.Add(B); added.Add(A); added.Add(B);
                var wa = new OrganizerWindow(A); wa.Show(); opened.Add(wa);
                var wb = new OrganizerWindow(B); wb.Show(); opened.Add(wb);
                await Task.Delay(400);
                check(Same(wa.Shown, a1, a2) && Same(wb.Shown, b1), "2.4.5 organizers show their references");

                // 1. drag to another organizer
                Program.MoveReference(a1, A.Id, B.Id, b1);
                check(Same(wa.Shown, a2) && Same(wb.Shown, a1, b1) && wa.TestGrid.ItemCount == 1 && wb.TestGrid.ItemCount == 2, "2.4.5 a reference dragged onto an item of another organizer moves there (both organizers update)");
                Program.MoveReference(a1, B.Id, A.Id, null);
                check(Same(wa.Shown, a2, a1) && Same(wb.Shown, b1), "2.4.5 ... and back onto empty space: at the end");

                // a renamed file stays where it was
                string a1r = Path.Combine(root, "a1 改名.txt");
                File.Move(a1, a1r);
                await Task.Delay(1000);
                check(Same(wa.Shown, a2, a1r) && Same(A.Items, a2, a1r), "2.4.5 a file renamed in Explorer stays in its organizer, in the same place, under the new name");

                // 2. a deleted file leaves the organizer; a file that is saved (gone for a moment) stays
                File.Delete(a2);
                await Task.Delay(900);
                check(!wa.Shown.Contains(a2) && wa.TestGrid.ItemCount == 1, "2.4.5 a deleted file disappears from its organizer (folder watcher)");
                await Task.Delay(700);
                check(!A.Items.Contains(a2) && !wa.TestPrunePending, "2.4.5 ... and its reference is removed from the settings");
                File.Delete(b1); File.WriteAllText(b1, "saved again");
                await Task.Delay(1500);
                check(B.Items.Contains(b1) && wb.Shown.Contains(b1), "2.4.5 a file that is deleted and written again right away (saving) keeps its place");
                check(wb.TestWatched.Contains(root), "2.4.5 an organizer that is not the desktop one watches its items' folder");

                // 3. width
                check(wa.TestGrips.Count == 3 && wa.TestGrips.All(g => g.ToolTip != null) && wa.TestGrips.Count(g => Equals(g.ToolTip, "拖动调整宽度")) == 1, "2.4.5 width, height and corner grips have tooltips");
                var here = wa.HereWorkArea();
                check(here.Contains(new Point(wa.Left + 1, wa.Top + 1)), "2.4.5 the size limit uses the organizer's own monitor (" + here + ")");
                double before = wa.Width; wa.TestResize(before + 80, wa.Height); await Task.Delay(150);
                check(Math.Abs(wa.ActualWidth - (before + 80)) < 1 && A.Width == before + 80, "2.4.5 organizer width changes and is saved");

                // 4. 自动归纳
                check(wa.TestSortMenu != null && wa.ContextMenu.Items.Contains(wa.TestSortMenu), "2.4.5 organizer menu has 自动归纳");
                wa.TestSortMenu.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.SubmenuOpenedEvent));
                check(wa.TestSortMenu.Items.OfType<System.Windows.Controls.MenuItem>().Count() == OrganizerKinds.All.Length + 1, "2.4.5 自动归纳 lists " + OrganizerKinds.All.Length + " kinds and 立即整理桌面");
                OrganizerSort.SetKind(Program.S.Boxes, B, "image", true);
                var changed = OrganizerSort.SortAll(Program.S.Boxes, new[] { pic, b1 });
                Program.RefreshOrganizers(changed);
                check(B.Items.Contains(pic) && wb.Shown.Contains(pic) && !A.Items.Contains(pic), "2.4.5 立即整理: a picture goes into the organizer that collects pictures");
                string later = make("later.jpg");
                DesktopSorter.Queue(later); DesktopSorter.Flush();
                check(B.Items.Contains(later) && wb.Shown.Contains(later), "2.4.5 a new picture is sorted as soon as it appears");
                string kept = make("kept.jpg"); A.Items.Add(kept);
                DesktopSorter.Queue(kept); DesktopSorter.Flush();
                check(A.Items.Contains(kept) && !B.Items.Contains(kept), "2.4.5 a picture the user keeps in another organizer stays there when it is saved again");
                OrganizerSort.SetKind(Program.S.Boxes, B, "image", false); DesktopSorter.Sync();
            }
            finally
            {
                OrganizerWindow.PruneDelay = oldDelay;
                foreach (var w in opened) try { w.Close(); } catch { }
                foreach (var b in added) Program.S.Boxes.Remove(b);
                foreach (var b in Program.S.Boxes) { b.Excluded.RemoveAll(p => p.StartsWith(root, StringComparison.OrdinalIgnoreCase)); b.Items.RemoveAll(p => p.StartsWith(root, StringComparison.OrdinalIgnoreCase)); }
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }
}
