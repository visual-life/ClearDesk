using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Web.Script.Serialization;

namespace ClearDesk
{
    public class RestoreState
    {
        public long IconHandle;
        public bool IconsVisible, IconsChanged;
        public int TaskbarProcessId;
        public string TaskbarPath;
        public bool TopTaskbarHidden;
        public bool WindowsHidesAtStart;      // 2.3.5: Windows' own "显示桌面图标" switch was already off when the session began (then it stays off afterwards)
    }

    public class DesktopServices : IDisposable
    {
        MouseListener listener;
        Native.EventProc eventProc;
        IntPtr eventHook;
        bool disposed, autoHidden;
        RestoreState restore = new RestoreState();
        string recovery;
        Process guardian;
        TaskbarService taskbar = new TaskbarService();
        bool taskbarActive;
        Animator animator = new Animator();
        public DesktopServices()
        {
            recovery = Path.Combine(Program.Data, "recovery-v12-" + Process.GetCurrentProcess().Id + ".json");   // 2.3.1: one file per session (two copies shared one file) and not the file old guards read
            eventProc = WinEvent;
            try { restore.WindowsHidesAtStart = DesktopIcons.WindowsHides(); } catch { }      // 2.3.5: read once, when the session starts
        }

        void EnsureRecovery()
        {
            if (guardian != null || SkipGuardian)
                return;
            var h = DesktopIcons.Handle();
            restore.IconHandle = h.ToInt64();
            restore.IconsVisible = DesktopIcons.WantedVisible;      // 2.3.1: never the live state (another ClearDesk may have hidden the icons): that put "hidden" back on exit
            WriteRecovery();
            guardian = Process.Start(new ProcessStartInfo(Path.Combine(Program.Base, "ClearDesk.exe"), "--guard " + Process.GetCurrentProcess().Id + " \"" + recovery + "\"") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
        }

        void WriteRecovery()
        {
            Directory.CreateDirectory(Program.Data);
            string tmp = recovery + ".tmp";
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(restore));
            if (File.Exists(recovery))
                File.Replace(tmp, recovery, null);
            else
                File.Move(tmp, recovery);
        }

        public void Apply()
        {
            if (Program.Preview)
                return;
            if (Program.S.Icons && listener == null)
                listener = new MouseListener(delegate
                {
                    if (!disposed && Program.S.Icons)
                        ToggleIcons();
                });
            if (!Program.S.Icons && listener != null)
            {
                listener.Dispose();
                listener = null;
                RestoreIcons();
            }

            if (Program.S.Animation && eventHook == IntPtr.Zero)
            {
                eventHook = Native.SetWinEventHook(0x16, 0x17, IntPtr.Zero, eventProc, 0, 0, 2);
                if (eventHook == IntPtr.Zero)
                {
                    Program.LogText("无法启用窗口事件监听（最小化动画不可用）。");   // 2.2.3: optional feature, never fatal
                    Program.Balloon("最小化动画暂不可用", "无法启用窗口事件监听，ClearDesk 其他功能不受影响。");
                }
            }

            if (!Program.S.Animation && eventHook != IntPtr.Zero)
            {
                Native.UnhookWinEvent(eventHook);
                eventHook = IntPtr.Zero;
                animator.Clear();
            }

            if (!Program.S.Taskbar)
                taskbarStopped = false;
            if (Program.S.Taskbar && !taskbarActive && !taskbarStopped)
            {
                taskbarTries = 0;
                StartTaskbar(true);
            }

            TopTaskbar.Sync();

            if (!Program.S.Taskbar && (taskbarActive || taskbar.ProcessId != 0))
            {
                taskbar.Dispose();
                restore.TaskbarProcessId = 0;
                if (guardian != null) { try { WriteRecovery(); } catch (Exception e) { Program.Log(e); } }
                taskbarActive = false;
                ReleaseTaskbarRole();
            }
        }

