using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ClearDesk
{
    public class OrganizerWindow : GlassWindow
    {
        readonly FluidGrid items = new FluidGrid();
        readonly Grid chrome = new Grid();
        readonly Border searchBox;
        readonly TextBox search;
        readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        readonly Button foldButton;
        Button searchButton;
        internal const double MinW = 120, MinH = 96, CompactW = 240, MinSearchW = 200;      // 2.3.1: as small as the folder widget; below CompactW the header is thin and the tiles smaller
        MenuItem searchItem;
        internal bool Compact { get { return Width < CompactW; } }
        double HeaderH { get { return Compact ? 36 : 58; } }
        internal void TestToggleSearch() { searchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
        DispatcherTimer debounce;
        bool searchOpen;
        List<string> all = new List<string>();
        public OrganizerWindow(BoxData state) : base(state, state.Title)
        {
            Root.Children.Remove(Layout);
            Layout.Children.Remove(Header);
            Root.Children.Add(chrome);
            chrome.RowDefinitions.Add(new RowDefinition { Height = new GridLength(58) });
            chrome.RowDefinitions.Add(new RowDefinition());
            chrome.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
            Heading.TextTrimming = TextTrimming.CharacterEllipsis;
            Header.Margin = new Thickness(22, 0, 16, 0);
            Header.LastChildFill = true;
            Header.Children.Clear();
            Heading.Text = "▦   " + State.Title;
            Heading.FontSize = 13;
            Heading.VerticalAlignment = VerticalAlignment.Center;
            Heading.ToolTip = "拖动标题移动 · 拖动边缘调整尺寸";
            foldButton = new Button
            {
                Template = FluidUI.IconTemplate(),
                Width = 28,
                Height = 30,
                FontSize = 17,
                Content = "⌃",
                Foreground = new SolidColorBrush(Color.FromArgb(180, 255, 255, 255))
            };
            DockPanel.SetDock(foldButton, Dock.Right);
            foldButton.Click += delegate
            {
                ToggleCollapsed();
            };
            Header.Children.Add(foldButton);
            searchButton = new Button
            {
                Template = FluidUI.IconTemplate(),
                Content = new Border
                {
                    Width = 29,
                    Height = 29,
                    CornerRadius = new CornerRadius(15),
                    Background = new SolidColorBrush(Color.FromArgb(25, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = "⌕",
                        FontSize = 20,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                },
                Width = 32,
                Height = 32,
                ToolTip = "搜索桌面项目"
            };
            DockPanel.SetDock(searchButton, Dock.Right);
            Header.Children.Add(searchButton);
            search = new TextBox
            {
                FontSize = 12,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Padding = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            searchBox = new Border
            {
                Width = 0,
                Height = 30,
                ClipToBounds = true,
                CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(Color.FromArgb(38, 0, 0, 0)),
                Margin = new Thickness(0, 0, 8, 0),
                Child = new Border
                {
                    Padding = new Thickness(12, 0, 10, 0),
                    Child = search
                }
            };
            DockPanel.SetDock(searchBox, Dock.Right);
            Header.Children.Add(searchBox);
            Header.Children.Add(Heading);
            chrome.Children.Add(Header);
            searchButton.Click += delegate { ToggleSearch(); };
            search.TextChanged += delegate
            {
                Filter();
            };
            search.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape)
                {
                    search.Text = "";
                    searchOpen = false;
                    searchBox.BeginAnimation(WidthProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)));
                }
            };
            items.Margin = new Thickness(14, 0, 14, 0);
            Grid.SetRow(items, 1);
            chrome.Children.Add(items);
            items.Open = Program.OpenItem;
            items.MenuFor = ItemMenu;
            items.Reorder = Reorder;
            items.Owner = State.Id;
            items.Receive = (path, from, before) => Program.MoveReference(path, from, State.Id, before);      // 2.4.5: dropped on an item of this organizer
            // 2.4.5: wider edges that light up under the pointer, and a corner mark while the pointer is over the organizer
            AddResizeGrip(HorizontalAlignment.Right, VerticalAlignment.Stretch, 10, double.NaN, Cursors.SizeWE, true, false);
            AddResizeGrip(HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 10, Cursors.SizeNS, false, true);
            AddResizeGrip(HorizontalAlignment.Right, VerticalAlignment.Bottom, 20, 20, Cursors.SizeNWSE, true, true);
            AllowDrop = true;
            DragOver += delegate (object s, DragEventArgs e)
            {
                if (e.Data.GetDataPresent(FluidGrid.ReferenceFormat))
                {
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                }
                else if (e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    e.Effects = DragDropEffects.Link;
                    e.Handled = true;
                }
            };
            Drop += delegate (object s, DragEventArgs e)
            {
                if (e.Data.GetDataPresent(FluidGrid.ReferenceFormat))
                {
                    // 2.4.5: an item dragged here from another organizer and dropped on empty space goes to the end of this organizer
                    // (dropped on empty space of its own organizer: nothing changes, as before)
                    string from = e.Data.GetDataPresent(FluidGrid.OwnerFormat) ? (string)e.Data.GetData(FluidGrid.OwnerFormat) : null;
                    if (!string.IsNullOrEmpty(from) && from != State.Id)
                        Program.MoveReference((string)e.Data.GetData(FluidGrid.ReferenceFormat), from, State.Id, null);
                    e.Handled = true;
                }
                else if (e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    foreach (var p in (string[])e.Data.GetData(DataFormats.FileDrop))
                        if ((File.Exists(p) || Directory.Exists(p)) && !State.Items.Contains(p))
                            State.Items.Add(p);
                    Program.Save();
                    Refresh();
                    e.Handled = true;
                }
            };
            ContextMenu.Items.Insert(1, Item("网格 / 列表模式", delegate
            {
                State.List = !State.List;
                Filter();
                Program.Save();
            }));
            ContextMenu.Items.Insert(2, Item("新建收纳格", delegate { Program.NewBox(PlaceMode.LastRightClick); }));
            ContextMenu.Items.Insert(3, Item("刷新桌面项目", Refresh));
            ContextMenu.Items.Insert(4, Item("恢复隐藏的引用", delegate
            {
                State.Excluded.Clear();
                Refresh();
                Program.Save();
            }));
            ContextMenu.Items.Insert(5, Item("重命名收纳格", Rename));
            systemMenu = new MenuItem { Header = "添加系统图标" };
            systemMenu.SubmenuOpened += delegate { FillSystemMenu(); };
            FillSystemMenu();
            ContextMenu.Items.Insert(6, systemMenu);
            edgeItem = new MenuItem { Header = "贴边隐藏", IsCheckable = true, IsChecked = State.EdgeHide, ToolTip = "拖到屏幕边缘后自动缩进，只露出一条细边；鼠标移上去滑出，移开 0.6 秒后收回" };
            edgeItem.Click += delegate { SetEdgeHide(edgeItem.IsChecked); };
            ContextMenu.Items.Insert(7, edgeItem);
            searchItem = new MenuItem { Header = "显示搜索", IsCheckable = true, IsChecked = !Program.S.HideSearch, ToolTip = "收纳格和启动台的搜索框；隐藏后标题栏更窄，收纳格可以缩得更小（设置里也有这个开关）" };
            searchItem.Click += delegate { Program.SetSearchHidden(!searchItem.IsChecked); };
            ContextMenu.Items.Insert(8, searchItem);
            sortMenu = new MenuItem { Header = "自动归纳", ToolTip = "桌面上这些类型的项目（包括以后新出现的）自动放进这个收纳格；只移动引用，不移动文件" };
            sortMenu.SubmenuOpened += delegate { FillSortMenu(); };
            FillSortMenu();
            ContextMenu.Items.Insert(9, sortMenu);
            if (State.EdgeHide) Loaded += delegate { SetEdgeHide(true); };
            Tick(3000, CheckRecycleBin);
            Action<bool> binChanged = full => { if (!WasClosed && HasItem(SystemItems.RecycleBin.Path)) ApplyBin(full); };      // 2.4.6: one shared answer
            RecycleBinWatch.Changed += binChanged;
            Closed += delegate { RecycleBinWatch.Changed -= binChanged; };
            var create = new MenuItem { Header = "新建" };
            create.Items.Add(Item("文件夹", delegate { OrganizerFiles.Prompt(this, State, "新建文件夹", true, Refresh); }));
            create.Items.Add(Item("文本文档", delegate { OrganizerFiles.Prompt(this, State, "新建文本文档.txt", false, Refresh); }));
            create.Items.Add(Item("Markdown 文档", delegate { OrganizerFiles.Prompt(this, State, "新建文档.md", false, Refresh); }));
            ContextMenu.Items.Add(create);
            ContextMenu.Items.Add(new Separator());
            ContextMenu.Items.Add(Item("删除收纳格", delegate
            {
                var entry = WidgetManager.List().FirstOrDefault(x => x.Kind == "box" && x.Data == State);
                if (entry != null) WidgetManager.Delete(entry, text => MessageBox.Show(text, "ClearDesk · 删除收纳格", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
            }));
            ContextMenu.Items.Add(Item("打开新建文件所在文件夹", delegate
            {
                string folder = OrganizerFiles.Folder(State); Directory.CreateDirectory(folder);
                Program.OpenItem(folder);
            }));
            ApplyChrome();
            ApplySearch();
            Refresh();
            Watch();
            Closed += delegate
            {
                if (debounce != null)
                    debounce.Stop();
                if (pruneTimer != null)
                    pruneTimer.Stop();
                foreach (var watcher in watchers)
                    watcher.Dispose();
                watchers.Clear();
            };
        }

        // ---- 2.4.5: 自动归纳 (sort desktop items into this organizer by kind)
        MenuItem sortMenu;
        internal MenuItem TestSortMenu { get { return sortMenu; } }

        void FillSortMenu()
        {
            sortMenu.Items.Clear();
            foreach (var kind in OrganizerKinds.All)
            {
                string k = kind;
                bool on = State.AutoKinds != null && State.AutoKinds.Contains(k);
                var owner = on ? null : OrganizerSort.TargetFor(Program.S.Boxes, k);
                sortMenu.Items.Add(Item(OrganizerKinds.Name(k) + (owner != null ? "（现在归到「" + owner.Title + "」）" : ""), delegate { SetAutoKind(k, !on); }, on));
            }
            sortMenu.Items.Add(new Separator());
            var now = Item("立即整理桌面", SortDesktopNow);
            now.IsEnabled = OrganizerSort.Any(Program.S.Boxes);
            sortMenu.Items.Add(now);
        }

        /// <summary>Switches one kind on or off for this organizer. Switching it on also brings in the desktop items of that kind that are already there.</summary>
        internal void SetAutoKind(string kind, bool on)
        {
            OrganizerSort.SetKind(Program.S.Boxes, State, kind, on);
            var changed = on ? OrganizerSort.SortAll(Program.S.Boxes, Program.DesktopItems(), kind) : new List<BoxData>();
            changed.Add(State);
            Program.Save();
            DesktopSorter.Sync();
            Program.RefreshOrganizers(changed);
        }

        void SortDesktopNow()
        {
            var changed = OrganizerSort.SortAll(Program.S.Boxes, Program.DesktopItems());
            if (changed.Count > 0) Program.Save();
            Program.RefreshOrganizers(changed);
        }

        // ---- 2.3.1: small boxes. The header gets thinner, the title shorter, the tiles smaller, the search box out of the way.
        bool lastCompact; bool chromeApplied;
        internal bool SearchAvailable { get { return !Program.S.HideSearch && Width >= MinSearchW; } }

        /// <summary>Header height, corner, tile size and search availability from the box's size. Cheap: only acts when something changed.</summary>
        internal void ApplyChrome()
        {
            bool c = Compact;
            if (!chromeApplied || c != lastCompact)
            {
                chromeApplied = true; lastCompact = c;
                chrome.RowDefinitions[0].Height = new GridLength(HeaderH);
                chrome.RowDefinitions[2].Height = new GridLength(c ? 8 : 14);
                Header.Margin = c ? new Thickness(10, 0, 6, 0) : new Thickness(22, 0, 16, 0);
                Heading.FontSize = c ? 12 : 13;
                Heading.Text = (c ? "" : "▦   ") + State.Title;
                items.Margin = c ? new Thickness(6, 0, 6, 0) : new Thickness(14, 0, 14, 0);
                foldButton.Width = c ? 24 : 28; foldButton.Height = c ? 26 : 30;
                Frame.CornerRadius = new CornerRadius(c ? 14 : 22);
                items.SetMetrics(c ? 68 : 96, c ? 76 : 96, c ? 34 : 44);
            }
            ApplySearch();
        }

        /// <summary>Search button / box follow the setting and the width: hidden settings or too narrow = no search, and nothing is filtered.</summary>
        internal void ApplySearch()
        {
            if (searchButton == null) return;
            bool show = SearchAvailable;
            searchButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (searchItem != null) searchItem.IsChecked = !Program.S.HideSearch;
            if (!show && (searchOpen || searchBox.Width > 0 || (search.Text ?? "").Length > 0))
            {
                searchOpen = false; searchBox.BeginAnimation(WidthProperty, null); searchBox.Width = 0;
                if ((search.Text ?? "").Length > 0) search.Text = "";
            }
        }

        void ToggleSearch()
        {
            if (!SearchAvailable) return;
            searchOpen = !searchOpen;
            searchBox.BeginAnimation(WidthProperty, new DoubleAnimation(searchOpen ? Math.Min(190, Width - 180) : 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            if (searchOpen)
                search.Focus();
            else
                search.Text = "";
        }
        internal bool TestSearchVisible { get { return searchButton != null && searchButton.Visibility == Visibility.Visible; } }
        internal MenuItem TestSearchItem { get { return searchItem; } }
        internal double TestHeaderHeight { get { return chrome.RowDefinitions[0].Height.Value; } }

        protected override bool HeaderDoubleClickCollapses
        {
            get
            {
                return false;
            }
        }

        void ToggleCollapsed()
        {
            State.Collapsed = !State.Collapsed;
            SetCollapsed();
            Program.Save();
        }

        protected override void SetCollapsed()
        {
            if (items == null)
                return;
            if (foldButton != null)
            {
                foldButton.Content = State.Collapsed ? "⌄" : "⌃";
                foldButton.ToolTip = State.Collapsed ? "展开收纳，显示图标" : "收起收纳";
                System.Windows.Automation.AutomationProperties.SetName(foldButton, State.Collapsed ? "展开收纳" : "收起收纳");
            }

            double from = foldRunning ? Frame.ActualHeight : (ActualHeight > 0 ? ActualHeight : Height);
            double target = State.Collapsed ? HeaderH : Math.Max(MinH, State.Height);
            BeginAnimation(HeightProperty, null);
            EndFold(false);
            if (!IsLoaded || !AnimateFold || Math.Abs(from - target) < 1)
            {
                Height = target;
                items.Visibility = State.Collapsed ? Visibility.Collapsed : Visibility.Visible;
                return;
            }
            // 2.3.1: no window resize and no layout of the tiles per frame. The window is made big enough for the whole animation ONCE; the tiles keep one fixed size
            // (so they are not laid out again) and the frame's height is what moves (cheap: a handful of elements). The real height is set when it ends.
            double big = Math.Max(from, target);
            items.Visibility = Visibility.Visible;
            items.VerticalAlignment = VerticalAlignment.Top;
            items.Height = Math.Max(1, big - HeaderH - chrome.RowDefinitions[2].Height.Value);
            Frame.VerticalAlignment = VerticalAlignment.Top; Frame.ClipToBounds = true; Frame.Height = from;
            foldRunning = true;
            Height = big;
            var anim = new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(210)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            anim.Completed += delegate { if (foldRunning) EndFold(true); };
            Frame.BeginAnimation(HeightProperty, anim);
        }

        bool foldRunning; internal static bool AnimateFold = true;
        /// <summary>Ends the fold animation (also when a new one starts): back to the normal layout at the final height.</summary>
        void EndFold(bool final)
        {
            if (!foldRunning) return;
            foldRunning = false;
            Frame.BeginAnimation(HeightProperty, null);
            Frame.ClearValue(HeightProperty); Frame.ClearValue(VerticalAlignmentProperty); Frame.ClipToBounds = false;
            items.ClearValue(HeightProperty); items.ClearValue(VerticalAlignmentProperty);
            double target = State.Collapsed ? HeaderH : Math.Max(MinH, State.Height);
            Height = target;
            items.Visibility = State.Collapsed ? Visibility.Collapsed : Visibility.Visible;
        }
        internal bool TestFoldRunning { get { return foldRunning; } }

        const string StripTemplate = "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Thumb'><Border Background='White' CornerRadius='3'/></ControlTemplate>";
        const string CornerTemplate = "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Thumb'><Grid Background='#01FFFFFF'><Path Data='M 15,5 L 5,15 M 15,10 L 10,15' Stroke='#D8FFFFFF' StrokeThickness='1.5' StrokeStartLineCap='Round' StrokeEndLineCap='Round'/></Grid></ControlTemplate>";
        internal const double GripRest = .06, GripHover = .32;
        readonly List<Thumb> grips = new List<Thumb>();
        internal IList<Thumb> TestGrips { get { return grips; } }

        /// <summary>2.4.5: the work area of the monitor this organizer is on (DIP). The size limit used the primary monitor's work area, so on another monitor the
        /// organizer could not be made wider than the smallest size.</summary>
        internal Rect HereWorkArea()
        {
            var areas = PositionGuard.WorkAreas(this);
            var corner = new Point(Left + 1, Top + 1);
            foreach (var a in areas) if (a.Contains(corner)) return a;
            Rect best = SystemParameters.WorkArea; double bestD = double.MaxValue;
            foreach (var a in areas)
            {
                double dx = Math.Max(0, Math.Max(a.Left - corner.X, corner.X - a.Right)), dy = Math.Max(0, Math.Max(a.Top - corner.Y, corner.Y - a.Bottom));
                if (dx * dx + dy * dy < bestD) { bestD = dx * dx + dy * dy; best = a; }
            }
            return best;
        }

        /// <summary>The largest width / height that keeps the organizer on its monitor, or no limit when it already reaches past the edge.</summary>
        internal static double Limit(double start, double edge, double min) { double room = edge - start; return room >= min ? room : double.MaxValue; }

        void AddResizeGrip(HorizontalAlignment ha, VerticalAlignment va, double w, double h, Cursor cursor, bool horizontal, bool vertical)
        {
            bool corner = horizontal && vertical;
            var grip = new Thumb
            {
                HorizontalAlignment = ha,
                VerticalAlignment = va,
                Width = w,
                Height = h,
                Cursor = cursor,
                Opacity = corner ? 0 : GripRest,
                Margin = corner ? new Thickness(0, 0, 4, 4) : horizontal ? new Thickness(0, 18, 0, 22) : new Thickness(18, 0, 22, 0),
                ToolTip = corner ? "拖动调整宽度和高度" : horizontal ? "拖动调整宽度" : "拖动调整高度",
                Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(corner ? CornerTemplate : StripTemplate)
            };
            ToolTipService.SetInitialShowDelay(grip, 600);
            Panel.SetZIndex(grip, 95);
            grips.Add(grip);
            Action<double> fade = to => grip.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(140)));
            if (corner)
            {
                MouseEnter += delegate { if (!State.Locked && !State.Collapsed) fade(.85); };
                MouseLeave += delegate { if (!grip.IsDragging) fade(0); };
            }
            else
            {
                grip.MouseEnter += delegate { if (!State.Locked && !State.Collapsed) fade(GripHover); };
                grip.MouseLeave += delegate { if (!grip.IsDragging) fade(GripRest); };
            }
            Point start = new Point(); double startW = 0, startH = 0;
            Rect work = SystemParameters.WorkArea;
            grip.DragStarted += delegate
            {
                BeginAnimation(HeightProperty, null);
                start = CursorInfo.Dip(this); startW = Width; startH = Height;
                work = HereWorkArea();
            };
            grip.DragDelta += delegate (object sender, DragDeltaEventArgs e)
            {
                if (State.Locked || State.Collapsed)
                    return;
                var now = CursorInfo.Dip(this);
                double w = horizontal ? startW + now.X - start.X : Width, h = vertical ? startH + now.Y - start.Y : Height;
                if (Program.S.Magnet && (Keyboard.Modifiers & ModifierKeys.Alt) == 0)
                {
                    var r = MagnetSnap.SnapResize(new Rect(Left, Top, Math.Max(1, w), Math.Max(1, h)), Program.SnapTargets(this), CursorInfo.Areas(this), MagnetSnap.Threshold, horizontal, vertical);
                    if (r.SnappedX) w = r.X - Left;
                    if (r.SnappedY) h = r.Y - Top;
                    GuideOverlay.Show(r.Guides);
                }
                else GuideOverlay.Hide();
                if (horizontal)
                    Width = Math.Max(MinW, Math.Min(Limit(Left, work.Right, MinW), w));
                if (vertical)
                    Height = Math.Max(MinH, Math.Min(Limit(Top, work.Bottom, MinH), h));
                State.Width = Width;
                State.Height = Height;
                ApplyChrome();
            };
            grip.DragCompleted += delegate
            {
                GuideOverlay.Hide();
                if (!grip.IsMouseOver) fade(corner ? (IsMouseOver ? .85 : 0) : GripRest);
                Program.Save();
            };
            Root.Children.Add(grip);
        }

        MenuItem systemMenu; bool? binFull;

        void FillSystemMenu()
        {
            systemMenu.Items.Clear();
            foreach (var item in SystemItems.All)
            {
                var entry = item;
                systemMenu.Items.Add(Item(entry.Name, delegate { SetSystemItem(entry.Path, !HasItem(entry.Path)); }, HasItem(entry.Path)));
            }
        }

        internal bool HasItem(string path) { return all != null && all.Contains(path, StringComparer.OrdinalIgnoreCase); }

        /// <summary>Adds (or removes) one of the system icons: 此电脑, 回收站, 控制面板, 用户文件夹, 网络.</summary>
        internal void SetSystemItem(string path, bool present)
        {
            if (!SystemItems.IsSystem(path)) return;
            if (present)
            {
                State.Excluded.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
                if (!State.Items.Contains(path, StringComparer.OrdinalIgnoreCase)) State.Items.Add(path);
            }
            else
            {
                State.Items.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
                if (State.Desktop && !State.Excluded.Contains(path, StringComparer.OrdinalIgnoreCase)) State.Excluded.Add(path);
            }
            Program.Save(); Refresh(); FillSystemMenu();
        }

        internal MenuItem TestSystemMenu { get { return systemMenu; } }
        internal ContextMenu TestItemMenu(string path) { return ItemMenu(path); }

        void CheckRecycleBin()
        {
            if (!HasItem(SystemItems.RecycleBin.Path)) { binFull = null; return; }
            var full = RecycleBinWatch.Request();      // 2.4.6: asked once for all organizers, on a worker thread
            if (full.HasValue) ApplyBin(full.Value);
        }

        void ApplyBin(bool full)
        {
            if (binFull.HasValue && binFull.Value != full) items.RefreshIcon(SystemItems.RecycleBin.Path);
            binFull = full;
        }

        internal void TestCheckRecycleBin() { if (!HasItem(SystemItems.RecycleBin.Path)) { binFull = null; return; } ApplyBin(SystemItems.RecycleBinFull()); }

        void Refresh()
        {
            // 2.4.5: renamed items keep their place; deleted files and shortcuts of uninstalled programs are no longer shown
            if (OrganizerRefs.FollowRenames(State)) Program.Save();
            all = State.Items.Concat(State.Desktop ? Program.DesktopItems().Concat(SystemItems.OnDesktop()) : Enumerable.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).Where(p => !State.Excluded.Contains(p) && OrganizerRefs.Visible(p)).ToList();
            if (State.Items.Any(OrganizerRefs.Missing) || State.Excluded.Any(OrganizerRefs.Missing)) SchedulePrune();
            Filter();
            if (watchStarted) WatchFolders();
        }

        internal void RefreshItems() { Refresh(); }
        internal IList<string> Shown { get { return all; } }
        internal BoxData Box { get { return State; } }

        // A file that is being saved is often written under another name and renamed back, so for a moment it is not there. Its reference is only
        // removed from the settings when it is still gone a few seconds later (it is hidden at once).
        DispatcherTimer pruneTimer;
        internal static TimeSpan PruneDelay = TimeSpan.FromSeconds(3);
        void SchedulePrune()
        {
            if (pruneTimer == null)
            {
                pruneTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = PruneDelay };
                pruneTimer.Tick += delegate
                {
                    pruneTimer.Stop();
                    if (WasClosed) return;
                    if (OrganizerRefs.Prune(State)) Program.Save();
                    Refresh();
                };
            }
            if (!pruneTimer.IsEnabled) pruneTimer.Start();
        }
        internal bool TestPrunePending { get { return pruneTimer != null && pruneTimer.IsEnabled; } }

        void Filter()
        {
            items.SetItems(all.Where(p => Program.DisplayName(p).IndexOf(search.Text ?? "", StringComparison.CurrentCultureIgnoreCase) >= 0), State.List);
        }

        void Reorder(string from, string to)
        {
            if (from == to)
                return;
            var order = all.ToList();
            order.Remove(from);
            int index = order.IndexOf(to);
            if (index < 0)
                return;
            order.Insert(index, from);
            State.Items = order;
            Program.Save();
            Refresh();
        }

        MenuItem edgeItem; EdgeHider edge;
        internal EdgeHider TestEdge { get { return edge; } }
        internal MenuItem TestEdgeItem { get { return edgeItem; } }
        /// <summary>2.3.0: 贴边隐藏 on / off for this organizer.</summary>
        internal void SetEdgeHide(bool on)
        {
            State.EdgeHide = on; if (edgeItem != null) edgeItem.IsChecked = on;
            Program.Save();
            if (on) { if (edge == null) edge = new EdgeHider(this); edge.Start(); }
            else if (edge != null) edge.Stop();
        }

        ContextMenu ItemMenu(string path)
        {
            var menu = new ContextMenu();
            menu.Items.Add(Item("打开", delegate
            {
                Program.OpenItem(path);
            }));
            if (AdminRun.Supported(path)) { var admin = Item("以管理员身份运行", delegate { AdminRun.Run(path); }); admin.Tag = "admin"; menu.Items.Add(admin); }
            if (SystemItems.IsRecycleBin(path))
            {
                var empty = Item("清空回收站", delegate { if (SystemItems.Empty(new System.Windows.Interop.WindowInteropHelper(this).Handle)) { RecycleBinWatch.Invalidate(); CheckRecycleBin(); } });
                empty.IsEnabled = SystemItems.RecycleBinFull();
                menu.Opened += delegate { empty.IsEnabled = SystemItems.RecycleBinFull(); };
                menu.Items.Add(empty);
            }
            if (!SystemItems.IsSystem(path)) menu.Items.Add(Item("固定到 Dock", delegate
            {
                if (!Program.S.Pins.Contains(path))
                {
                    Program.S.Pins.Add(path);
                    Program.Save();
                    Program.RefreshDock();
                }
            }));
            if (!SystemItems.IsSystem(path) && !LaunchpadStore.IsPinned(path)) menu.Items.Add(Item("固定到启动台", delegate { LaunchpadStore.Pin(new[] { path }); }));
            menu.Items.Add(Item("从这个格子移除引用", delegate
            {
                State.Items.Remove(path);
                if (State.Desktop && !State.Excluded.Contains(path))
                    State.Excluded.Add(path);
                Program.Save();
                Refresh();
            }));
            return menu;
        }

        internal void SetTitle(string title)
        {
            State.Title = title;
            Heading.Text = (Compact ? "" : "▦   ") + title;
            Title = "ClearDesk · " + title;
        }

        internal string TestHeading { get { return Heading.Text; } }

        void Rename()
        {
            var dialog = new Window
            {
                Title = "收纳格名称",
                Width = 340,
                Height = 155,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = new SolidColorBrush(Color.FromRgb(25, 32, 43)),
                ResizeMode = ResizeMode.NoResize
            };
            var panel = new StackPanel
            {
                Margin = new Thickness(20)
            };
            var name = new TextBox
            {
                Text = State.Title
            };
            panel.Children.Add(name);
            panel.Children.Add(Program.Button("保存", delegate
            {
                if (!string.IsNullOrWhiteSpace(name.Text))
                {
                    SetTitle(name.Text.Trim());
                    Program.Save();
                }

                dialog.Close();
            }));
            dialog.Content = panel;
            dialog.ShowDialog();
        }

        bool watchStarted;
        readonly HashSet<string> watched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal const int MaxWatchedFolders = 24;
        internal ICollection<string> TestWatched { get { return watched; } }

        void Watch()
        {
            debounce = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            debounce.Tick += delegate
            {
                debounce.Stop();
                Refresh();
            };
            watchStarted = true;
            WatchFolders();
            StartMenuWatch.Start(Dispatcher);
        }

        /// <summary>2.4.5: every organizer (not only the desktop one) watches the folders its items are in, so a deleted, moved or renamed file leaves the
        /// organizer right away. Called again after the items change; folders already watched are skipped.</summary>
        void WatchFolders()
        {
            var folders = new List<string>();
            if (State.Desktop) folders.AddRange(DesktopSorter.Folders());
            foreach (var p in State.Items)
            {
                try
                {
                    if (SystemItems.IsSystem(p) || !Path.IsPathRooted(p)) continue;
                    string d = Path.GetDirectoryName(p);
                    if (!string.IsNullOrEmpty(d)) folders.Add(d);
                }
                catch { }
            }
            foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (watched.Count >= MaxWatchedFolders) break;
                if (watched.Contains(folder)) continue;
                try
                {
                    if (!Directory.Exists(folder)) continue;
                    var watcher = new FileSystemWatcher(folder)
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                    };
                    FileSystemEventHandler update = delegate { Changed(); };
                    watcher.Created += update;
                    watcher.Deleted += update;
                    watcher.Renamed += (s, e) => { OrganizerRefs.Renamed(e.OldFullPath, e.FullPath); Changed(); };      // a renamed item keeps its place
                    watcher.EnableRaisingEvents = true;
                    watchers.Add(watcher);
                    watched.Add(folder);
                }
                catch (Exception e)
                {
                    Program.Log(e);
                }
            }
        }

        /// <summary>Something changed in a watched folder (any thread): refresh shortly, once.</summary>
        internal void Changed()
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (!WasClosed && debounce != null)
                {
                    debounce.Stop();
                    debounce.Start();
                }
            }));
        }

        /// <summary>2.4.5: uninstallers remove their Start menu entries. That is when organizers look again for shortcuts whose program is gone
        /// (a desktop shortcut that the uninstaller left behind).</summary>
        static class StartMenuWatch
        {
            static readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
            internal static void Start(Dispatcher ui)
            {
                if (watchers.Count > 0 || Program.Rendering) return;
                foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Programs), Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms) }.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
                        var w = new FileSystemWatcher(folder) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName };
                        FileSystemEventHandler gone = delegate { ui.BeginInvoke(new Action(All)); };
                        w.Deleted += gone;
                        w.Renamed += delegate { ui.BeginInvoke(new Action(All)); };
                        w.EnableRaisingEvents = true;
                        watchers.Add(w);
                    }
                    catch (Exception e) { Program.Log(e); }
                }
            }
            static void All()
            {
                foreach (var w in Program.OpenWindows.OfType<OrganizerWindow>())
                    if (!w.WasClosed) w.Changed();
            }
        }

        internal void RefreshReferences()
        {
            SetCollapsed(); Refresh();
        }

        internal FluidGrid TestGrid
        {
            get
            {
                return items;
            }
        }

        internal void TestToggleCollapsed()
        {
            ToggleCollapsed();
        }

        internal void TestResize(double w, double h)
        {
            BeginAnimation(HeightProperty, null);
            Width = w;
            Height = h;
            State.Width = w;
            State.Height = h;
        }
    }

    internal static class PointConversion
    {
        public static Point ToPoint(this System.Drawing.Point p)
        {
            return new Point(p.X, p.Y);
        }
    }
}
