using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;

namespace ClearDesk
{
    /// <summary>2.4.6: whether the recycle bin has anything in it, for all organizers together. Each organizer used to ask the shell itself every 3 s
    /// on the UI thread (3-15 ms per ask, once per organizer: the shell reads every item in the bin). Now the user's recycle-bin folders are
    /// watched, and the shell is asked again (on one worker thread) only after something changed there, or once a minute.</summary>
    internal static class RecycleBinWatch
    {
        static bool? known;
        static bool busy;
        static readonly Stopwatch since = new Stopwatch();
        internal static int Queries;
        internal static TimeSpan MinGap = TimeSpan.FromMilliseconds(2500), Unwatched = TimeSpan.FromSeconds(60);
        static volatile bool dirty = true;
        static volatile List<FileSystemWatcher> watchers;      // replaced whole on the shell thread, read on the UI thread
        internal static int Watched { get { return watchers == null ? 0 : watchers.Count; } }
        /// <summary>Raised on the UI thread when the answer changed.</summary>
        internal static event Action<bool> Changed;

        /// <summary>The last answer (null before the first one arrived); starts a new ask in the background when the last one is old enough.</summary>
        internal static bool? Request()
        {
            bool due = !since.IsRunning || (dirty || watchers == null || watchers.Count == 0 ? since.Elapsed >= MinGap : since.Elapsed >= Unwatched);
            if (!busy && due)
            {
                busy = true; since.Restart(); Queries++; dirty = false;
                var ui = Dispatcher.CurrentDispatcher;
                var ask = SystemItems.RecycleBinFull;
                bool real = ask == SystemItems.ShellRecycleBinFull;
                ShellWorker.Run(() => { try { if (real) Watch(); return PerfTrace.Time("RecycleBinWatch query", () => (bool?)ask()); } catch { return null; } }).ContinueWith(t =>
                {
                    ui.BeginInvoke(new Action(delegate
                    {
                        busy = false;
                        bool? now = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                        if (!now.HasValue || now == known) return;
                        known = now;
                        var changed = Changed; if (changed != null) changed(now.Value);
                    }), DispatcherPriority.Background);
                });
            }
            return known;
        }

        /// <summary>The bin was emptied or changed by ClearDesk itself: ask again at the next chance.</summary>
        internal static void Invalidate() { since.Reset(); dirty = true; }
        internal static void Reset() { known = null; busy = false; since.Reset(); dirty = true; }

        /// <summary>Watches X:\$Recycle.Bin\&lt;user SID&gt; on every local drive that has one (again at each minute's ask, for new drives and folders).</summary>
        static void Watch()
        {
            try
            {
                string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
                var want = new List<string>();
                foreach (var d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                        string dir = Path.Combine(d.RootDirectory.FullName, "$Recycle.Bin", sid);
                        if (Directory.Exists(dir)) want.Add(dir);
                    }
                    catch { }
                }
                if (watchers != null && watchers.Count == want.Count && watchers.TrueForAll(w => want.Contains(w.Path))) return;
                if (watchers != null) foreach (var w in watchers) w.Dispose();
                var list = new List<FileSystemWatcher>();
                foreach (var dir in want)
                {
                    try
                    {
                        var w = new FileSystemWatcher(dir) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName, InternalBufferSize = 8192 };
                        FileSystemEventHandler mark = delegate { dirty = true; };
                        w.Created += mark; w.Deleted += mark; w.Renamed += delegate { dirty = true; }; w.Error += delegate { dirty = true; };
                        w.EnableRaisingEvents = true;
                        list.Add(w);
                    }
                    catch { }
                }
                watchers = list;
            }
            catch (Exception e) { Program.Log(e); watchers = new List<FileSystemWatcher>(); }
        }
    }

    /// <summary>2.4.6: one long-lived STA thread for shell questions. The shell sets itself up once per thread: on a pool thread (a new one almost every
    /// time, and MTA) asking whether the recycle bin is empty took about 16 ms; here it takes about 1.5 ms.</summary>
    internal static class ShellWorker
    {
        static readonly BlockingCollection<Action> queue = new BlockingCollection<Action>();
        static Thread thread;

        internal static Task<T> Run<T>(Func<T> job)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (queue)
                if (thread == null)
                {
                    thread = new Thread(() => { foreach (var a in queue.GetConsumingEnumerable()) a(); }) { IsBackground = true, Name = "ClearDesk shell" };
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                }
            queue.Add(() => { try { done.SetResult(job()); } catch (Exception e) { done.SetException(e); } });
            return done.Task;
        }
    }

    /// <summary>2.4.6: one step per displayed frame for animations that move or clip windows (edge hiding, the top taskbar slide, the desktop icon
    /// sweep). They used DispatcherTimers of 8-16 ms, which Windows rounds to its 15.6 ms timer tick, so frames were skipped or doubled against
    /// the 60 Hz screen and the motion stuttered. CompositionTarget.Rendering comes once per frame, in step with WPF's own animations, and is
    /// only subscribed while something is moving.</summary>
    internal static class FrameClock
    {
        static readonly List<Func<bool>> steps = new List<Func<bool>>();
        static bool hooked;
        static DispatcherTimer watchdog;
        static readonly Stopwatch sinceFrame = new Stopwatch();
        internal static int Frames;
        internal static bool Active { get { return hooked; } }

        /// <summary>Calls step once per frame until it returns false. A step that is already running is not added twice.</summary>
        internal static void Run(Func<bool> step)
        {
            if (!steps.Contains(step)) steps.Add(step);
            if (!hooked)
            {
                hooked = true; sinceFrame.Restart(); CompositionTarget.Rendering += Frame;
                // WPF stops sending frames while the screen is off or the session is locked: a slide must still end
                if (watchdog == null) { watchdog = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(100) }; watchdog.Tick += delegate { if (sinceFrame.ElapsedMilliseconds >= 90) Frame(null, EventArgs.Empty); }; }
                watchdog.Start();
            }
        }

        internal static void Stop(Func<bool> step)
        {
            steps.Remove(step);
            if (steps.Count == 0) Unhook();
        }

        internal static bool Running(Func<bool> step) { return steps.Contains(step); }

        static void Frame(object sender, EventArgs e)
        {
            if (!hooked) return;
            Frames++; sinceFrame.Restart();
            foreach (var step in steps.ToArray())
            {
                bool more;
                try { more = step(); }
                catch (Exception ex) { more = false; Program.Log(ex); }
                if (!more) steps.Remove(step);
            }
            if (steps.Count == 0) Unhook();
        }

        static void Unhook()
        {
            if (!hooked) return;
            hooked = false; CompositionTarget.Rendering -= Frame;
            if (watchdog != null) watchdog.Stop();
        }
    }
}