        // 2.2.3: the transparent taskbar is an optional component. Starting it can fail (killed, missing, locked, replaced, quarantined) but must never stop ClearDesk:
        // repair from the kept good copy, otherwise tell the user once, keep running and try again a few times later.
        internal bool SkipGuardian;    // tests only: do not start the --guard watchdog
        bool taskbarStopped;           // the user ended TranslucentTB themselves: respect it until the option is toggled or ClearDesk restarts
        int taskbarTries;
        DateTime taskbarNext = DateTime.MaxValue;
        string taskbarNotice;
        internal static readonly int[] TaskbarRetrySeconds = { 60, 300, 1800 };
        internal bool TaskbarActive { get { return taskbarActive; } }
        internal bool TaskbarGivenUp { get { return !taskbarActive && Program.S.Taskbar && taskbarNext == DateTime.MaxValue && taskbarTries > 0; } }
        internal TaskbarService TaskbarComponentService { get { return taskbar; } }

        /// <summary>2.2.5: a component file that cannot be read (in use, being scanned — typical right after logon) is retried after these delays (about one minute in total),
        /// silently. Only then the per-user copy is tried, and only if that fails too the user is told.</summary>
        internal static int[] BusyBackoffSeconds = { 1, 2, 4, 8, 15, 30 };
        int busyTries;
        internal int BusyTries { get { return busyTries; } }

        internal bool StartTaskbar(bool first)
        {
            try
            {
                // 2.2.5: only one ClearDesk per session manages TranslucentTB (another copy / version running at the same time would fight over the same files)
                if (!OwnTaskbarRole())
                {
                    taskbarActive = false; LastTaskbarCode = null; taskbarNext = DateTime.Now.AddSeconds(30);
                    if (!otherManagerLogged) { otherManagerLogged = true; Program.LogText("透明任务栏组件由另一个 ClearDesk 管理，本实例不启动也不提示。"); }
                    return false;
                }
                EnsureRecovery();
                if (taskbar.TryStart())
                {
                    Started(busyTries > 0 ? "第 " + busyTries + " 次重试后校验通过并启动" : null);
                    return true;
                }
                if (taskbar.Busy)
                {
                    string file = Path.Combine(taskbar.Dir, taskbar.BusyFile ?? "TranslucentTB.exe");
                    if (busyTries == 0) TaskbarTimeline.Begin("开始启动透明任务栏组件：" + file + " 读不了（被占用或正在被扫描）");
                    string holders = Holders(file);
                    if (HeldByClearDesk(file))
                    {
                        // held by another ClearDesk or by the TranslucentTB it started: that is normal, not a problem to report
                        TaskbarTimeline.Add("文件由另一个 ClearDesk / 它启动的 TranslucentTB 使用" + holders + "；视为正常，不启动第二份、不提示");
                        busyTries = 0; taskbarActive = false; LastTaskbarCode = null; taskbarNext = DateTime.Now.AddSeconds(30);
                        return false;
                    }
                    if (busyTries < BusyBackoffSeconds.Length)
                    {
                        int wait = BusyBackoffSeconds[busyTries];
                        busyTries++;
                        TaskbarTimeline.Add("第 " + busyTries + " 次读取失败" + holders + "；" + wait + " 秒后重试（不提示）");
                        taskbarActive = false; LastTaskbarCode = "TB-04";
                        taskbarNext = DateTime.Now.AddSeconds(wait);
                        return false;
                    }
                    TaskbarTimeline.Add("重试 " + busyTries + " 次后仍然读不了" + holders + "；改用备用目录 " + (taskbar.RunDirectory ?? TaskbarComponent.RunDir));
                    if (taskbar.TryStartRunCopy())
                    {
                        Started("已改用备用目录启动");
                        return true;
                    }
                    TaskbarTimeline.Add("备用目录也失败：" + taskbar.Failure);
                    busyTries = 0;
                    TaskbarFailed("TranslucentTB 组件文件一直被占用，读不出来（" + Path.GetFileName(file) + "）" + holders + "。这不是文件内容不一致，一般是杀毒软件正在扫描或另一个程序正在使用它。改用备用目录也没有成功：" + taskbar.Failure,
                        true, "TB-04", taskbar.Diag);
                    return false;
                }
                busyTries = 0;
                TaskbarFailed(taskbar.Failure ?? "未知原因", taskbar.Retryable, taskbar.Code, taskbar.Diag);
            }
            catch (Exception e)
            {
                Program.Log(e);
                TaskbarFailed(e.Message, true, "TB-06", null);
            }
            return false;
        }

