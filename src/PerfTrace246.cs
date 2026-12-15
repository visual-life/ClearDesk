using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace ClearDesk
{
    /// <summary>2.4.6 diagnostics: where ClearDesk spends its time while it sits on the desktop. Off unless the environment variable
    /// CLEARDESK_PERF_TRACE=seconds[,exit] is set: after a 20 s warm-up it measures for that long every operation on the UI thread (grouped by the
    /// timer / callback that queued it, WPF's own layout and rendering included), the background scans, and the CPU of every thread, then writes
    /// perf-trace.txt into the data folder (and quits with ",exit").</summary>
    internal static class PerfTrace
    {
        sealed class Stat { public int Count; public long Ticks, Max; }
        static readonly Dictionary<string, Stat> ui = new Dictionary<string, Stat>(), background = new Dictionary<string, Stat>();
        static readonly Stack<KeyValuePair<DispatcherOperation, long>> running = new Stack<KeyValuePair<DispatcherOperation, long>>();
        static bool on;
        static readonly FieldInfo methodField = typeof(DispatcherOperation).GetField("_method", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly FieldInfo tickField = typeof(DispatcherTimer).GetField("Tick", BindingFlags.NonPublic | BindingFlags.Instance);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

        internal static bool On { get { return on; } }
        internal static bool Asked { get { return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLEARDESK_PERF_TRACE")); } }

        internal static void StartIfAsked()
        {
            string spec = Environment.GetEnvironmentVariable("CLEARDESK_PERF_TRACE");
            if (string.IsNullOrWhiteSpace(spec)) return;
            var parts = spec.Split(',');
            int seconds; if (!int.TryParse(parts[0], out seconds) || seconds <= 0) seconds = 30;
            bool exit = parts.Skip(1).Any(p => p.Trim() == "exit");
            var d = Dispatcher.CurrentDispatcher;
            uint uiThread = GetCurrentThreadId();
            try { AppDomain.MonitoringIsEnabled = true; } catch { }
            var warm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            warm.Tick += delegate
            {
                warm.Stop();
                var cpu = Threads();
                var watch = Stopwatch.StartNew();
                gc0 = GC.CollectionCount(0); gc2 = GC.CollectionCount(2);
                try { alloc = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize; } catch { }
                d.Hooks.OperationStarted += Started;
                d.Hooks.OperationCompleted += Ended;
                d.Hooks.OperationAborted += Ended;
                on = true;
                var stop = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
                stop.Tick += delegate
                {
                    stop.Stop(); on = false;
                    d.Hooks.OperationStarted -= Started; d.Hooks.OperationCompleted -= Ended; d.Hooks.OperationAborted -= Ended;
                    try { Write(watch.Elapsed, cpu, Threads(), uiThread); } catch (Exception e) { Program.Log(e); }
                    if (exit) Program.Quit();
                };
                stop.Start();
            };
            warm.Start();
        }

        static int gc0, gc2; static long alloc;
        static Dictionary<int, double> Threads()
        {
            var map = new Dictionary<int, double>();
            using (var p = Process.GetCurrentProcess())
                foreach (ProcessThread t in p.Threads) { try { map[t.Id] = t.TotalProcessorTime.TotalMilliseconds; } catch { } }
            return map;
        }

        static void Started(object sender, DispatcherHookEventArgs e) { running.Push(new KeyValuePair<DispatcherOperation, long>(e.Operation, Stopwatch.GetTimestamp())); }

        static void Ended(object sender, DispatcherHookEventArgs e)
        {
            if (running.Count == 0) return;
            var top = running.Pop();
            Add(ui, Name(top.Key), Stopwatch.GetTimestamp() - top.Value);
        }

        /// <summary>A background job (a scan on a worker thread) took this long.</summary>
        internal static void Background(string name, long ticks)
        {
            if (!on) return;
            uint thread = GetCurrentThreadId();
            lock (background) { Add(background, name, ticks); HashSet<string> set; if (!jobsOn.TryGetValue(thread, out set)) jobsOn[thread] = set = new HashSet<string>(); set.Add(name); }
        }
        static readonly Dictionary<uint, HashSet<string>> jobsOn = new Dictionary<uint, HashSet<string>>();

        static readonly Dictionary<string, int> counts = new Dictionary<string, int>();
        /// <summary>Counts a callback (WinEvent hooks run outside the dispatcher, so the table above does not see them).</summary>
        internal static void Count(string name, uint evt)
        {
            if (!on) return;
            string key = name + " 0x" + evt.ToString("X");
            int n; counts.TryGetValue(key, out n); counts[key] = n + 1;
        }

        /// <summary>Times a background job when a trace is running.</summary>
        internal static T Time<T>(string name, Func<T> job)
        {
            if (!on) return job();
            long start = Stopwatch.GetTimestamp();
            try { return job(); } finally { Background(name, Stopwatch.GetTimestamp() - start); }
        }

        static void Add(Dictionary<string, Stat> into, string key, long ticks)
        {
            Stat s; if (!into.TryGetValue(key, out s)) into[key] = s = new Stat();
            s.Count++; s.Ticks += ticks; if (ticks > s.Max) s.Max = ticks;
        }

        static string Name(DispatcherOperation op)
        {
            try
            {
                var method = methodField == null ? null : methodField.GetValue(op) as Delegate;
                if (method == null) return "(unknown, " + op.Priority + ")";
                var timer = method.Target as DispatcherTimer;
                if (timer != null && tickField != null)
                {
                    var tick = tickField.GetValue(timer) as EventHandler;
                    string handlers = tick == null ? "?" : string.Join(" + ", tick.GetInvocationList().Select(h => Describe(h.Method)));
                    return "timer " + timer.Interval.TotalMilliseconds + " ms: " + handlers;
                }
                return Describe(method.Method) + " (" + op.Priority + ")";
            }
            catch { return "(unreadable)"; }
        }

        static string Describe(MethodInfo m)
        {
            var type = m.DeclaringType; string t = type == null ? "?" : type.FullName ?? type.Name;
            t = t.Replace("ClearDesk.", "").Replace("System.Windows.", "");
            return t + "." + m.Name;
        }

        static void Write(TimeSpan span, Dictionary<int, double> before, Dictionary<int, double> after, uint uiThread)
        {
            double secs = span.TotalSeconds, freq = Stopwatch.Frequency / 1000.0;
            var o = new StringBuilder();
            o.AppendLine("ClearDesk " + SettingsWindow.Version + " perf trace, " + secs.ToString("0.0") + " s, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            double total = after.Sum(kv => kv.Value - (before.ContainsKey(kv.Key) ? before[kv.Key] : 0));
            o.AppendLine(string.Format("process CPU: {0:0} ms = {1:0.00}% of one core", total, total / 10 / secs));
            long allocated = 0; try { allocated = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize - alloc; } catch { }
            using (var p = Process.GetCurrentProcess())
                o.AppendLine(string.Format("memory: managed heap {0:0.0} MB, private {1:0} MB, working set {2:0} MB, threads {3}, handles {4}; allocated {5:0.0} KB/s; GCs gen0 {6}, gen2 {7}",
                    GC.GetTotalMemory(false) / 1048576.0, p.PrivateMemorySize64 / 1048576.0, p.WorkingSet64 / 1048576.0, p.Threads.Count, p.HandleCount, allocated / 1024.0 / secs, GC.CollectionCount(0) - gc0, GC.CollectionCount(2) - gc2));
            foreach (var kv in after.Select(kv => new KeyValuePair<int, double>(kv.Key, kv.Value - (before.ContainsKey(kv.Key) ? before[kv.Key] : 0))).Where(kv => kv.Value > 1).OrderByDescending(kv => kv.Value))
            {
                HashSet<string> jobs; lock (background) jobsOn.TryGetValue((uint)kv.Key, out jobs);
                o.AppendLine(string.Format("  thread {0}{1}: {2:0} ms{3}", kv.Key, kv.Key == (int)uiThread ? " (UI)" : "", kv.Value, jobs == null ? "" : "   jobs: " + string.Join(", ", jobs)));
            }
            Action<string, Dictionary<string, Stat>> table = (title, map) =>
            {
                o.AppendLine(); o.AppendLine(title);
                o.AppendLine("  total ms   per s   count   avg ms   max ms   what");
                foreach (var kv in map.OrderByDescending(kv => kv.Value.Ticks).Take(40))
                    o.AppendLine(string.Format("  {0,8:0.0} {1,7:0.0} {2,7} {3,8:0.00} {4,8:0.0}   {5}", kv.Value.Ticks / freq, kv.Value.Count / secs, kv.Value.Count, kv.Value.Ticks / freq / kv.Value.Count, kv.Value.Max / freq, kv.Key));
            };
            table("UI thread (dispatcher operations):", ui);
            o.AppendLine(); o.AppendLine("WinEvent callbacks (UI thread, outside the dispatcher):");
            foreach (var kv in counts.OrderByDescending(kv => kv.Value)) o.AppendLine(string.Format("  {0,7} {1,7:0.0}/s   {2}", kv.Value, kv.Value / secs, kv.Key));
            lock (background) table("background:", background);
            File.WriteAllText(Path.Combine(Program.Data, "perf-trace.txt"), o.ToString(), new UTF8Encoding(false));
        }
    }
}
