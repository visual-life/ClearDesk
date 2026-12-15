using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ClearDesk
{
    public partial class DockWindow : GlassWindow
    {
        readonly Canvas canvas = new Canvas();
        readonly List<Button> buttons = new List<Button>();
        readonly List<double> sizes = new List<double>();
        readonly List<Border> dots = new List<Border>();
        readonly RunningApps running = new RunningApps();
        List<DockEntry> entries = new List<DockEntry>();
        Border plate, separator, marker;
        GlassPane dockGlass;
        DockBackdrop liveBackdrop, pendingBackdrop;
        Native.RECT? retainedBackdropBounds;
        DispatcherTimer backdropRefresh, backdropSwap;
        DesktopVisibility desktop;
        double cursor = double.NaN, baseSize;
        bool rendering, dragging, rebuilding;
        TimeSpan lastFrame;
        int frames, dropIndex, pinnedCount, separatorBefore = -1;
        Button dragSource;
        Point dragDown;
        public int AnimatedFrames
        {
            get
            {
                return frames;
            }
        }

        public DockWindow() : base(Program.Widget("dock", 0, 0, 620, 140), "Dock")
        {
            Frame.BorderThickness = new Thickness(0);
            Root.Children.Clear();
            Root.Clip = null;
            Root.Children.Add(canvas);
            Root.Background = null;
            Layout.Visibility = Visibility.Collapsed;
            plate = new Border
            {
                CornerRadius = new CornerRadius(25),
                BorderThickness = new Thickness(1),
                BorderBrush = GlassSurface.Highlight()
            };
            dockGlass = new GlassPane(State.Material, false);
            Surface = dockGlass;
            plate.Child = dockGlass;
            canvas.Children.Add(plate);
            separator = new Border
            {
                Width = 1,
                Background = new SolidColorBrush(Color.FromArgb(85, 255, 255, 255)),
                IsHitTestVisible = false
            };
            marker = new Border
            {
                Width = 3,
                Height = 42,
                Background = Brushes.White,
                CornerRadius = new CornerRadius(2),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            AllowDrop = true;
            DragOver += delegate (object s, DragEventArgs e)
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
                e.Handled = true;
            };
            Drop += delegate (object s, DragEventArgs e)
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    foreach (string p in (string[])e.Data.GetData(DataFormats.FileDrop))
                        if ((File.Exists(p) || Directory.Exists(p)) && !Program.S.Pins.Contains(p) && Program.S.Pins.Count < 32)
                            Program.S.Pins.Add(p);
                    Program.Save();
                    Rebuild();
                }
            };
            MouseMove += delegate (object s, MouseEventArgs e)
            {
                // Render/regression modes drive hover explicitly; do not let the user's pointer race those checks.
                if (Program.Rendering || transitioning)
                    return;
                cursor = e.GetPosition(canvas).X;
                StartFrames();
            };
            MouseLeave += delegate
            {
                if (Program.Rendering) return;
                EaseHoverOut();
            };
            ContextMenu.Items.Insert(0, Item("打开桌面启动台", Program.Launchpad));
            running.Changed += delegate { ScheduleRebuild(); };
            attentionHandler = delegate { Dispatcher.BeginInvoke(new Action(async delegate
            {
                if (WasClosed) return;
                if (!AnyAttentionMatched())
                {
                    // 2.4.6: QQ / WeChat flashing from the tray without a Dock icon (already in the tray when ClearDesk started): give it its icon
                    bool adopt = false;
                    foreach (var w in Attention.Windows) adopt |= running.AdoptFlashing(w);
                    if (adopt) announceOnRebuild = true;      // its icon only exists after the rebuild: announce (slide out) then
                    await running.RequestRefresh();
                    if (adopt && !WasClosed && !AnyAttentionMatched()) await running.RequestRefresh();      // a scan already under way did not see the queue
                }
                if (!WasClosed) ApplyAttention(true);
            })); };
            running.ActivationNotice += message => Toast("\uE783", message);
            Attention.Changed += attentionHandler;
            Closed += delegate
            {
                Attention.Changed -= attentionHandler;
                if (attentionTimer != null) attentionTimer.Stop();
                if (rebuildTimer != null) rebuildTimer.Stop();
                if (backdropRefresh != null) backdropRefresh.Stop();
                CancelBackdropSwap();
                StopFrames();
                FinishTransition(false);
                running.Dispose();
                if (desktop != null)
                    desktop.Dispose();
                if (autoHide != null)
                    autoHide.Dispose();
                if (liveBackdrop != null)
                {
                    liveBackdrop.Dispose();
                    liveBackdrop = null;
                }
            };
            Loaded += delegate
            {
                var hs = System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle);
                if (hs != null) hs.AddHook((IntPtr h, int m, IntPtr w, IntPtr l, ref bool handled) =>
                {
                    if (m == 0x47 && liveBackdrop != null)
                    {
                        liveBackdrop.Reorder(h);
                        pendingBackdrop?.Reorder(liveBackdrop.Handle);
                    }
                    // 2.4.6: display, work-area (WM_SETTINGCHANGE) or DPI change: check the Dock's place now, not at the next poll
                    if ((m == 0x7E || m == 0x1A || m == 0x2E0) && geometryTimer != null) Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(CheckGeometry));
                    return IntPtr.Zero;
                });
                Rebuild();
                UpdateBackdrop();
                if (!Program.Rendering)
                {
                    running.Start();
                    desktop = new DesktopVisibility(this);
                    desktop.Start();
                    autoHide = new DockAutoHide(this);
                    autoHide.Start();
                }
                WatchGeometry();
            };
            IsVisibleChanged += delegate
            {
                ResetMagnification();
                CancelDrag();
                SyncBackdrop();
                if (IsVisible) RequestBackdropRefresh();
                else if (backdropRefresh != null) backdropRefresh.Stop();
            };
            Deactivated += delegate { EaseHoverOut(); };
            SizeChanged += delegate
            {
                Root.Clip = null;
            };
            plate.LayoutUpdated += delegate { SyncBackdrop(); };
            LocationChanged += delegate { SyncBackdrop(); };
            PreviewMouseMove += DragMoveIcon;
            PreviewMouseLeftButtonUp += DropIcon;
            PreviewKeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape)
                {
                    CancelDrag();
                    e.Handled = true;
                }
            };
            LostMouseCapture += delegate (object s, MouseEventArgs e)
            {
                if (dragging && e.OriginalSource == this)
                    CancelDrag();
            };
            Rebuild();
        }

        // 2.2.2: the running-apps list changes whenever any window of any program opens or closes (even when the Dock shows the same icons). Rebuilding on
        // every such change reset the hover magnification and re-laid the plate — the Dock "jumped". Changes are now coalesced for 250 ms and the Dock is
        // only rebuilt when what it shows (which apps, pinned, running dot) really differs.
        DispatcherTimer rebuildTimer; string builtSignature; internal int RebuildCount, SkippedRebuilds;
        internal static string Signature(IEnumerable<DockEntry> list)
        {
            return string.Join("|", list.Select(ItemKey));
        }
        void ScheduleRebuild()
        {
            if (WasClosed) return;
            if (rebuildTimer == null)
            {
                rebuildTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
                rebuildTimer.Tick += delegate { rebuildTimer.Stop(); RebuildIfChanged(); };
            }
            rebuildTimer.Stop(); rebuildTimer.Start();
        }
        internal bool RebuildIfChanged()
        {
            if (WasClosed || dragging || buttons.Any(b => b.ContextMenu != null && b.ContextMenu.IsOpen)) return false;
            var snapshot = running.Entries(Program.S.Pins);
            if (Signature(snapshot) == builtSignature)
            {
                RefreshEntryState(snapshot);
                SkippedRebuilds++;
                return false;
            }
            if (transitioning)
            {
                appUpdatePending = true;
                return false;
            }
            Rebuild(snapshot);
            return true;
        }

        void RefreshEntryState(List<DockEntry> snapshot)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                UpdateEntry(buttons[i + 1], snapshot[i]);
                if (!transitioning) dots[i + 1].Visibility = entries[i].IsRunning ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        DockEntry UpdateEntry(Button button, DockEntry latest, bool refreshMenu = false)
        {
            var entry = (DockEntry)button.Tag;
            var before = entry.Running?.Windows;
            var after = latest.Running?.Windows;
            entry.Identity = latest.Identity;
            entry.Running = latest.Running;
            if (!entry.Pinned)
            {
                string title = entry.Title;
                if (!Equals(button.ToolTip, title)) button.ToolTip = title;
            }
            if (refreshMenu || ((before?.Count > 1 || after?.Count > 1) && (before == null || after == null || !before.SequenceEqual(after))))
                BindEntryMenu(button, entry);
            return entry;
        }

        DockAutoHide autoHide;
        protected override bool UsesSavedPosition { get { return false; } }
        protected override void RestorePosition() { ApplyOffset(); }
        internal double ShownTop { get; private set; }
        internal double HiddenTop { get; private set; }
        internal double DockInteractionWidth { get { return targetWidth; } }
        internal DockAutoHide AutoHide { get { return autoHide; } }
        internal DockAutoHide TestAutoHide() { if (autoHide == null) autoHide = new DockAutoHide(this); return autoHide; }
        internal void ApplyOffset()
        {
            if (WasClosed) return;
            Place(Geometry());
            if (autoHide != null) autoHide.Evaluate();
        }

        void Place(DockGeometry geometry)
        {
            Left = DockPlacement.CenteredLeft(geometry, Width);
            ShownTop = DockPlacement.Top(geometry, Height, Program.S.DockOffset);
            double previousHiddenTop = HiddenTop;
            HiddenTop = DockPlacement.MonitorBottomDip(geometry) + 4;
            bool hidden = autoHide != null && autoHide.Hidden;
            double target = hidden ? HiddenTop : ShownTop;
            if (hidden && Math.Abs(previousHiddenTop - HiddenTop) < .5) return;
            if (Math.Abs(Top - target) < .5) return;
            BeginAnimation(TopProperty, null);
            Top = target;
        }

        // 2.3.2: the Dock rests on the physical bottom of the screen (taskbar hidden / on another edge) or on top of the visible bottom taskbar - never on a stale work area.
        internal DockGeometry Geometry() { return DockPlacement.Provider(this); }
        string geometrySig = "";
        DispatcherTimer geometryTimer;
        void WatchGeometry()
        {
            if (geometryTimer != null) return;
            // 2.4.6: every second (was 0.4 s); display, work-area and DPI changes are checked at once through the window's messages
            geometryTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1000) };
            geometryTimer.Tick += delegate { CheckGeometry(); };
            geometryTimer.Start();
            Closed += delegate { geometryTimer.Stop(); };
        }
        void CheckGeometry()
        {
            {
                if (WasClosed) return;
                var geometry = Geometry();
                if (DockPlacement.Signature(geometry) != geometrySig)
                {
                    GeometryChanges++;
                    Rebuild();
                    return;
                }
                bool driftedHorizontally = Math.Abs(Left - DockPlacement.CenteredLeft(geometry, Width)) > .75;
                bool driftedVertically = (autoHide == null || !autoHide.Hidden)
                    && !DependencyPropertyHelper.GetValueSource(this, TopProperty).IsAnimated && Math.Abs(Top - ShownTop) > .75;
                if (driftedHorizontally || driftedVertically) ApplyOffset();
            }
        }
        internal int GeometryChanges;
        internal void TestCheckGeometry() { if (DockPlacement.Signature(Geometry()) != geometrySig) { GeometryChanges++; Rebuild(); } }
        /// <summary>Bottom of the visible plate, physical pixels (what the user sees against the screen edge).</summary>
        internal double TestPlateBottomPx { get { var g = Geometry(); return (Top + Canvas.GetTop(plate) + plate.Height) * (g.Scale > 0 ? g.Scale : 1); } }
        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) { base.OnDpiChanged(oldDpi, newDpi); if (IsLoaded) Dispatcher.BeginInvoke(new Action(delegate { if (!WasClosed) Rebuild(); }), DispatcherPriority.Background); }

        internal void RefreshAutoHide() { if (autoHide != null) autoHide.Evaluate(); }

        protected override void Material(string material)
        {
            base.Material(material);
            UpdateBackdrop();
        }

        protected override ContextMenu Menu()
        {
            var menu = base.Menu();
            var materials = (MenuItem)menu.Items[0];
            ((MenuItem)materials.Items[0]).Header = "玻璃 · 实时清透";
            ((MenuItem)materials.Items[1]).Header = "磨砂 · 实时模糊";
            return menu;
        }

        void UpdateBackdrop()
        {
            if (!IsLoaded || WasClosed) return;
            if (State.Material == "frosted" && liveBackdrop == null)
                liveBackdrop = new DockBackdrop();
            if (State.Material != "frosted" && liveBackdrop != null)
            {
                CancelBackdropSwap();
                liveBackdrop.Dispose();
                liveBackdrop = null;
                retainedBackdropBounds = null;
            }
            SyncBackdrop();
        }

        internal void SyncBackdrop()
        {
            if (liveBackdrop == null || WasClosed) return;
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (!IsVisible || plate.ActualWidth < 1 || plate.ActualHeight < 1)
            {
                CancelBackdropSwap();
                liveBackdrop.Sync(handle, Rect.Empty, 1, false);
                return;
            }
            var topLeft = plate.PointToScreen(new Point());
            var bottomRight = plate.PointToScreen(new Point(plate.ActualWidth, plate.ActualHeight));
            var bounds = new Rect(topLeft, bottomRight);
            double scale = bounds.Width / plate.ActualWidth;
            liveBackdrop.Sync(handle, bounds, scale, true, retainedBackdropBounds);
            pendingBackdrop?.Sync(liveBackdrop.Handle, bounds, scale, true, retainedBackdropBounds);
        }

        internal void RequestBackdropRefresh()
        {
            if (!IsLoaded || !IsVisible || WasClosed || liveBackdrop == null) return;
            if (backdropRefresh == null)
            {
                backdropRefresh = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(160) };
                backdropRefresh.Tick += delegate
                {
                    if (transitioning) return;
                    backdropRefresh.Stop();
                    if (!IsVisible || WasClosed || (autoHide != null && autoHide.Hidden)) return;
                    RefreshBackdropSample();
                };
            }
            backdropRefresh.Stop();
            backdropRefresh.Start();
        }

        void RefreshBackdropSample()
        {
            if (liveBackdrop == null || !liveBackdrop.Shown || !liveBackdrop.Enabled || pendingBackdrop != null) return;
            // Show the replacement underneath the current host. It samples the real desktop
            // without a frame in which the Dock plate has no native background.
            var replacement = new DockBackdrop();
            if (!replacement.Enabled)
            {
                replacement.Dispose();
                return;
            }
            pendingBackdrop = replacement;
            SyncBackdrop();
            if (pendingBackdrop == null) return;
            if (backdropSwap == null)
            {
                backdropSwap = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(96) };
                backdropSwap.Tick += delegate { CompleteBackdropSwap(); };
            }
            backdropSwap.Start();
        }

        void CompleteBackdropSwap()
        {
            if (transitioning) return;
            backdropSwap.Stop();
            if (pendingBackdrop == null) return;
            if (WasClosed || !IsVisible || liveBackdrop == null || !Native.IsWindowVisible(pendingBackdrop.Handle)
                || (autoHide != null && autoHide.Hidden))
            {
                CancelBackdropSwap();
                return;
            }
            var previous = liveBackdrop;
            liveBackdrop = pendingBackdrop;
            pendingBackdrop = null;
            previous.Dispose();
            SyncBackdrop();
            BackdropRefreshCount++;
        }

        void CancelBackdropSwap()
        {
            backdropSwap?.Stop();
            pendingBackdrop?.Dispose();
            pendingBackdrop = null;
        }

        internal int BackdropRefreshCount { get; private set; }
        internal IntPtr TestBackdropHandle { get { return liveBackdrop == null ? IntPtr.Zero : liveBackdrop.Handle; } }
        internal IntPtr TestPendingBackdropHandle { get { return pendingBackdrop == null ? IntPtr.Zero : pendingBackdrop.Handle; } }
        internal bool TestPendingBehindCurrent { get { return pendingBackdrop != null && pendingBackdrop.IsDirectlyBelow(liveBackdrop.Handle); } }
        internal bool TestLiveFrost { get { return liveBackdrop != null && liveBackdrop.Enabled; } }

        // ---- 2.3.3: attention (an app flashes its taskbar button)
        readonly List<Border> halos = new List<Border>();
        Action attentionHandler; DispatcherTimer attentionTimer; bool announceOnRebuild;
        internal const double SteadyAfterSeconds = 12;
        internal int AttentionApplied;
        bool AnyAttentionMatched()
        {
            foreach (var w in Attention.Windows)
                foreach (var e in entries) if (Attention.Matches(e, w)) return true;
            return Attention.Windows.Length == 0;
        }
        internal bool ItemAttention(int entryIndex) { return entryIndex >= 0 && entryIndex + 1 < halos.Count && (bool)halos[entryIndex + 1].Tag; }
        internal Button TestButton(int i) { return buttons[i]; }
        internal Border TestHalo(int entryIndex) { return halos[entryIndex + 1]; }
        internal int AttentionItems { get { return halos.Count(h => (bool)h.Tag); } }
        internal List<DockEntry> TestEntries { get { return entries; } }
        internal void ApplyAttention(bool announce)
        {
            AttentionApplied++;
            bool enabled = Program.S.DockAttention;
            bool started = false, any = false;
            for (int i = 1; i < buttons.Count && i - 1 < entries.Count && i < halos.Count; i++)
            {
                DateTime? since = enabled ? Attention.Since(entries[i - 1]) : null;
                var halo = halos[i]; bool was = (bool)halo.Tag, on = since != null;
                if (on) any = true;
                if (on && !was) { halo.Tag = true; StartHalo(halo, buttons[i], Attention.Now() - since.Value); started = true; }
                else if (!on && was) { halo.Tag = false; StopHalo(halo); }
            }
            if (any)
            {
                if (attentionTimer == null)
                {
                    attentionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(900) };
                    attentionTimer.Tick += delegate { if (WasClosed) { attentionTimer.Stop(); return; } if (Attention.Prune()) ApplyAttention(false); else if (AttentionItems == 0) attentionTimer.Stop(); };
                }
                if (!attentionTimer.IsEnabled) attentionTimer.Start();
            }
            else if (attentionTimer != null) attentionTimer.Stop();
            if (announce && started && Program.S.DockAttentionPeek && autoHide != null) autoHide.PeekFor(4500);
        }

        void StartHalo(Border halo, Button button, TimeSpan elapsed)
        {
            halo.Visibility = Visibility.Visible;
            double left = SteadyAfterSeconds - elapsed.TotalSeconds;
            if (Program.Rendering || !SystemParameters.ClientAreaAnimation || left <= 0) { halo.BeginAnimation(OpacityProperty, null); halo.Opacity = .85; return; }
            var pulse = new DoubleAnimation(.3, 1, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(left)), EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }, FillBehavior = FillBehavior.Stop };
            pulse.Completed += delegate { if ((bool)halo.Tag) { halo.BeginAnimation(OpacityProperty, null); halo.Opacity = .85; } };
            halo.Opacity = .3;
            halo.BeginAnimation(OpacityProperty, pulse);
            if (elapsed.TotalSeconds < 1.5 && double.IsNaN(cursor))
            {
                var tt = new TranslateTransform(); button.RenderTransform = tt;
                var hop = new DoubleAnimation(0, -14, TimeSpan.FromMilliseconds(260)) { AutoReverse = true, RepeatBehavior = new RepeatBehavior(3), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop };
                tt.BeginAnimation(TranslateTransform.YProperty, hop);
            }
        }

        void StopHalo(Border halo)
        {
            halo.BeginAnimation(OpacityProperty, null);
            halo.Opacity = 0; halo.Visibility = Visibility.Collapsed;
        }

        public void Rebuild() { Rebuild(null); }

        void Rebuild(List<DockEntry> snapshot)
        {
            if (rebuilding || WasClosed)
                return;
            if (transitioning)
            {
                rebuildPending = true;
                return;
            }

            rebuilding = true;
            try
            {
                StopFrames();
                var previous = CaptureItems();
                double previousWidth = Width, previousHeight = Height;
                double previousPlateWidth = plate.Width, previousPlateHeight = plate.Height;
                double previousSeparatorX = Left + Canvas.GetLeft(separator);
                bool previousSeparator = separatorBefore >= 0;
                canvas.Children.Remove(separator);
                var departing = new List<ItemPosition>(previous);
                buttons.Clear();
                sizes.Clear();
                dots.Clear();
                halos.Clear();
                entries = snapshot ?? running.Entries(Program.S.Pins); builtSignature = Signature(entries); RebuildCount++;
                pinnedCount = entries.Count(e => e.Pinned);
                separatorBefore = entries.Any(e => !e.Pinned) ? pinnedCount + 1 : -1;
                var geo = Geometry();
                string nextGeometrySig = DockPlacement.Signature(geo);
                bool sameGeometry = geometrySig == nextGeometrySig;
                geometrySig = nextGeometrySig;
                var wa = DockPlacement.WorkDip(geo);
                int count = entries.Count + 1;
                double gap = separatorBefore >= 0 ? 18 : 0;
                baseSize = Math.Min(Program.S.DockSize, Math.Max(16, (wa.Width - 180 - gap) / count - 9));
                targetWidth = Math.Min(wa.Width - 20, 40 + count * (baseSize + 9) + 130 + gap);
                targetHeight = baseSize * 1.8 + 46;
                bool animate = IsLoaded && IsVisible && previous.Count > 0 && ItemsChanged(previous);
                preserveWindowWidth = snapshot != null && sameGeometry && previousWidth > targetWidth
                    && Math.Abs(previousHeight - targetHeight) < .01;
                // Reuse both native surfaces during an app-list shrink. Only the centered plate and icons get smaller.
                retainedBackdropBounds = preserveWindowWidth ? liveBackdrop?.Bounds : null;
                Width = animate || preserveWindowWidth ? Math.Max(previousWidth, targetWidth) : targetWidth;
                Height = animate ? Math.Max(previousHeight, targetHeight) : targetHeight;
                State.Height = targetHeight;
                Place(geo);
                KeepOrAddIcon(null, departing);
                for (int i = 0; i < entries.Count; i++)
                    entries[i] = KeepOrAddIcon(entries[i], departing);
                foreach (var old in departing)
                {
                    canvas.Children.Remove(old.Halo);
                    if (animate) continue;
                    canvas.Children.Remove(old.Button);
                    canvas.Children.Remove(old.Dot);
                }
                if (separatorBefore >= 0)
                    canvas.Children.Add(separator);
                if (!canvas.Children.Contains(marker)) canvas.Children.Add(marker);
                LayoutIcons();
                ApplyAttention(announceOnRebuild); announceOnRebuild = false;
                if (animate)
                    BeginTransition(previous, departing, previousPlateWidth, previousPlateHeight, previousSeparator, previousSeparatorX);
            }
            finally
            {
                rebuilding = false;
            }
        }

        DockEntry KeepOrAddIcon(DockEntry entry, List<ItemPosition> departing)
        {
            var old = departing.FirstOrDefault(item => string.Equals(item.Key, ItemKey(entry), StringComparison.OrdinalIgnoreCase));
            if (old == null)
            {
                AddIcon(entry);
                return entry;
            }

            departing.Remove(old);
            var current = entry == null ? null : UpdateEntry(old.Button, entry, refreshMenu: true);
            buttons.Add(old.Button);
            dots.Add(old.Dot);
            halos.Add(old.Halo);
            sizes.Add(baseSize);
            old.Dot.Visibility = current != null && current.IsRunning ? Visibility.Visible : Visibility.Collapsed;
            return current;
        }

        void AddIcon(DockEntry entry)
        {
            var b = new Button
            {
                Template = FluidUI.IconTemplate(),
                Width = baseSize,
                Height = baseSize,
                ToolTip = entry == null ? "启动台" : entry.Title,
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                Padding = new Thickness(0),
                Margin = new Thickness(0),
                Tag = entry
            };
            ToolTipService.SetInitialShowDelay(b, 550);
            ToolTipService.SetPlacement(b, PlacementMode.Top);
            if (entry == null)
            {
                var grid = new UniformGrid
                {
                    Rows = 3,
                    Columns = 3,
                    Width = 42,
                    Height = 42
                };
                for (int i = 0; i < 9; i++)
                    grid.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = Brushes.White, Margin = new Thickness(2.5) });
                b.Content = new Viewbox
                {
                    Child = grid
                };
            }
            else
            {
                var image = new Image
                {
                    Stretch = Stretch.Uniform
                };
                b.Content = image;
                // 2.2.3: pinned items use their shortcut / exe; apps that are only running go through the icon chain (package icon for UWP, exe, window icon, Start menu, letter tile)
                if (entry.Pinned) { string pin = entry.PinPath; string pinName = entry.Title; IconCache.BindWith(image, pin, () => Native.Icon(pin), pinName); }
                else
                {
                    var request = entry.IconRequest(); string shownName = entry.Title;
                    IconCache.BindWith(image, request.CacheKey, () => { string how; return AppIcons.Resolve(request, out how); }, shownName);
                }
                BindEntryMenu(b, entry);
            }

            b.PreviewMouseLeftButtonDown += delegate (object sender, MouseButtonEventArgs e)
            {
                if (entry != null && entry.Pinned)
                {
                    dragSource = b;
                    dragDown = e.GetPosition(canvas);
                    dragging = false;
                }
            };
            b.Click += delegate
            {
                if (dragging)
                    return;
                EaseHoverOut();
                if (entry == null)
                    Program.Launchpad();
                else
                    running.ActivateOrLaunch(entry);
                if (!IsVisible || transitioning)
                    return;
                var bounce = new TranslateTransform();
                b.RenderTransform = bounce;
                var a = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromMilliseconds(340)
                };
                a.KeyFrames.Add(new EasingDoubleKeyFrame(-12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), new BounceEase { Bounces = 1, Bounciness = 2 }));
                bounce.BeginAnimation(TranslateTransform.YProperty, a);
            };
            var dot = new Border
            {
                Width = 4,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = Brushes.White,
                IsHitTestVisible = false,
                Visibility = entry != null && entry.IsRunning ? Visibility.Visible : Visibility.Collapsed
            };
            var halo = new Border
            {
                CornerRadius = new CornerRadius(100),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                Opacity = 0,
                Tag = false,
                Background = new RadialGradientBrush { GradientStops = new GradientStopCollection { new GradientStop(Color.FromArgb(235, 255, 166, 56), 0), new GradientStop(Color.FromArgb(150, 255, 140, 40), .55), new GradientStop(Color.FromArgb(0, 255, 140, 40), 1) } }
            };
            if (!Program.Rendering) halo.CacheMode = new BitmapCache();
            halos.Add(halo);
            buttons.Add(b);
            sizes.Add(baseSize);
            dots.Add(dot);
            canvas.Children.Add(halo);
            canvas.Children.Add(b);
            canvas.Children.Add(dot);
        }

        internal ContextMenu TestEntryMenu(DockEntry entry) { return EntryMenu(entry); }
        void BindEntryMenu(Button button, DockEntry entry)
        {
            button.ContextMenu = EntryMenu(entry);
            button.ContextMenu.Closed += delegate
            {
                Dispatcher.BeginInvoke(new Action(() => RebuildIfChanged()));
            };
        }

        ContextMenu EntryMenu(DockEntry entry)
        {
            var menu = new ContextMenu();
            string adminPath = entry.PinPath ?? (entry.Identity == null ? null : entry.Identity.Exe);
            if (AdminRun.MayBeSupported(adminPath))
            {
                var admin = Item("以管理员身份运行", async delegate
                {
                    try { await Program.RunOnShellThread(() => AdminRun.Run(adminPath)); }
                    catch (Exception e) { Program.Log(e); }
                });
                admin.Tag = "admin";
                admin.IsEnabled = false;
                var separator = new Separator();
                menu.Items.Add(admin);
                menu.Items.Add(separator);
                Task<bool> eligibility = null;
                menu.Opened += async delegate
                {
                    try
                    {
                        if (eligibility == null) eligibility = Program.RunOnShellThread(() => AdminRun.Supported(adminPath));
                        bool supported = await eligibility;
                        admin.IsEnabled = supported;
                        admin.Visibility = separator.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
                    }
                    catch (Exception e) { Program.Log(e); }
                };
            }
            menu.Items.Add(Item(entry.Pinned ? "取消固定" : "固定到 Dock", async delegate
            {
                if (entry.Pinned)
                    Program.S.Pins.Remove(entry.PinPath);
                else
                {
                    string target;
                    try { target = await running.PinTargetAsync(entry); }
                    catch (Exception e) { Program.Log(e); return; }
                    if (WasClosed) return;
                    if (!string.IsNullOrEmpty(target) && !Program.S.Pins.Contains(target) && Program.S.Pins.Count < 32)
                        Program.S.Pins.Add(target);
                }

                Program.Save();
                Rebuild();
            }));
            string padPath = entry.PinPath ?? entry.Identity.LaunchPath;
            if (!string.IsNullOrEmpty(padPath) && !LaunchpadStore.IsPinned(padPath)) menu.Items.Add(Item("固定到启动台", async delegate
            {
                try
                {
                    string target = await running.PinTargetAsync(entry);
                    if (!WasClosed && !string.IsNullOrEmpty(target)) LaunchpadStore.Pin(new[] { target });
                }
                catch (Exception e) { Program.Log(e); }
            }));
            menu.Items.Add(Item("打开所在位置", async delegate
            {
                string path = entry.PinPath ?? entry.Identity.Exe;
                if (string.IsNullOrEmpty(path) || path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                    return;
                try
                {
                    await Program.RunOnShellThread(() =>
                    {
                        using (Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true })) { }
                        return true;
                    });
                }
                catch (Exception e)
                {
                    Program.Log(e);
                }
            }));
            var close = Item("关闭应用", async delegate
            {
                await Task.WhenAny(running.RequestRefresh(), Task.Delay(220));
                if (!WasClosed && running.CloseApplication(entry) == 0)
                    MessageBox.Show("未找到可关闭的窗口，或应用未接受关闭请求。", "ClearDesk");
            });
            close.ToolTip = "正常关闭该应用的所有窗口；未保存内容由应用自行提示。";
            close.IsEnabled = entry.Running?.Windows.Count > 0;
            menu.Opened += async delegate
            {
                close.IsEnabled = running.Apps.Any(a => a.Windows.Count > 0 && AppIdentity.Matches(a.Identity, entry.Identity));
                await running.RequestRefresh();
                if (menu.IsOpen && !WasClosed) close.IsEnabled = running.Apps.Any(a => a.Windows.Count > 0 && AppIdentity.Matches(a.Identity, entry.Identity));
            };
            if (entry.Running != null && entry.Running.Windows.Count > 1)
            {
                var windows = new MenuItem
                {
                    Header = "已打开的窗口"
                };
                foreach (var handle in entry.Running.Windows)
                {
                    IntPtr h = handle;
                    windows.Items.Add(Item(WindowTitle(h), delegate
                    {
                        running.ActivateWindow(entry.Running, h);
                    }));
                }

                menu.Items.Add(windows);
            }

            if (entry.Pinned)
            {
                menu.Items.Add(Item("向左移动", delegate
                {
                    int i = Program.S.Pins.IndexOf(entry.PinPath);
                    MovePin(i, i - 1);
                }));
                menu.Items.Add(Item("向右移动", delegate
                {
                    int i = Program.S.Pins.IndexOf(entry.PinPath);
                    MovePin(i, i + 1);
                }));
            }

            string sendPath = entry.PinPath ?? (entry.Identity == null ? null : entry.Identity.Exe);
            if (!string.IsNullOrEmpty(sendPath) && !sendPath.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                menu.Items.Add(SendMenu(sendPath));

            menu.Items.Add(new Separator());
            menu.Items.Add(close);
            return menu;
        }

        // 1.8.0 only offered this on Launchpad items; the Dock menu never had it.
        internal static MenuItem SendMenu(string path)
        {
            var send = new MenuItem { Header = "发送至桌面收纳", Tag = "send" };
            send.SubmenuOpened += delegate (object s, RoutedEventArgs e)
            {
                if (e.OriginalSource != send) return;
                send.Items.Clear();
                foreach (var box in Program.S.Boxes)
                {
                    var target = box;
                    var item = new MenuItem { Header = box.Title + (box.Enabled ? "" : "（已关闭）") };
                    item.Click += delegate { Send(path, target); };
                    send.Items.Add(item);
                }
                send.Items.Add(new Separator());
                var create = new MenuItem { Header = "新建收纳格并添加" };
                create.Click += delegate { Send(path, null); };
                send.Items.Add(create);
            };
            send.Items.Add(new MenuItem { Header = "…" }); // placeholder so the chevron shows
            return send;
        }

        static void Send(string path, BoxData box)
        {
            try { Program.SendToOrganizer(path, box); }
            catch (Exception error) { MessageBox.Show(error.Message, "未能添加到收纳"); }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int GetWindowText(IntPtr h, System.Text.StringBuilder text, int count);
        static string WindowTitle(IntPtr h)
        {
            var b = new System.Text.StringBuilder(512);
            GetWindowText(h, b, b.Capacity);
            return b.Length == 0 ? "切换窗口" : b.ToString();
        }

        double Total()
        {
            return sizes.Sum() + Math.Max(0, sizes.Count - 1) * 9 + (separatorBefore >= 0 ? 18 : 0);
        }

        void LayoutIcons()
        {
            double total = Total(), x = (Width - total) / 2;
            for (int i = 0; i < buttons.Count; i++)
            {
                if (i == separatorBefore)
                {
                    Canvas.SetLeft(separator, x + 4);
                    separator.Height = baseSize * .65;
                    Canvas.SetTop(separator, Height - baseSize - 12);
                    x += 18;
                }

                var b = buttons[i];
                b.Width = b.Height = sizes[i];
                Canvas.SetLeft(b, x);
                Canvas.SetTop(b, Height - 18 - sizes[i]);
                Canvas.SetLeft(dots[i], x + sizes[i] / 2 - 2);
                { var halo = halos[i]; double hs = sizes[i] * 1.6; halo.Width = halo.Height = hs; Canvas.SetLeft(halo, x + sizes[i] / 2 - hs / 2); Canvas.SetTop(halo, Height - 18 - sizes[i] / 2 - hs / 2); }
                Canvas.SetTop(dots[i], Height - 11);
                var view = b.Content as Viewbox;
                if (view != null)
                    view.Width = view.Height = sizes[i] * .73;
                x += sizes[i] + 9;
            }

            plate.Width = total + 32;
            plate.Height = baseSize + 28;
            Canvas.SetLeft(plate, (Width - plate.Width) / 2);
            Canvas.SetTop(plate, Height - plate.Height - 5);
            plate.Clip = new RectangleGeometry(new Rect(0, 0, plate.Width, plate.Height), 25, 25);
        }

        void StartFrames()
        {
            if (rendering || transitioning || WasClosed || !IsVisible)
                return;
            rendering = true;
            lastFrame = TimeSpan.Zero;
            CompositionTarget.Rendering += Render;
        }

        void StopFrames()
        {
            if (rendering)
            {
                CompositionTarget.Rendering -= Render;
                rendering = false;
            }
        }

        internal void EaseHoverOut()
        {
            if (double.IsNaN(cursor)) return;
            cursor = double.NaN;
            StartFrames();
        }

        internal void ResetMagnification()
        {
            if (transitioning)
            {
                cursor = double.NaN;
                dockGlass.ResetPointer();
                if (!IsVisible)
                    FinishTransition(true);
                return;
            }

            StopFrames();
            cursor = double.NaN;
            for (int i = 0; i < sizes.Count; i++)
            {
                sizes[i] = baseSize;
                buttons[i].RenderTransform = Transform.Identity;
            }

            dockGlass.ResetPointer();
            if (buttons.Count > 0)
                LayoutIcons();
        }

        internal double TestMaxScale
        {
            get
            {
                return sizes.Count == 0 ? 1 : sizes.Max() / baseSize;
            }
        }

        void Render(object sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (now == lastFrame)
                return;
            double dt = lastFrame == TimeSpan.Zero ? 1.0 / 60 : Math.Min(.05, (now - lastFrame).TotalSeconds);
            lastFrame = now;
            double blend = 1 - Math.Exp(-18 * dt);
            bool moving = false;
            double start = (Width - (buttons.Count * (baseSize + 9) - 9 + (separatorBefore >= 0 ? 18 : 0))) / 2;
            for (int i = 0; i < sizes.Count; i++)
            {
                double center = start + i * (baseSize + 9) + baseSize / 2 + (separatorBefore >= 0 && i >= separatorBefore ? 18 : 0), distance = double.IsNaN(cursor) ? 10000 : Math.Abs(cursor - center);
                double wave = distance >= 155 ? 0 : (1 + Math.Cos(Math.PI * distance / 155)) / 2;
                double target = baseSize * (1 + .55 * wave), delta = target - sizes[i];
                if (Math.Abs(delta) > .07)
                {
                    sizes[i] += delta * blend;
                    moving = true;
                }
                else
                    sizes[i] = target;
            }

            if (!double.IsNaN(cursor))
                dockGlass.Pointer(new Point(cursor - (Width - plate.Width) / 2, 0), plate.Width, plate.Height);
            else
                dockGlass.Leave();
            LayoutIcons();
            frames++;
            if (!moving)
                StopFrames();
        }

        public double PlateTop
        {
            get
            {
                return Top + Height - (baseSize + 28) - 5;
            }
        }

        internal void MovePin(int from, int to)
        {
            if (from < 0 || from >= Program.S.Pins.Count)
                return;
            to = Math.Max(0, Math.Min(Program.S.Pins.Count - 1, to));
            if (from == to)
                return;
            string path = Program.S.Pins[from];
            Program.S.Pins.RemoveAt(from);
            Program.S.Pins.Insert(to, path);
            Program.Save();
            Rebuild();
        }

        void DragMoveIcon(object sender, MouseEventArgs e)
        {
            if (transitioning)
                return;
            if (dragSource == null || e.LeftButton != MouseButtonState.Pressed)
                return;
            Point p = e.GetPosition(canvas);
            if (!dragging && (p - dragDown).Length < 6)
                return;
            if (!dragging)
            {
                dragging = true;
                Mouse.Capture(this);
                dragSource.Opacity = .45;
            }

            e.Handled = true;
            dropIndex = 0;
            for (int i = 1; i <= pinnedCount; i++)
                if (p.X > Canvas.GetLeft(buttons[i]) + buttons[i].Width / 2)
                    dropIndex++;
            double x = dropIndex >= pinnedCount ? Canvas.GetLeft(buttons[pinnedCount]) + buttons[pinnedCount].Width + 4 : Canvas.GetLeft(buttons[dropIndex + 1]) - 5;
            Canvas.SetLeft(marker, x);
            Canvas.SetTop(marker, Height - 64);
            marker.Visibility = Visibility.Visible;
        }

        void DropIcon(object sender, MouseButtonEventArgs e)
        {
            if (dragSource == null)
                return;
            if (!dragging)
            {
                dragSource = null;
                return;
            }

            int from = Program.S.Pins.IndexOf(((DockEntry)dragSource.Tag).PinPath), target = dropIndex;
            if (target > from)
                target--;
            Point p = e.GetPosition(canvas);
            double side = (Width - DockInteractionWidth) / 2;
            bool inside = p.X >= side && p.X <= Width - side && p.Y >= 0 && p.Y <= ActualHeight;
            e.Handled = true;
            CancelDrag();
            if (inside)
                MovePin(from, target);
        }

        void CancelDrag()
        {
            if (dragSource != null)
                dragSource.Opacity = 1;
            dragSource = null;
            dragging = false;
            if (marker != null)
                marker.Visibility = Visibility.Collapsed;
            if (IsMouseCaptured)
                ReleaseMouseCapture();
        }

        public void TestHover(double fraction)
        {
            cursor = Width * fraction;
            StartFrames();
        }

        internal RunningApps TestRunning
        {
            get
            {
                return running;
            }
        }

        internal int TestTemporaryCount
        {
            get
            {
                return entries.Count(e => !e.Pinned);
            }
        }

        internal bool TestHasSeparator
        {
            get
            {
                return separatorBefore >= 0;
            }
        }
    }
}