        void Started(string timeline)
        {
            restore.TaskbarProcessId = taskbar.ProcessId;
            restore.TaskbarPath = taskbar.Exe;
            WriteRecovery();
            taskbarActive = true; taskbarNext = DateTime.MaxValue; taskbarNotice = null; taskbarTries = 0;
            if (timeline != null) TaskbarTimeline.Add(timeline + "：" + taskbar.Exe);
            busyTries = 0;
            if (taskbar.Repaired != null) Program.LogText("透明任务栏组件：" + taskbar.Repaired);
            if (taskbar.Code == "TB-09") Program.LogText("透明任务栏组件 [TB-09]：按设置使用了未通过哈希校验的 TranslucentTB（版本相同且签名有效）。");
            if (timeline != null) Program.LogText("透明任务栏组件启动时间线：" + Environment.NewLine + TaskbarTimeline.Text);
        }

        // ---- single manager per session (named mutex; tests / preview use their own data folder, so their own name)
        System.Threading.Mutex roleMutex; bool roleOwned, otherManagerLogged;
        internal static string RoleName { get { return "Local\\ClearDesk.TaskbarManager." + (Program.Preview || Program.QuietRun ? ((uint)(Program.Data ?? "").ToLowerInvariant().GetHashCode()).ToString("x8") : "main"); } }
        internal bool OwnTaskbarRole()
        {
            if (roleOwned) return true;
            try
            {
                if (roleMutex == null) roleMutex = new System.Threading.Mutex(false, RoleName);
                try { roleOwned = roleMutex.WaitOne(0); } catch (System.Threading.AbandonedMutexException) { roleOwned = true; }
            }
            catch (Exception e) { Program.Log(e); roleOwned = true; }
            return roleOwned;
        }
        internal void ReleaseTaskbarRole() { try { if (roleOwned) roleMutex.ReleaseMutex(); } catch { } roleOwned = false; }
        internal static Func<string, List<FileLockers.Holder>> HoldersOf = FileLockers.Of;
        static bool HeldByClearDesk(string file)
        {
            try
            {
                int me = System.Diagnostics.Process.GetCurrentProcess().Id;
                var h = HoldersOf(file);
                return h.Count > 0 && h.All(x => x.Pid != me && (Path.GetFileName(x.Path).Equals("ClearDesk.exe", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(x.Path).Equals("TranslucentTB.exe", StringComparison.OrdinalIgnoreCase) || x.Name.StartsWith("ClearDesk", StringComparison.OrdinalIgnoreCase) || x.Name.StartsWith("TranslucentTB", StringComparison.OrdinalIgnoreCase)));
            }
            catch { return false; }
        }

        static string Holders(string file)
        {
            try
            {
                var h = FileLockers.Of(file);
                return h.Count == 0 ? "（未查到占用它的进程；可能是系统或安全软件的驱动在扫描）" : "（占用者：" + string.Join("；", h.Select(x => x.ToString())) + "）";
            }
            catch { return ""; }
        }

        internal string LastTaskbarCode;
        void TaskbarFailed(string why, bool retry, string code, string diag)
        {
            taskbarActive = false;
            LastTaskbarCode = code;
            // errors.log gets the code, the reason and (when known) the per-file facts: folder, expected / actual SHA-256, size, version, signature, running copies
            Program.LogText("透明任务栏组件未启动" + (code != null ? " [" + code + "]" : "") + "：" + why + (diag != null ? Environment.NewLine + diag.TrimEnd() : ""));
            if (retry && taskbarTries < TaskbarRetrySeconds.Length)
                taskbarNext = DateTime.Now.AddSeconds(TaskbarRetrySeconds[taskbarTries]);
            else
                taskbarNext = DateTime.MaxValue;
            taskbarTries++;
            if (taskbarNotice != why)
            {
                taskbarNotice = why;
                Program.Balloon(BalloonTitle(code), why + "\nClearDesk 其他功能不受影响，稍后会自动重试。点这里打开日志；托盘菜单里有“修复透明任务栏组件”。", Program.OpenLog);
            }
        }

        /// <summary>2.2.5: the notice says which kind of problem it is — a file in use is not a file with different content.</summary>
        internal static string BalloonTitle(string code)
        {
            switch (code)
            {
                case "TB-04": return "透明任务栏暂不可用：组件文件被占用 [TB-04]";
                case "TB-03": return "透明任务栏暂不可用：组件文件内容与出厂清单不一致 [TB-03]";
                case "TB-02": return "透明任务栏暂不可用：组件文件缺失 [TB-02]";
                case "TB-07": return "透明任务栏未启动：已有其他 TranslucentTB 在运行 [TB-07]";
                default: return "透明任务栏暂不可用" + (code != null ? " [" + code + "]" : "");
            }
        }

        void TickTaskbar()
        {
            if (!Program.S.Taskbar) return;
            if (taskbarActive && taskbar.Exited)
            {
                int code = taskbar.ExitCode;
                taskbarActive = false; taskbarStopped = true; restore.TaskbarProcessId = 0;
                try { WriteRecovery(); } catch { }
                if (code != 0 && (DateTime.Now - taskbar.StartedAt).TotalSeconds < 30)
                {
                    // 2.2.4: it ended by itself right after starting. TranslucentTB does that after its own "已更新，请重启 Windows" box: Explorer still has an older
                    // ExplorerTAP / ExplorerHooks of another TranslucentTB loaded (for example the Store version that was just uninstalled).
                    string why = "TranslucentTB 启动后马上自己退出了（退出码 " + code + "）。常见原因：资源管理器里还留着旧版 TranslucentTB 的组件（比如刚卸载的商店版），它会弹出“已更新，请重启 Windows”。请注销或重启电脑后再开启。";
                    string diag = null; try { diag = TaskbarComponent.Running(taskbar.RunFrom ?? taskbar.Dir); } catch { }
                    LastTaskbarCode = "TB-08";
                    Program.LogText("透明任务栏组件未保持运行 [TB-08]：" + why + (string.IsNullOrEmpty(diag) ? "" : Environment.NewLine + diag.TrimEnd()));
                    Program.Balloon("透明任务栏没有启动 [TB-08]", why, Program.OpenLog);
                    return;
                }
                // killed (Task Manager, another tool): nothing to restore, and do not fight the user by relaunching it
                Program.LogText("透明任务栏组件已被结束，ClearDesk 不会自动重新拉起；在设置里关闭再打开即可恢复。");
                return;
            }
            if (!taskbarActive && !taskbarStopped && DateTime.Now >= taskbarNext)
            {
                taskbarNext = DateTime.MaxValue;
                StartTaskbar(false);
            }
        }

        /// <summary>2.2.4 "修复透明任务栏组件": re-extract the factory copy over the install folder (and refresh the kept copy), check it again, restart the component when the option is on.
        /// Returns the report that is shown to the user and also written to errors.log.</summary>
        internal string RepairTaskbar()
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var pack = taskbar.PackSource();
                string cache = taskbar.CacheDir ?? TaskbarComponent.CacheDir;
                sb.AppendLine("修复前：");
                sb.Append(TaskbarComponent.Describe(taskbar.Dir, cache, pack, false));
                string how = null; bool wrote = false;
                if (pack != null && pack.SelfCheck())
                {
                    try { TaskbarComponent.ExtractMissingOrWrong(pack, taskbar.Dir); wrote = true; how = "已从 出厂副本（taskbar-factory.zip）重新释放组件到安装文件夹。"; }
                    catch (Exception e) { how = "写入安装文件夹失败（" + e.Message + "），改用每用户副本。"; }
                }
                else if (!TaskbarComponent.Repair(taskbar.Dir, cache, pack, out how)) { }
                else wrote = true;
                string note;
                var c = TaskbarComponent.Ensure(taskbar.Dir, cache, pack, taskbar.AllowUnverified(), taskbar.RunDirectory ?? TaskbarComponent.RunDir, out note);
                sb.AppendLine();
                sb.AppendLine("修复过程：" + (how ?? "没有可用的出厂副本或备份，无法重新释放。") + (note != null ? " " + note : ""));
                sb.AppendLine("修复后：" + c.Code + " " + c.Text + (c.Dir != null && !string.Equals(c.Dir.TrimEnd('\\'), taskbar.Dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? "（使用 " + c.Dir + "）" : ""));
                if (c.Ok && Program.S.Taskbar && !taskbarActive)
                {
                    taskbarStopped = false; taskbarTries = 0; taskbarNotice = null;
                    sb.AppendLine(StartTaskbar(false) ? "透明任务栏已启动。" : "组件已修好，但启动没有成功：" + (taskbar.Failure ?? "") + (taskbar.Code != null ? " [" + taskbar.Code + "]" : ""));
                }
                else if (c.Ok && !Program.S.Taskbar) sb.AppendLine("组件已修好。在设置里打开“透明任务栏”即可使用。");
                if (!c.Ok) sb.AppendLine("仍然不一致：请把 errors.log（托盘/通知里点“打开日志”）发给开发者。");
            }
            catch (Exception e) { Program.Log(e); sb.AppendLine("修复时出错：" + e.Message); }
            string text = sb.ToString();
            Program.LogText("修复透明任务栏组件：" + Environment.NewLine + text.TrimEnd());
            return text;
        }

