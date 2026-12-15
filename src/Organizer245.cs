using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace ClearDesk
{
    // 2.4.5 desktop organizers: references whose file is gone, moving a reference from one organizer to another,
    // and sorting desktop items into organizers by kind. Only references change here: no file is ever moved, renamed or deleted.

    internal static class OrganizerRefs
    {
        internal static Func<string, bool> FileExists = File.Exists, DirectoryExists = Directory.Exists;
        internal static Func<string, string> ReadShortcutTarget = ShortcutTarget;      // tests: a fake shortcut reader
        static readonly Dictionary<string, KeyValuePair<DateTime, string>> targets = new Dictionary<string, KeyValuePair<DateTime, string>>(StringComparer.OrdinalIgnoreCase);

        static bool Special(string path)
        {
            return string.IsNullOrWhiteSpace(path) || SystemItems.IsSystem(path) || path.StartsWith("::", StringComparison.Ordinal)
                || path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || path.IndexOf("://", StringComparison.Ordinal) > 0;
        }

        /// <summary>True only when the item is certainly gone: a full local path whose drive (or share) is reachable and nothing is there any more.
        /// A path on an unplugged drive or an offline share is not "missing": it comes back with the drive.</summary>
        internal static bool Missing(string path)
        {
            if (Special(path)) return false;
            try
            {
                if (!Path.IsPathRooted(path)) return false;
                if (FileExists(path) || DirectoryExists(path)) return false;
                string root = Path.GetPathRoot(path);
                return !string.IsNullOrEmpty(root) && DirectoryExists(root);
            }
            catch { return false; }
        }

        /// <summary>A shortcut left behind by an uninstalled program: the shortcut file is still there, but the program it starts and the folder that held it
        /// are both gone. Shortcuts without a file target (Store apps, advertised installer shortcuts, web links) are never dead.</summary>
        internal static bool DeadShortcut(string path)
        {
            if (Special(path) || !path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return false;
            string target = Target(path);
            if (string.IsNullOrWhiteSpace(target) || target.StartsWith(@"\\", StringComparison.Ordinal) || !Missing(target)) return false;
            string folder;
            try { folder = Path.GetDirectoryName(target); } catch { return false; }
            return !string.IsNullOrEmpty(folder) && Missing(folder);
        }

        /// <summary>Shown in an organizer: not gone and not a shortcut to an uninstalled program.</summary>
        internal static bool Visible(string path) { return !Missing(path) && !DeadShortcut(path); }

        static string Target(string lnk)
        {
            DateTime stamp;
            try { stamp = File.GetLastWriteTimeUtc(lnk); } catch { return null; }
            KeyValuePair<DateTime, string> hit;
            lock (targets) if (targets.TryGetValue(lnk, out hit) && hit.Key == stamp) return hit.Value;
            string t = null;
            try { t = ReadShortcutTarget(lnk); } catch { }
            lock (targets)
            {
                if (targets.Count > 2000) targets.Clear();
                targets[lnk] = new KeyValuePair<DateTime, string>(stamp, t);
            }
            return t;
        }

        internal static void ForgetTargets() { lock (targets) targets.Clear(); }

        static string ShortcutTarget(string lnk)
        {
            if (!FileExists(lnk)) return null;
            object shell = null, link = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                link = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                return link.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null) as string;
            }
            finally
            {
                if (link != null && Marshal.IsComObject(link)) Marshal.FinalReleaseComObject(link);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }

        /// <summary>Drops references (and hidden-desktop entries) whose file is certainly gone. Returns true when the organizer changed.</summary>
        internal static bool Prune(BoxData box, Func<string, bool> gone = null)
        {
            gone = gone ?? Missing;
            int before = box.Items.Count + box.Excluded.Count;
            box.Items.RemoveAll(p => gone(p));
            box.Excluded.RemoveAll(p => gone(p));
            return box.Items.Count + box.Excluded.Count != before;
        }

        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        // Renames the folder watchers saw (old path -> new path). A reference follows a rename only when its old path is gone: Word and WPS save by
        // renaming the original away (to ~WRL0005.tmp) and the new copy back to the original name, so the original path is there again and stays.
        static readonly Dictionary<string, KeyValuePair<DateTime, string>> renames = new Dictionary<string, KeyValuePair<DateTime, string>>(StringComparer.OrdinalIgnoreCase);
        internal static TimeSpan RenameMemory = TimeSpan.FromMinutes(2);

        /// <summary>A watcher saw a rename (any thread).</summary>
        internal static void Renamed(string oldPath, string newPath)
        {
            if (string.IsNullOrEmpty(oldPath) || string.IsNullOrEmpty(newPath) || Same(oldPath, newPath)) return;
            lock (renames)
            {
                var now = DateTime.UtcNow;
                foreach (var old in renames.Where(r => now - r.Value.Key > RenameMemory).Select(r => r.Key).ToList()) renames.Remove(old);
                renames[oldPath] = new KeyValuePair<DateTime, string>(now, newPath);
            }
        }

        internal static void ForgetRenames() { lock (renames) renames.Clear(); }

        /// <summary>Where an item went: follows recent renames of the item itself or of a folder above it (up to 8 in a row). Null when it went nowhere that exists.</summary>
        internal static string RenamedTo(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            lock (renames)
            {
                if (renames.Count == 0) return null;
                string p = path;
                for (int i = 0; i < 8; i++)
                {
                    p = NextName(p);
                    if (p == null) return null;
                    if (FileExists(p) || DirectoryExists(p)) return p;
                }
                return null;
            }
        }

        static string NextName(string p)      // under the lock
        {
            var now = DateTime.UtcNow;
            KeyValuePair<DateTime, string> r;
            if (renames.TryGetValue(p, out r)) return now - r.Key <= RenameMemory ? r.Value : null;
            foreach (var kv in renames)
                if (now - kv.Value.Key <= RenameMemory && p.Length > kv.Key.Length + 1 && p[kv.Key.Length] == '\\' && p.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value.Value + p.Substring(kv.Key.Length);
            return null;
        }

        /// <summary>References (and hidden-desktop entries) of renamed items keep their place under the new name. Returns true when the organizer changed.</summary>
        internal static bool FollowRenames(BoxData box)
        {
            lock (renames) if (renames.Count == 0) return false;
            bool a = Follow(box.Items), b = Follow(box.Excluded);
            return a || b;
        }

        static bool Follow(List<string> list)
        {
            bool changed = false;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (!Missing(list[i])) continue;
                string to = RenamedTo(list[i]);
                if (to == null) continue;
                if (list.Any(p => Same(p, to))) list.RemoveAt(i); else list[i] = to;
                changed = true;
            }
            return changed;
        }

        /// <summary>Moves one reference into <paramref name="to"/> in front of <paramref name="before"/> (null = at the end). <paramref name="shown"/> is the
        /// target's current order (its visible items). The source organizer stops showing it: its reference goes, and a desktop organizer hides that
        /// desktop item. <paramref name="from"/> may be the same organizer (a move to the end) or null.</summary>
        internal static void Move(BoxData from, BoxData to, IList<string> shown, string path, string before)
        {
            if (to == null || string.IsNullOrEmpty(path)) return;
            if (from != null && from != to)
            {
                from.Items.RemoveAll(p => Same(p, path));
                if (from.Desktop && !from.Excluded.Any(p => Same(p, path))) from.Excluded.Add(path);
            }
            var order = (shown ?? to.Items).Where(p => !Same(p, path)).ToList();
            int at = before == null || Same(before, path) ? -1 : order.FindIndex(p => Same(p, before));
            if (at < 0) order.Add(path); else order.Insert(at, path);
            to.Excluded.RemoveAll(p => Same(p, path));
            to.Items = order;
        }
    }

    /// <summary>Kinds of desktop items an organizer can collect automatically.</summary>
    internal static class OrganizerKinds
    {
        internal static readonly string[] All = { "image", "document", "archive", "installer", "video", "audio", "shortcut", "folder" };
        static readonly Dictionary<string, string> byExtension = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static OrganizerKinds()
        {
            Add("image", ".png .jpg .jpeg .jfif .gif .bmp .webp .heic .heif .tif .tiff .ico .svg .psd .raw .cr2 .nef .arw .dng");
            Add("document", ".pdf .doc .docx .xls .xlsx .ppt .pptx .wps .et .dps .odt .ods .odp .rtf .txt .md .csv .epub .xps .one .vsdx");
            Add("archive", ".zip .rar .7z .tar .gz .tgz .bz2 .xz .zst .cab .iso");
            Add("installer", ".exe .msi .msix .msixbundle .appx .appxbundle .apk");
            Add("video", ".mp4 .mkv .avi .mov .wmv .flv .webm .m4v .ts .rmvb .3gp");
            Add("audio", ".mp3 .flac .wav .aac .m4a .ogg .opus .wma .ape .mid .midi");
            Add("shortcut", ".lnk .url");
        }

        static void Add(string kind, string extensions) { foreach (var e in extensions.Split(' ')) byExtension[e] = kind; }

        internal static string Name(string kind)
        {
            switch (kind)
            {
                case "image": return "图片";
                case "document": return "文档";
                case "archive": return "压缩包";
                case "installer": return "安装包与程序";
                case "video": return "视频";
                case "audio": return "音乐与音频";
                case "shortcut": return "快捷方式";
                case "folder": return "文件夹";
                default: return kind;
            }
        }

        /// <summary>The kind of a desktop item, or null when it is none of them (system icons, unknown or half-downloaded files).</summary>
        internal static string Of(string path, bool isFolder)
        {
            if (string.IsNullOrEmpty(path) || SystemItems.IsSystem(path)) return null;
            if (isFolder) return "folder";
            string kind;
            return byExtension.TryGetValue(Path.GetExtension(path) ?? "", out kind) ? kind : null;
        }

        internal static string Of(string path)
        {
            bool folder = false;
            try { folder = OrganizerRefs.DirectoryExists(path) && !OrganizerRefs.FileExists(path); } catch { }
            return Of(path, folder);
        }
    }

    /// <summary>Rules that put desktop items of a kind into the organizer that collects that kind.</summary>
    internal static class OrganizerSort
    {
        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        internal static BoxData TargetFor(IEnumerable<BoxData> boxes, string kind)
        {
            if (kind == null) return null;
            return boxes.FirstOrDefault(b => b.Enabled && b.AutoKinds != null && b.AutoKinds.Contains(kind));
        }

        internal static bool Any(IEnumerable<BoxData> boxes) { return boxes.Any(b => b.Enabled && b.AutoKinds != null && b.AutoKinds.Count > 0); }

        /// <summary>Some organizer already lists or hides this item: the user (or an earlier sort) has placed it, so a new-file event leaves it there.</summary>
        internal static bool Known(IEnumerable<BoxData> boxes, string path)
        {
            return boxes.Any(b => b.Items.Any(p => Same(p, path)) || b.Excluded.Any(p => Same(p, path)));
        }

        /// <summary>A kind belongs to one organizer: switching it on here switches it off everywhere else.</summary>
        internal static void SetKind(IEnumerable<BoxData> boxes, BoxData box, string kind, bool on)
        {
            foreach (var b in boxes) if (b.AutoKinds != null) b.AutoKinds.RemoveAll(k => k == kind);
            if (on)
            {
                if (box.AutoKinds == null) box.AutoKinds = new List<string>();
                box.AutoKinds.Add(kind);
            }
        }

        /// <summary>Puts one desktop item into the organizer that collects its kind and takes it out of every other organizer. Returns the organizers that changed.</summary>
        internal static List<BoxData> Place(IList<BoxData> boxes, string path, string kind)
        {
            var changed = new List<BoxData>();
            var target = TargetFor(boxes, kind);
            if (target == null || string.IsNullOrEmpty(path)) return changed;
            foreach (var b in boxes)
            {
                bool listed = b.Items.Any(p => Same(p, path)), hidden = b.Excluded.Any(p => Same(p, path));
                if (b == target)
                {
                    if (!listed) b.Items.Add(path);
                    if (hidden) b.Excluded.RemoveAll(p => Same(p, path));
                    if (!listed || hidden) changed.Add(b);
                }
                else
                {
                    bool shown = listed || (b.Desktop && !hidden);
                    if (listed) b.Items.RemoveAll(p => Same(p, path));
                    if (b.Desktop && !hidden) b.Excluded.Add(path);
                    if (shown) changed.Add(b);
                }
            }
            return changed;
        }

        /// <summary>Sorts items already on the desktop (when a kind is switched on, or 立即整理). <paramref name="onlyKind"/> limits it to one kind.</summary>
        internal static List<BoxData> SortAll(IList<BoxData> boxes, IEnumerable<string> desktopItems, string onlyKind = null)
        {
            var changed = new List<BoxData>();
            foreach (var p in desktopItems)
            {
                string kind = OrganizerKinds.Of(p);
                if (kind == null || (onlyKind != null && kind != onlyKind)) continue;
                foreach (var b in Place(boxes, p, kind)) if (!changed.Contains(b)) changed.Add(b);
            }
            return changed;
        }
    }

    /// <summary>Watches the desktop folders while any organizer collects a kind, and sorts each new item (a saved file, a finished download, a new shortcut) once.</summary>
    internal static class DesktopSorter
    {
        static readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        static readonly List<string> pending = new List<string>();
        static DispatcherTimer debounce;
        internal static int Sorted;      // tests / diagnostics

        internal static IEnumerable<string> Folders()
        {
            return new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) }
                .Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.OrdinalIgnoreCase);
        }

        internal static void Sync()
        {
            bool want = Program.S != null && OrganizerSort.Any(Program.S.Boxes);
            if (want && watchers.Count == 0) Start();
            else if (!want && watchers.Count > 0) Stop();
        }

        static void Start()
        {
            var ui = Program.App != null ? Program.App.Dispatcher : Dispatcher.CurrentDispatcher;
            foreach (var folder in Folders())
            {
                try
                {
                    var w = new FileSystemWatcher(folder) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName };
                    w.Created += (s, e) => ui.BeginInvoke(new Action(() => Queue(e.FullPath)));
                    w.Renamed += (s, e) => { OrganizerRefs.Renamed(e.OldFullPath, e.FullPath); ui.BeginInvoke(new Action(() => Queue(e.FullPath))); };      // a finished download is renamed from .crdownload / .part
                    w.EnableRaisingEvents = true;
                    watchers.Add(w);
                }
                catch (Exception e) { Program.Log(e); }
            }
        }

        internal static void Stop()
        {
            foreach (var w in watchers) { try { w.Dispose(); } catch { } }
            watchers.Clear();
            pending.Clear();
            if (debounce != null) debounce.Stop();
        }

        internal static void Queue(string path)
        {
            if (string.IsNullOrEmpty(path) || pending.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
            pending.Add(path);
            if (debounce == null)
            {
                debounce = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(900) };
                debounce.Tick += delegate { debounce.Stop(); try { Flush(); } catch (Exception e) { Program.Log(e); } };
            }
            debounce.Stop(); debounce.Start();
        }

        internal static void Flush()
        {
            var items = pending.ToList(); pending.Clear();
            if (Program.S == null) return;
            var changed = new List<BoxData>();
            foreach (var b in Program.S.Boxes) if (OrganizerRefs.FollowRenames(b)) changed.Add(b);
            foreach (var p in items)
            {
                // only items no organizer knows yet: a document that is saved again (written under a temporary name and renamed back), a renamed item
                // or one the user dragged elsewhere stays where it is
                if (OrganizerSort.Known(Program.S.Boxes, p)) continue;
                string name = Path.GetFileName(p) ?? "";
                if (name.StartsWith("~$") || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (!File.Exists(p) && !Directory.Exists(p)) continue;
                    if ((File.GetAttributes(p) & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                }
                catch { continue; }
                foreach (var b in OrganizerSort.Place(Program.S.Boxes, p, OrganizerKinds.Of(p))) if (!changed.Contains(b)) changed.Add(b);
            }
            if (changed.Count == 0) return;
            Sorted += items.Count;
            Program.Save();
            Program.RefreshOrganizers(changed);
        }
    }
}