        public void MarkTopTaskbar(bool hidden)
        {
            if (Program.Preview || disposed || (!hidden && !restore.TopTaskbarHidden))
                return;
            EnsureRecovery();
            restore.TopTaskbarHidden = hidden;
            WriteRecovery();
        }

        public void ToggleIcons()
        {
            var h = DesktopIcons.Handle();
            if (h != IntPtr.Zero)
                SetIcons(!DesktopIcons.IsVisible(h), false);
        }

        public void SetIcons(bool visible, bool automatic)
        {
            if (Program.Preview)
                return;
            var h = DesktopIcons.Handle();
            if (h == IntPtr.Zero)
                return;
            EnsureRecovery();
            if (!restore.IconsChanged) DesktopIcons.MarkTouched(restore.WindowsHidesAtStart);      // 2.3.5: removed again once the icons are put back (exit or crash guard)
            restore.IconsChanged = true;
            restore.IconHandle = h.ToInt64();
            WriteRecovery();
            DesktopIcons.Show(h, visible);
            autoHidden = !visible && automatic;
        }

        void RestoreIcons()
        {
            if (restore.IconsChanged)
            {
                DesktopIcons.Restore(restore.WindowsHidesAtStart);      // 2.3.5: visible, and Windows' own switch back on if it was turned off meanwhile (unless it was off when this session began)
                DesktopIcons.ClearMarker();
                restore.IconsChanged = false;
                autoHidden = false;
                WriteRecovery();
            }
        }

        public void Tick()
        {
            if (disposed)
                return;
            try { TickTaskbar(); } catch (Exception e) { Program.Log(e); }
            if (Program.S.Icons && Program.S.AutoHide)
            {
                var li = new Native.LASTINPUT
                {
                    size = (uint)Marshal.SizeOf(typeof(Native.LASTINPUT))
                };
                if (Native.GetLastInputInfo(ref li))
                {
                    uint idle = unchecked((uint)Environment.TickCount - li.time);
                    if (idle > Program.S.IdleSeconds * 1000)
                    {
                        var h = DesktopIcons.Handle();
                        if (h != IntPtr.Zero && DesktopIcons.IsVisible(h))
                            SetIcons(false, true);
                    }
                    else if (autoHidden && Program.S.RestoreOnInput)
                        SetIcons(true, false);
                }
            }
        }

        void WinEvent(IntPtr hook, uint evt, IntPtr h, int obj, int child, uint thread, uint time)
        {
            if (disposed || h == IntPtr.Zero || !Program.S.Animation)
                return;
            if (evt == 0x17 && !Program.S.RestoreAnimation)
                return;
            Program.App.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (!disposed)
                    animator.CaptureAndPlay(h, evt == 0x17);
            }));
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (listener != null)
                listener.Dispose();
            if (eventHook != IntPtr.Zero)
                Native.UnhookWinEvent(eventHook);
            animator.Clear();
            RestoreIcons();
            taskbar.Dispose();
            try { TopTaskbar.Stop(); } catch { }
            try { UiaCom.HealFlyouts(); } catch { }      // 2.3.5
            if (File.Exists(recovery))
                File.Delete(recovery);
            if (guardian != null)
                guardian.Dispose();
        }

        public static void Guard(string[] args)
        {
            if (args.Length != 3)
                return;
            int pid;
            if (!int.TryParse(args[1], out pid))
                return;
            try
            {
                using (var p = Process.GetProcessById(pid))
                    p.WaitForExit();
            }
            catch
            {
            }

            string path = args[2];
            try { UiaCom.HealFlyouts(); } catch { }      // 2.3.5: a flyout left with an empty region by 2.3.4 (or anything else)
            ApplyRestore(path, true);
        }

        /// <summary>2.3.5: puts back what the session described in <paramref name="path"/> changed (icons, taskbar). Used by the crash guard and, for sessions that died without a guard, at start-up.</summary>
        internal static void ApplyRestore(string path, bool closeTaskbar)
        {
            try
            {
                if (!File.Exists(path))
                    return;
                var r = new JavaScriptSerializer().Deserialize<RestoreState>(File.ReadAllText(path));
                if (r.IconsChanged)
                {
                    DesktopIcons.Restore(r.WindowsHidesAtStart);
                    DesktopIcons.ClearMarker();
                }
                if (closeTaskbar)
                    TaskbarService.CloseOwned(r.TaskbarProcessId, r.TaskbarPath);
                if (r.TopTaskbarHidden)
                    TopTaskbar.Restore();
                File.Delete(path);
            }
            catch
            {
            }
        }

        /// <summary>2.3.5, at start-up: recovery files of sessions that are gone (killed together with their guard, power loss) are applied and removed. Files of running programs are left alone.</summary>
        internal static int HealOrphans()
        {
            int n = 0;
            try
            {
                int me = Process.GetCurrentProcess().Id;
                foreach (var f in Directory.GetFiles(Program.Data, "recovery-v12-*.json"))
                {
                    int pid;
                    if (!int.TryParse(Path.GetFileNameWithoutExtension(f).Substring("recovery-v12-".Length), out pid) || pid == me) continue;
                    bool alive = false;
                    try { using (var p = Process.GetProcessById(pid)) alive = !p.HasExited && p.ProcessName.StartsWith("ClearDesk", StringComparison.OrdinalIgnoreCase); } catch { }
                    if (alive) continue;
                    ApplyRestore(f, false);      // the taskbar helper of a gone session is not ours to close (its process id may belong to something else by now)
                    n++;
                }
            }
            catch { }
            return n;
        }
    }

    public class Snapshot
    {
        public BitmapSource Image;
        public Rect Rect;
    }

    public class Animator
    {
        Dictionary<IntPtr, Snapshot> cache = new Dictionary<IntPtr, Snapshot>();
        bool capturing;
        List<Window> overlays = new List<Window>();
        int generation;
        public void Clear()
        {
            generation++;
            cache.Clear();
            foreach (var w in overlays.ToArray())
                w.Close();
            overlays.Clear();
        }

        public async void CaptureAndPlay(IntPtr h, bool reverse)
        {
            if (reverse)
            {
                Play(h, true);
                return;
            }

            if (capturing)
                return;
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (h == IntPtr.Zero || pid == (uint)Process.GetCurrentProcess().Id)
                return;
            var c = Native.Class(h);
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd")
                return;
            Native.RECT r;
            if (!Native.GetWindowRect(h, out r))
                return;
            int width = r.R - r.L, height = r.B - r.T;
            if (width < 100 || height < 80 || width > 4500 || height > 3000)
                return;
            capturing = true;
            int epoch = generation;
            try
            {
                var image = await Task.Run(delegate
                {
                    using (var bitmap = new System.Drawing.Bitmap(width, height))
                    {
                        using (var g = System.Drawing.Graphics.FromImage(bitmap))
                        {
                            var dc = g.GetHdc();
                            bool ok;
                            try
                            {
                                ok = Native.PrintWindow(h, dc, 2);
                            }
                            finally
                            {
                                g.ReleaseHdc(dc);
                            }

                            if (!ok)
                                return null;
                        }

                        var hb = bitmap.GetHbitmap();
                        try
                        {
                            var src = Imaging.CreateBitmapSourceFromHBitmap(hb, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(width, height));
                            src.Freeze();
                            return src;
                        }
                        finally
                        {
                            Native.DeleteObject(hb);
                        }
                    }
                });
                if (image != null && epoch == generation && Program.S.Animation)
                {
                    if (cache.Count > 3)
                        cache.Clear();
                    var scale = PresentationSource.FromVisual(Program.App.Windows.OfType<Window>().FirstOrDefault());
                    double sx = scale == null ? 1 : scale.CompositionTarget.TransformFromDevice.M11;
                    double sy = scale == null ? 1 : scale.CompositionTarget.TransformFromDevice.M22;
                    cache[h] = new Snapshot
                    {
                        Image = image,
                        Rect = new Rect(r.L * sx, r.T * sy, width * sx, height * sy)
                    };
                    Play(h, false);
                }
            }
            catch (Exception e)
            {
                Program.Log(e);
            }
            finally
            {
                capturing = false;
            }
        }

        public void Play(IntPtr h, bool reverse)
        {
            Snapshot s;
            if (!cache.TryGetValue(h, out s) || overlays.Count > 1)
                return;
            var wa = SystemParameters.WorkArea;
            var rect = s.Rect;
            double endX = wa.Left + wa.Width / 2, endY = wa.Bottom - 25;
            double left = Math.Min(rect.Left, endX - 40), top = Math.Min(rect.Top, endY);
            double width = Math.Max(rect.Right, endX + 40) - left, height = Math.Max(rect.Bottom, endY + 40) - top;
            var w = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                Left = left,
                Top = top,
                Width = width,
                Height = height,
                IsHitTestVisible = false
            };
            var canvas = new Canvas();
            w.Content = canvas;
            const int count = 40;
            var images = new List<Image>();
            for (int i = 0; i < count; i++)
            {
                int y = i * s.Image.PixelHeight / count, y2 = (i + 1) * s.Image.PixelHeight / count;
                var crop = new CroppedBitmap(s.Image, new Int32Rect(0, y, s.Image.PixelWidth, y2 - y));
                var img = new Image
                {
                    Source = crop,
                    Stretch = Stretch.Fill
                };
                canvas.Children.Add(img);
                images.Add(img);
            }

            overlays.Add(w);
            w.Show();
            var wh = new WindowInteropHelper(w).Handle;
            Native.SetLong(wh, -20, new IntPtr(Native.GetLong(wh, -20).ToInt64() | 0x20 | 0x8000000 | 0x80));
            // 2.4.6: one step per displayed frame (FrameClock; was a 16 ms timer, which Windows runs every 15.6 ms: a frame skipped now and then)
            var watch = Stopwatch.StartNew();
            bool running = true;
            Func<bool> step = null;
            step = () =>
            {
                if (!running) return false;
                double q = Math.Min(1, watch.Elapsed.TotalMilliseconds / Program.S.AnimationMs);
                double p = reverse ? 1 - q : q;
                double smooth = p * p * (3 - 2 * p);
                for (int i = 0; i < count; i++)
                {
                    double f = (double)i / count;
                    double taper = Math.Pow(smooth, Math.Max(.3, 1.6 - f));
                    double stripWidth = rect.Width * (1 - taper) + 46 * taper;
                    double center = rect.Left + rect.Width / 2 + (endX - (rect.Left + rect.Width / 2)) * taper;
                    double y = (rect.Top + f * rect.Height) * (1 - smooth) + (endY + f * 8) * smooth;
                    var im = images[i];
                    im.Width = stripWidth;
                    im.Height = Math.Max(.7, rect.Height / count * (1 - smooth) + 8.0 / count * smooth + 1);
                    Canvas.SetLeft(im, center - left - stripWidth / 2);
                    Canvas.SetTop(im, y - top);
                }

                w.Opacity = 1 - .25 * smooth;
                if (q >= 1)
                {
                    running = false;
                    overlays.Remove(w);
                    w.Close();
                }
                return running;
            };
            w.Closed += delegate
            {
                running = false; FrameClock.Stop(step);
                overlays.Remove(w);
            };
            if (step()) FrameClock.Run(step);
        }
    }
}
