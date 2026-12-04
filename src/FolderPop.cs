// FolderPop - small app folders for the Windows taskbar.
//
//   FolderPop.exe                       make a new, empty folder and open it for editing
//   (drop files onto FolderPop.exe)     make a new folder that starts with those files
//   FolderPop.exe --folder <folder>     open a folder's flyout (what the pinned shortcut runs)
//   (drop files onto a folder shortcut) add them to that folder
//   FolderPop.exe --create <folder> [outDir]   make a pinnable shortcut for an existing folder
//
// Written for the C# 5 compiler that ships with Windows (.NET Framework 4.x), so no installs.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Shapes = System.Windows.Shapes;
using IOPath = System.IO.Path;
using IPersistFile = System.Runtime.InteropServices.ComTypes.IPersistFile;
using VBFile = Microsoft.VisualBasic.FileIO;

namespace FolderPop
{
    static class Program
    {
        public static string ExePath { get { return System.Reflection.Assembly.GetExecutingAssembly().Location; } }

        // New folders live next to the app: <app folder>\..\Folders
        public static string FoldersRoot
        {
            get { return IOPath.GetFullPath(IOPath.Combine(IOPath.GetDirectoryName(ExePath), "..", "Folders")); }
        }

        [STAThread]
        static int Main(string[] args)
        {
            Native.SetProcessDPIAware(); // before anything reads screen coordinates
            try
            {
                // Don't hold the folder open as our working directory (shortcuts start us "in" it),
                // or Windows refuses to rename it.
                Environment.CurrentDirectory = IOPath.GetDirectoryName(ExePath);

                if (args.Length >= 2 && args[0] == "--appicon")
                {
                    FolderIcon.WriteAppIcon(args[1]);
                    return 0;
                }
                if (args.Length >= 2 && args[0] == "--create")
                {
                    Creator.MakeShortcut(IOPath.GetFullPath(args[1]), args.Length >= 3 ? args[2] : null);
                    return 0;
                }
                if (args.Length >= 2 && args[0] == "--folder")
                {
                    string folder = args[1].Trim().Trim('"');
                    if (!Directory.Exists(folder))
                    {
                        MessageBox.Show("This folder doesn't exist anymore:\n\n" + folder, "FolderPop",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                        return 1;
                    }
                    folder = IOPath.GetFullPath(folder);
                    string[] dropped = args.Skip(2).ToArray();   // files dropped onto the folder's shortcut
                    if (dropped.Length > 0) Folder.Add(folder, dropped);
                    RunPopup(folder, dropped.Length > 0, false);
                    return 0;
                }

                // Double-click (no args), or files dropped onto FolderPop.exe: start a new folder.
                string created = Creator.NewFolder(args);
                RunPopup(created, true, true);
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString(), "FolderPop error", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }

        static void RunPopup(string folder, bool edit, bool isNew)
        {
            // Plain Win32 calls here keep WinForms out of the flyout's startup path.
            Native.POINT cursor;
            Native.GetCursorPos(out cursor);
            var mi = new Native.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            Native.GetMonitorInfo(Native.MonitorFromPoint(cursor, 2 /* nearest */), ref mi);

            List<Item> items = Folder.Load(folder);
            foreach (Item it in items) it.Icon = ShellIcon.Get(it.Path, 64);

            var app = new Application();
            app.ShutdownMode = ShutdownMode.OnMainWindowClose;
            app.Run(new Popup(folder, items, mi.rcWork, cursor, edit, isNew));
        }
    }

    // ---------------------------------------------------------------- folder contents

    class Item
    {
        public string Path;
        public string Name;
        public BitmapSource Icon;
    }

    static class Folder
    {
        public static List<Item> Load(string folder)
        {
            var list = new List<Item>();
            foreach (string p in Directory.EnumerateFileSystemEntries(folder))
            {
                FileAttributes a;
                try { a = File.GetAttributes(p); } catch { continue; }
                if ((a & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                bool dir = (a & FileAttributes.Directory) != 0;
                string name = dir ? IOPath.GetFileName(p) : IOPath.GetFileNameWithoutExtension(p);
                if (name.EndsWith(" - Shortcut")) name = name.Substring(0, name.Length - 11);
                var it = new Item();
                it.Path = p;
                it.Name = name;
                list.Add(it);
            }
            return list.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // Put dropped things into the folder. Shortcuts on the desktop are moved in (that's the point:
        // a tidier desktop); shortcuts from anywhere else are copied; apps, files and folders get a new
        // shortcut, so nothing real is ever moved. Returns how many were added.
        public static int Add(string folder, IEnumerable<string> paths)
        {
            int added = 0;
            string here = Normalize(folder);
            string[] desktops = {
                Normalize(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
                Normalize(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)) };

            foreach (string raw in paths)
            {
                try
                {
                    string p = IOPath.GetFullPath(raw.Trim().Trim('"'));
                    string parent = IOPath.GetDirectoryName(p) ?? "";
                    if (Normalize(p) == here || Normalize(parent) == here) continue; // already in it
                    string ext = IOPath.GetExtension(p).ToLowerInvariant();

                    if (File.Exists(p) && (ext == ".lnk" || ext == ".url"))
                    {
                        string dest = IOPath.Combine(folder, IOPath.GetFileName(p));
                        bool fromDesktop = desktops.Contains(Normalize(parent));
                        if (File.Exists(dest))
                        {
                            if (new FileInfo(dest).Length == new FileInfo(p).Length)
                            {
                                if (fromDesktop) TryDelete(p);   // same shortcut is already inside
                                continue;
                            }
                            dest = UniqueFile(folder, IOPath.GetFileName(p));
                        }
                        if (fromDesktop)
                        {
                            try { File.Move(p, dest); }
                            catch { File.Copy(p, dest); }      // e.g. the all-users desktop needs admin
                        }
                        else File.Copy(p, dest);
                    }
                    else if (File.Exists(p) || Directory.Exists(p))
                    {
                        bool dir = Directory.Exists(p);
                        string name = dir ? IOPath.GetFileName(p.TrimEnd('\\')) : IOPath.GetFileNameWithoutExtension(p);
                        if (string.IsNullOrEmpty(name)) name = p.Substring(0, 1) + " drive";
                        if (ext == ".exe")   // "mspaint" -> "Paint"
                        {
                            string desc = System.Diagnostics.FileVersionInfo.GetVersionInfo(p).FileDescription;
                            if (!string.IsNullOrWhiteSpace(desc) && desc.Length <= 40 &&
                                desc.IndexOfAny(IOPath.GetInvalidFileNameChars()) < 0)
                                name = desc.Trim();
                        }
                        string lnk = IOPath.Combine(folder, name + ".lnk");
                        if (File.Exists(lnk)) continue;
                        Shortcut.CreatePlain(lnk, p);
                    }
                    else continue;
                    added++;
                }
                catch { }
            }
            return added;
        }

        static void TryDelete(string p) { try { File.Delete(p); } catch { } }

        static string UniqueFile(string dir, string fileName)
        {
            string stem = IOPath.GetFileNameWithoutExtension(fileName), ext = IOPath.GetExtension(fileName);
            string p = IOPath.Combine(dir, fileName);
            for (int n = 2; File.Exists(p); n++) p = IOPath.Combine(dir, stem + " (" + n + ")" + ext);
            return p;
        }

        public static string Name(string folder)
        {
            return IOPath.GetFileName(folder.TrimEnd('\\', '/'));
        }

        public static string Id(string folder)
        {
            using (var sha = SHA1.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(Normalize(folder)));
                return BitConverter.ToString(h, 0, 6).Replace("-", "").ToLowerInvariant();
            }
        }

        public static string Normalize(string path)
        {
            try { path = IOPath.GetFullPath(path.Trim().Trim('"')); } catch { }
            return path.TrimEnd('\\', '/').ToLowerInvariant();
        }
    }

    // ---------------------------------------------------------------- the flyout

    // Small flyout that opens next to the taskbar icon you clicked. The process exits when it closes,
    // so nothing stays running in the background. In edit mode it stays open so you can drag things in.
    class Popup : Window
    {
        const int Cols = 3, MaxRows = 3, PerPage = Cols * MaxRows;
        const double CellW = 84, CellH = 90, TileSize = 52, Pad = 14, Shadow = 18, Gap = 10;
        static readonly Color Accent = Color.FromRgb(0x0A, 0x84, 0xFF);

        string folder;
        List<Item> items;
        readonly Native.RECT work;
        readonly Native.POINT cursor;
        readonly bool dark, test, isNew;
        readonly Brush fg;

        bool editMode, dirty, closing, placed, userMoved;
        int rows, page, pageCount;
        double viewW, viewH;

        Border panel;
        StackPanel inner, dots;
        TextBox titleBox;
        TextBlock hint;
        Shapes.Rectangle dropOutline;
        readonly ScaleTransform scale = new ScaleTransform(1, 1);
        readonly TranslateTransform slide = new TranslateTransform();
        readonly TranslateTransform stripShift = new TranslateTransform();
        Vector slideFrom;
        readonly Random rng = new Random();

        // drag-to-swipe state
        bool mouseDown, dragging;
        Point downPt;
        double dragBase;
        Grid pressedCell;
        Border pressedOverlay;
        DateTime lastWheel = DateTime.MinValue;

        public Popup(string folder, List<Item> items, Native.RECT work, Native.POINT cursor, bool edit, bool isNew)
        {
            this.folder = folder;
            this.items = items;
            this.work = work;
            this.cursor = cursor;
            this.isNew = isNew;
            editMode = edit;
            dark = Theme.IsDark();
            fg = dark ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E));
            test = Environment.GetEnvironmentVariable("FOLDERPOP_TEST") == "1"; // show without taking focus

            Title = Folder.Name(folder);
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            SizeToContent = SizeToContent.WidthAndHeight;
            UseLayoutRounding = true;
            Left = -32000; Top = -32000; // moved into place once its size is known
            AllowDrop = true;
            ShowActivated = !test;

            Build();
            Fill();

            Loaded += delegate { Place(); placed = true; Open(); };
           SizeChanged += delegate { if (placed && !userMoved) Place(); };   // grows as apps are added
            if (!test)
            {
                ContentRendered += delegate
                {
                    Activate();
                    if (editMode && isNew && titleBox != null) { titleBox.Focus(); titleBox.SelectAll(); }
                    else Focus();
                };
                // Clicking elsewhere closes it, except while editing (you're dragging things in).
                Deactivated += delegate { if (!editMode) AnimateClose(); };
            }
            KeyDown += OnKey;
            DragEnter += OnDragOver;
            DragOver += OnDragOver;
            DragLeave += delegate { Highlight(false); };
            Drop += OnDrop;
        }

        void Build()
        {
            var outer = new Grid();
            outer.Margin = new Thickness(Shadow); // room for the shadow
            Content = outer;

            panel = new Border();
            panel.CornerRadius = new CornerRadius(22);
            panel.Background = new SolidColorBrush(dark ? Color.FromRgb(0x26, 0x26, 0x2A) : Color.FromRgb(0xF6, 0xF6, 0xF9));
            panel.BorderThickness = new Thickness(1);
            Highlight(false);
            panel.Effect = new DropShadowEffect { BlurRadius = Shadow, ShadowDepth = 4, Direction = 270,
                                                  Opacity = dark ? 0.5 : 0.22 };
            var tg = new TransformGroup();
            tg.Children.Add(scale);
            tg.Children.Add(slide);
            panel.RenderTransform = tg;
            panel.Opacity = 0;
            outer.Children.Add(panel);

            inner = new StackPanel();
            panel.Child = inner;

            panel.PreviewMouseLeftButtonDown += OnPanelDown;
            panel.PreviewMouseMove += OnPanelMove;
            panel.PreviewMouseLeftButtonUp += OnPanelUp;
            panel.MouseWheel += OnWheel;
        }

        // (Re)build everything inside the panel for the current items and mode.
        void Fill()
        {
            inner.Children.Clear();
            dots = null; titleBox = null; hint = null; dropOutline = null;

            pageCount = Math.Max(1, (items.Count + PerPage - 1) / PerPage);
            page = Math.Min(page, pageCount - 1);
            rows = pageCount > 1 ? MaxRows : Math.Max(1, (items.Count + Cols - 1) / Cols);
            viewW = Cols * CellW;
            viewH = rows * CellH;
            Anim.Freeze(stripShift, TranslateTransform.XProperty);
            stripShift.X = -page * viewW;
            panel.Padding = new Thickness(Pad, 0, Pad, editMode ? Pad : (pageCount > 1 ? 8 : Pad - 4));

            // Grab bar across the top: drag it to move the window.
            var grip = new Border();
            grip.Height = 16;
            grip.Margin = new Thickness(-Pad, 0, -Pad, 0);   // full panel width
            grip.Background = Brushes.Transparent;
            grip.Cursor = Cursors.SizeAll;
            grip.ToolTip = "Drag to move";
            var pill = new Border();
            pill.Width = 34; pill.Height = 4;
            pill.CornerRadius = new CornerRadius(2);
            pill.Background = fg;
            pill.Opacity = 0.22;
            pill.HorizontalAlignment = HorizontalAlignment.Center;
            pill.VerticalAlignment = VerticalAlignment.Center;
            grip.Child = pill;
            grip.MouseEnter += delegate { pill.Opacity = 0.45; };
            grip.MouseLeave += delegate { pill.Opacity = 0.22; };
            grip.MouseLeftButtonDown += StartMove;
            inner.Children.Add(grip);

            // Title: plain text, or an editable name while editing.
            if (editMode)
            {
                titleBox = new TextBox();
                titleBox.Text = Title;
                titleBox.FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
                titleBox.FontSize = 14.5;
                titleBox.FontWeight = FontWeights.SemiBold;
                titleBox.Foreground = fg;
                titleBox.CaretBrush = fg;
                titleBox.Background = new SolidColorBrush(dark ? Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)
                                                               : Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
                titleBox.BorderThickness = new Thickness(0);
                titleBox.Padding = new Thickness(5, 3, 5, 3);
                titleBox.Margin = new Thickness(0, 0, 0, 8);
                titleBox.MaxLength = 60;
                titleBox.Width = viewW;
                titleBox.ToolTip = "Folder name";
                titleBox.KeyDown += (s, e) =>
                {
                    if (e.Key == Key.Enter) { Rename(titleBox.Text); panel.Focus(); e.Handled = true; }
                    else if (e.Key == Key.Escape) { titleBox.Text = Title; panel.Focus(); e.Handled = true; }
                };
                titleBox.LostKeyboardFocus += delegate { if (titleBox != null) Rename(titleBox.Text); };
                inner.Children.Add(titleBox);
            }
            else
            {
                var title = new TextBlock();
                title.Text = Title;
                title.FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
                title.FontSize = 14.5;
                title.FontWeight = FontWeights.SemiBold;
                title.Foreground = fg;
                title.Margin = new Thickness(6, 0, 6, 8);
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                title.MaxWidth = viewW;
                title.Background = Brushes.Transparent;   // whole title row is a drag handle too
                title.Cursor = Cursors.SizeAll;
                title.MouseLeftButtonDown += StartMove;
                inner.Children.Add(title);
            }

            if (items.Count > 0) inner.Children.Add(AppGrid());
            else if (!editMode) inner.Children.Add(EmptyState());

            if (editMode)
            {
                inner.Children.Add(DropZone(items.Count == 0 ? 150 : 56));
                inner.Children.Add(Footer());
            }

            var menu = new ContextMenu();
            if (!editMode)
            {
                var edit = new MenuItem { Header = "Edit folder (add or remove apps)" };
                edit.Click += delegate { SetEdit(true); };
                menu.Items.Add(edit);
            }
            var open = new MenuItem { Header = "Open in File Explorer" };
            open.Click += delegate { OpenInExplorer(); };
            menu.Items.Add(open);
            if (!editMode)
            {
                var refresh = new MenuItem { Header = "Refresh taskbar icon" };
                refresh.Click += delegate { FolderIcon.Ensure(folder, items, true); AnimateClose(); };
                menu.Items.Add(refresh);
            }
            panel.ContextMenu = menu;
        }

        FrameworkElement AppGrid()
        {
            var box = new StackPanel();
            var viewport = new Border();
            viewport.Width = viewW;
            viewport.Height = viewH;
            viewport.ClipToBounds = true;
            var canvas = new Canvas();   // a Canvas lets the page strip be wider than the viewport
            viewport.Child = canvas;
            var strip = new StackPanel();
            strip.Orientation = Orientation.Horizontal;
            strip.RenderTransform = stripShift;
            canvas.Children.Add(strip);
            for (int p = 0; p < pageCount; p++)
            {
                var ug = new UniformGrid();
                ug.Rows = rows; ug.Columns = Cols;
                ug.Width = viewW; ug.Height = viewH;
                foreach (Item it in items.Skip(p * PerPage).Take(PerPage))
                    ug.Children.Add(MakeCell(it));
                strip.Children.Add(ug);
            }
            box.Children.Add(viewport);

            if (pageCount > 1)
            {
                dots = new StackPanel();
                dots.Orientation = Orientation.Horizontal;
                dots.HorizontalAlignment = HorizontalAlignment.Center;
                dots.Margin = new Thickness(0, 4, 0, 0);
                for (int p = 0; p < pageCount; p++)
                {
                    var d = new Shapes.Ellipse();
                    d.Width = 6; d.Height = 6;
                    d.Margin = new Thickness(3, 0, 3, 0);
                    d.Fill = fg;
                    dots.Children.Add(d);
                }
                box.Children.Add(dots);
                UpdateDots();
            }
            return box;
        }

        FrameworkElement MakeCell(Item it)
        {
            var cell = new Grid();
            cell.Width = CellW; cell.Height = CellH;
            cell.Background = Brushes.Transparent;
            cell.ToolTip = it.Name;

            var sp = new StackPanel();
            sp.VerticalAlignment = VerticalAlignment.Top;
            sp.Margin = new Thickness(0, 6, 0, 0);

            var host = new Grid();
            host.Width = TileSize; host.Height = TileSize;
            host.RenderTransformOrigin = new Point(0.5, 0.5);
            var st = new ScaleTransform(1, 1);
            var rot = new RotateTransform(0);
            var tg = new TransformGroup();
            tg.Children.Add(st);
            tg.Children.Add(rot);
            host.RenderTransform = tg;
            host.Children.Add(Tiles.Make(it.Icon, TileSize, null));
            var press = new Border();
            press.CornerRadius = new CornerRadius(TileSize * Tiles.Corner);
            press.Background = Brushes.Black;
            press.Opacity = 0;
            host.Children.Add(press);
            sp.Children.Add(host);

            var label = new TextBlock();
            label.Text = it.Name;
            label.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            label.FontSize = 11.5;
            label.Foreground = fg;
            label.TextAlignment = TextAlignment.Center;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.MaxWidth = CellW - 8;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.Margin = new Thickness(4, 5, 4, 0);
            sp.Children.Add(label);
            cell.Children.Add(sp);

            if (editMode)
            {
                // Wiggle like iOS edit mode, with a remove badge.
                var wiggle = new DoubleAnimation(-2.0, 2.0, TimeSpan.FromMilliseconds(130));
                wiggle.AutoReverse = true;
                wiggle.RepeatBehavior = RepeatBehavior.Forever;
                wiggle.BeginTime = TimeSpan.FromMilliseconds(rng.Next(0, 130));
                rot.BeginAnimation(RotateTransform.AngleProperty, wiggle);

                var badge = new Border();
                badge.Width = 20; badge.Height = 20;
                badge.CornerRadius = new CornerRadius(10);
                badge.Background = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93));
                badge.BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(0x26, 0x26, 0x2A) : Colors.White);
                badge.BorderThickness = new Thickness(1.5);
                badge.HorizontalAlignment = HorizontalAlignment.Left;
                badge.VerticalAlignment = VerticalAlignment.Top;
                badge.Margin = new Thickness(-7, -7, 0, 0);
                badge.Cursor = Cursors.Hand;
                badge.ToolTip = "Remove " + it.Name + " (to Recycle Bin)";
                var minus = new Shapes.Rectangle();
                minus.Width = 8; minus.Height = 2;
                minus.Fill = Brushes.White;
                minus.HorizontalAlignment = HorizontalAlignment.Center;
                minus.VerticalAlignment = VerticalAlignment.Center;
                badge.Child = minus;
                badge.MouseLeftButtonUp += (s, e) => { e.Handled = true; Remove(it); };
                host.Children.Add(badge);
                return cell;
            }

            cell.Cursor = Cursors.Hand;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            cell.MouseEnter += delegate
            {
                Anim.To(st, ScaleTransform.ScaleXProperty, 1.07, 140, ease);
                Anim.To(st, ScaleTransform.ScaleYProperty, 1.07, 140, ease);
            };
            cell.MouseLeave += delegate
            {
                Anim.To(st, ScaleTransform.ScaleXProperty, 1.0, 140, ease);
                Anim.To(st, ScaleTransform.ScaleYProperty, 1.0, 140, ease);
                press.Opacity = 0;
            };
            cell.MouseLeftButtonDown += delegate
            {
                press.Opacity = 0.25;
                pressedCell = cell;
                pressedOverlay = press;
            };
            cell.MouseLeftButtonUp += (s, e) =>
            {
                press.Opacity = 0;
                if (!dragging && pressedCell == cell) Launch(it);
                e.Handled = true;
            };
            return cell;
        }

        FrameworkElement EmptyState()
        {
            var sp = new StackPanel();
            sp.Width = viewW;
            var body = new TextBlock();
            body.Text = "No apps yet.";
            body.FontSize = 12.5;
            body.Foreground = fg;
            body.Opacity = 0.75;
            body.HorizontalAlignment = HorizontalAlignment.Center;
            body.Margin = new Thickness(0, 24, 0, 0);
            sp.Children.Add(body);
            var pill = Pill("Add apps", true);
            pill.Margin = new Thickness(0, 12, 0, 18);
            pill.HorizontalAlignment = HorizontalAlignment.Center;
            pill.MouseLeftButtonUp += delegate { SetEdit(true); };
            sp.Children.Add(pill);
            return sp;
        }

        FrameworkElement DropZone(double height)
        {
            var g = new Grid();
            g.Width = viewW; g.Height = height;
            g.Margin = new Thickness(0, items.Count > 0 ? 6 : 0, 0, 0);
            dropOutline = new Shapes.Rectangle();
            dropOutline.RadiusX = dropOutline.RadiusY = 14;
            dropOutline.Stroke = fg;
            dropOutline.Opacity = 0.35;
            dropOutline.StrokeThickness = 1.5;
            dropOutline.StrokeDashArray = new DoubleCollection(new double[] { 4, 3 });
            g.Children.Add(dropOutline);
            var t = new TextBlock();
            t.Text = items.Count == 0 ? "Drag apps, shortcuts or files here" : "Drag more here";
            t.FontSize = 12.5;
            t.Foreground = fg;
            t.Opacity = 0.7;
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(t);
            return g;
        }

        FrameworkElement Footer()
        {
            var dp = new DockPanel();
            dp.Width = viewW;
            dp.Margin = new Thickness(0, 10, 0, 0);
            var done = Pill("Done", true);
            done.VerticalAlignment = VerticalAlignment.Center;
            done.MouseLeftButtonUp += delegate { AnimateClose(); };
            DockPanel.SetDock(done, Dock.Right);
            dp.Children.Add(done);
            hint = new TextBlock();
            hint.FontSize = 11;
            hint.Foreground = fg;
            hint.Opacity = 0.6;
            hint.TextWrapping = TextWrapping.Wrap;
            hint.VerticalAlignment = VerticalAlignment.Center;
            hint.Margin = new Thickness(2, 0, 10, 0);
            hint.Text = isNew ? "Then right-click “" + Title + "” on your desktop → Pin to taskbar."
                              : "Desktop shortcuts are moved in; others are copied.";
            dp.Children.Add(hint);
            return dp;
        }

        Border Pill(string text, bool primary)
        {
            var pill = new Border();
            pill.CornerRadius = new CornerRadius(14);
            pill.Padding = new Thickness(16, 5, 16, 6);
            pill.Background = primary ? (Brush)new SolidColorBrush(Accent)
                                      : new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80));
            pill.Cursor = Cursors.Hand;
            var t = new TextBlock();
            t.Text = text;
            t.FontSize = 12.5; t.FontWeight = FontWeights.SemiBold;
            t.Foreground = primary ? Brushes.White : fg;
            pill.Child = t;
            return pill;
        }

        void StartMove(object s, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            e.Handled = true;
            mouseDown = false;            // not a page swipe
            double l = Left, t = Top;
            try { DragMove(); } catch (InvalidOperationException) { }
            if (Left != l || Top != t) userMoved = true;   // stay where the user put it
        }

        void ShowHint(string text, bool error = false)
        {
            if (hint == null) return;
            hint.Text = text;
            hint.Foreground = error ? new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)) : fg;
            hint.Opacity = error ? 1 : 0.6;
        }

        void SetEdit(bool on)
        {
            editMode = on;
            Fill();
            Activate();
        }

        // ---- changing the folder

        void ReloadItems()
        {
            var old = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
            foreach (Item it in items) old[it.Path] = it.Icon;
            items = Folder.Load(folder);
            foreach (Item it in items)
            {
                BitmapSource ic;
                it.Icon = old.TryGetValue(it.Path, out ic) ? ic : ShellIcon.Get(it.Path, 64);
            }
            dirty = true;
        }

        void Remove(Item it)
        {
            try
            {
                if (Directory.Exists(it.Path))
                    VBFile.FileSystem.DeleteDirectory(it.Path, VBFile.UIOption.OnlyErrorDialogs, VBFile.RecycleOption.SendToRecycleBin);
                else
                    VBFile.FileSystem.DeleteFile(it.Path, VBFile.UIOption.OnlyErrorDialogs, VBFile.RecycleOption.SendToRecycleBin);
            }
            catch (Exception ex) { ShowHint("Couldn't remove " + it.Name + ": " + ex.Message, true); return; }
            ReloadItems();
            Fill();
            ShowHint("Moved “" + it.Name + "” to the Recycle Bin.");
        }

        void Rename(string raw)
        {
            char[] bad = IOPath.GetInvalidFileNameChars();
            string name = new string((raw ?? "").Where(ch => !bad.Contains(ch)).ToArray()).Trim().TrimEnd('.');
            if (name.Length == 0 || name == Title) { if (titleBox != null) titleBox.Text = Title; return; }

            string parent = IOPath.GetDirectoryName(folder);
            string newPath = IOPath.Combine(parent, name);
            bool caseOnly = string.Equals(newPath, folder, StringComparison.OrdinalIgnoreCase);
            if (!caseOnly && (Directory.Exists(newPath) || File.Exists(newPath)))
                newPath = Creator.Unique(parent, name);
            try
            {
                if (caseOnly)
                {
                    string tmp = folder + ".renaming";
                    Directory.Move(folder, tmp);
                    Directory.Move(tmp, newPath);
                }
                else Directory.Move(folder, newPath);
            }
            catch (Exception ex)
            {
                ShowHint("Couldn't rename: " + ex.Message, true);
                if (titleBox != null) titleBox.Text = Title;
                return;
            }

            string old = folder;
            folder = newPath;
            Title = Folder.Name(folder);
            foreach (Item it in items) it.Path = IOPath.Combine(folder, IOPath.GetFileName(it.Path));
            FolderIcon.Forget(old);
            string ico = FolderIcon.Ensure(folder, items, true);
            Shortcut.UpdateFor(old, folder, ico, Title);
            if (titleBox != null) titleBox.Text = Title;
            if (isNew) ShowHint("Then right-click “" + Title + "” on your desktop → Pin to taskbar.");
        }

        void OnDragOver(object s, DragEventArgs e)
        {
            bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
            // "Copy" so Explorer never deletes anything itself; we decide what to move or copy.
            e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            if (files)
            {
                if (!editMode) SetEdit(true);
                Highlight(true);
            }
        }

        void OnDrop(object s, DragEventArgs e)
        {
            Highlight(false);
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            int n = Folder.Add(folder, files);
            ReloadItems();
            Fill();
            GoTo(pageCount - 1);
            ShowHint(n == 0 ? "Already in this folder." : n == 1 ? "Added 1 item." : "Added " + n + " items.");
            Activate();
        }

        void Highlight(bool on)
        {
            panel.BorderBrush = on ? (Brush)new SolidColorBrush(Accent)
                : new SolidColorBrush(dark ? Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
            panel.BorderThickness = new Thickness(on ? 2 : 1);
            if (dropOutline != null)
            {
                dropOutline.Stroke = on ? new SolidColorBrush(Accent) : fg;
                dropOutline.Opacity = on ? 1 : 0.35;
            }
        }

        void OpenInExplorer()
        {
            System.Diagnostics.Process.Start("explorer.exe", "\"" + folder + "\"");
            if (!editMode) AnimateClose();
        }

        void Launch(Item it)
        {
            if (closing) return;
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(it.Path);
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                closing = true; // keep Deactivated from racing the message box
                MessageBox.Show(this, "Couldn't open " + it.Name + ".\n\n" + ex.Message, "FolderPop",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                closing = false;
                return;
            }
            AnimateClose();
        }

        // ---- placement: hug the taskbar edge the click came from

        void Place()
        {
            Matrix m = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle).CompositionTarget.TransformFromDevice;
            Point tl = m.Transform(new Point(work.Left, work.Top));
            Point br = m.Transform(new Point(work.Right, work.Bottom));
            Point c = m.Transform(new Point(cursor.X, cursor.Y));
            double W = ActualWidth, H = ActualHeight, x, y;
            double minX = tl.X - Shadow + Gap, maxX = br.X - W + Shadow - Gap;
            double minY = tl.Y - Shadow + Gap, maxY = br.Y - H + Shadow - Gap;
            const double s = 12;

            if (c.Y >= br.Y)      { x = c.X - W / 2; y = maxY; panel.RenderTransformOrigin = new Point(0.5, 1); slideFrom = new Vector(0, s); }
            else if (c.Y < tl.Y)  { x = c.X - W / 2; y = minY; panel.RenderTransformOrigin = new Point(0.5, 0); slideFrom = new Vector(0, -s); }
            else if (c.X < tl.X)  { x = minX; y = c.Y - H / 2; panel.RenderTransformOrigin = new Point(0, 0.5); slideFrom = new Vector(-s, 0); }
            else if (c.X >= br.X) { x = maxX; y = c.Y - H / 2; panel.RenderTransformOrigin = new Point(1, 0.5); slideFrom = new Vector(s, 0); }
            else                  { x = c.X - W / 2; y = c.Y - H / 2; panel.RenderTransformOrigin = new Point(0.5, 0.5); slideFrom = new Vector(0, 0); }

            Left = Math.Max(minX, Math.Min(maxX, x));
            Top = Math.Max(minY, Math.Min(maxY, y));
       }

        // ---- paging

        void GoTo(int target)
        {
            if (pageCount < 2) return;
            page = Math.Max(0, Math.Min(pageCount - 1, target));
            Anim.To(stripShift, TranslateTransform.XProperty, -page * viewW, 380,
                new ExponentialEase { Exponent = 6, EasingMode = EasingMode.EaseOut });
            UpdateDots();
        }

        void UpdateDots()
        {
            if (dots == null) return;
            for (int i = 0; i < dots.Children.Count; i++)
                Anim.To(dots.Children[i], OpacityProperty, i == page ? 0.9 : 0.25, 180, null);
        }

        void OnPanelDown(object s, MouseButtonEventArgs e)
        {
            mouseDown = true;
            dragging = false;
            downPt = e.GetPosition(this);
            pressedCell = null;
            pressedOverlay = null;
        }

        void OnPanelMove(object s, MouseEventArgs e)
        {
            if (!mouseDown || pageCount < 2) return;
            if (e.LeftButton != MouseButtonState.Pressed) { mouseDown = false; return; }
            double dx = e.GetPosition(this).X - downPt.X;
            if (!dragging && Math.Abs(dx) > 8)
            {
                dragging = true;
                panel.CaptureMouse();
                if (pressedOverlay != null) pressedOverlay.Opacity = 0;
                dragBase = Anim.Freeze(stripShift, TranslateTransform.XProperty);
            }
            if (dragging)
            {
                double x = dragBase + dx, min = -(pageCount - 1) * viewW;
                if (x > 0) x *= 0.35;                       // rubber-band past the ends
                if (x < min) x = min + (x - min) * 0.35;
                stripShift.X = x;
            }
        }

        void OnPanelUp(object s, MouseButtonEventArgs e)
        {
            mouseDown = false;
            if (!dragging) return;
            panel.ReleaseMouseCapture();
            double dx = e.GetPosition(this).X - downPt.X;
            int target = page;
            if (dx < -50) target++;
            else if (dx > 50) target--;
            GoTo(target);
            e.Handled = true;
            dragging = false;
        }

        void OnWheel(object s, MouseWheelEventArgs e)
        {
            if ((DateTime.Now - lastWheel).TotalMilliseconds < 300) return;
            lastWheel = DateTime.Now;
            GoTo(page + (e.Delta < 0 ? 1 : -1));
        }

        void OnKey(object s, KeyEventArgs e)
        {
            if (e.Handled) return;
            if (e.Key == Key.Escape) AnimateClose();
            else if (titleBox != null && titleBox.IsKeyboardFocused) return;
            else if (e.Key == Key.Right || e.Key == Key.PageDown) GoTo(page + 1);
            else if (e.Key == Key.Left || e.Key == Key.PageUp) GoTo(page - 1);
        }

        // ---- open / close

        void Open()
        {
            scale.ScaleX = scale.ScaleY = 0.9;
            slide.X = slideFrom.X; slide.Y = slideFrom.Y;
            var ease = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut };
            Anim.To(scale, ScaleTransform.ScaleXProperty, 1, 240, ease);
            Anim.To(scale, ScaleTransform.ScaleYProperty, 1, 240, ease);
            Anim.To(slide, TranslateTransform.XProperty, 0, 240, ease);
            Anim.To(slide, TranslateTransform.YProperty, 0, 240, ease);
            Anim.To(panel, OpacityProperty, 1, 150, null);

            // Keep the taskbar icon's mini-grid in step with the folder, once we're idle.
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate
            {
                try { FolderIcon.Ensure(folder, items, false); } catch { }
            }));
        }

        void AnimateClose()
        {
            if (closing) return;
            if (titleBox != null && titleBox.Text != Title) Rename(titleBox.Text);
            closing = true;
            if (dirty) { try { FolderIcon.Ensure(folder, items, false); } catch { } }
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseIn };
            Anim.To(scale, ScaleTransform.ScaleXProperty, 0.95, 120, ease);
            Anim.To(scale, ScaleTransform.ScaleYProperty, 0.95, 120, ease);
            Anim.To(slide, TranslateTransform.XProperty, slideFrom.X * 0.5, 120, ease);
            Anim.To(slide, TranslateTransform.YProperty, slideFrom.Y * 0.5, 120, ease);
            Anim.To(panel, OpacityProperty, 0, 120, ease, delegate { Close(); });
        }
    }

    static class Theme
    {
        public static bool IsDark()
        {
            try
            {
                object v = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1);
                return v is int && (int)v == 0;
            }
            catch { return false; }
        }
    }

    // ---------------------------------------------------------------- shared visuals

    static class Tiles
    {
        public const double Corner = 0.225; // iOS-ish rounded square

        public static Border Make(BitmapSource icon, double size, Color? fill)
        {
            var b = new Border();
            b.Width = size; b.Height = size;
            b.CornerRadius = new CornerRadius(size * Corner);
            b.BorderBrush = new SolidColorBrush(Color.FromArgb(0x1C, 0, 0, 0));
            b.BorderThickness = new Thickness(Math.Max(1, size / 64));
            if (fill.HasValue)
            {
                Color c = fill.Value;
                Color dark = Color.FromRgb((byte)(c.R * 0.82), (byte)(c.G * 0.82), (byte)(c.B * 0.82));
                b.Background = new LinearGradientBrush(c, dark, 90);
            }
            else
            {
                b.Background = new LinearGradientBrush(Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xEA, 0xED, 0xF2), 90);
            }
            if (icon != null)
            {
                var img = new Image();
                img.Source = icon;
                img.Width = img.Height = size * 0.66;
                img.Stretch = Stretch.Uniform;
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                b.Child = img;
            }
            return b;
        }
    }

    static class Anim
    {
        // Animate from the current value to `to`, leaving `to` as the base value afterwards.
        public static void To(DependencyObject o, DependencyProperty p, double to, double ms,
                              IEasingFunction ease, EventHandler done = null)
        {
            double from = (double)o.GetValue(p);
            var a = new DoubleAnimation(from, to, new Duration(TimeSpan.FromMilliseconds(ms)));
            a.EasingFunction = ease;
            if (done != null) a.Completed += done;
            o.SetValue(p, to);
            ((IAnimatable)o).BeginAnimation(p, a);
        }

        // Stop any animation, keeping the value it had reached.
        public static double Freeze(DependencyObject o, DependencyProperty p)
        {
            double cur = (double)o.GetValue(p);
            ((IAnimatable)o).BeginAnimation(p, null);
            o.SetValue(p, cur);
            return cur;
        }
    }

    // ---------------------------------------------------------------- taskbar icon (the folder look)

    static class FolderIcon
    {
        static readonly int[] Sizes = { 256, 64, 48, 40, 32, 24, 20, 16 };

        static string Dir
        {
            get
            {
                string d = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FolderPop", "icons");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        // Returns the icon file for a folder, re-rendering it if its first nine apps changed (or if forced).
        public static string Ensure(string folder, List<Item> items, bool force)
        {
            string id = Folder.Id(folder);
            string sigPath = IOPath.Combine(Dir, id + ".sig");
            string sig = "v1|" + string.Join("|", items.Take(9).Select(i => i.Path));
            string existing = Directory.GetFiles(Dir, id + "-*.ico").OrderByDescending(f => f).FirstOrDefault();
            if (!force && existing != null && File.Exists(sigPath) && File.ReadAllText(sigPath) == sig)
                return existing;

            var icons = new List<BitmapSource>();
            foreach (Item it in items.Take(9))
            {
                if (it.Icon == null) it.Icon = ShellIcon.Get(it.Path, 64);
                icons.Add(it.Icon);
            }
            string ico = IOPath.Combine(Dir, id + "-" + DateTime.UtcNow.Ticks + ".ico");
            WriteIco(ico, Sizes.Select(s => Png(Render(icons, null), s)).ToList());
            File.WriteAllText(sigPath, sig);

            if (existing != null)
            {
                Shortcut.UpdateFor(folder, null, ico, null);
                foreach (string old in Directory.GetFiles(Dir, id + "-*.ico"))
                    if (!string.Equals(old, ico, StringComparison.OrdinalIgnoreCase))
                        try { File.Delete(old); } catch { }
            }
            return ico;
        }

        // Drop cached icons for a folder path that no longer exists (after a rename).
        public static void Forget(string folder)
        {
            string id = Folder.Id(folder);
            foreach (string f in Directory.GetFiles(Dir, id + "*"))
                try { File.Delete(f); } catch { }
        }

        public static void WriteAppIcon(string path)
        {
            Color[] palette = {
                Color.FromRgb(0x34, 0xC7, 0x59), Color.FromRgb(0x0A, 0x84, 0xFF), Color.FromRgb(0xFF, 0x9F, 0x0A),
                Color.FromRgb(0xFF, 0x37, 0x5F), Color.FromRgb(0xBF, 0x5A, 0xF2), Color.FromRgb(0x5A, 0xC8, 0xFA),
                Color.FromRgb(0xFF, 0xD6, 0x0A), Color.FromRgb(0x30, 0xD1, 0x58), Color.FromRgb(0x5E, 0x5C, 0xE6) };
            WriteIco(path, Sizes.Select(s => Png(Render(null, palette), s)).ToList());
        }

        static FrameworkElement Render(List<BitmapSource> icons, Color[] colors)
        {
            var g = new Grid();
            g.Width = 256; g.Height = 256;
            var plate = new Border();
            plate.Margin = new Thickness(10);
            plate.CornerRadius = new CornerRadius(56);
            plate.Background = new LinearGradientBrush(Color.FromArgb(0xF2, 0xE4, 0xE8, 0xEE),
                                                       Color.FromArgb(0xF2, 0xC4, 0xCB, 0xD5), 90);
            plate.BorderBrush = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF));
            plate.BorderThickness = new Thickness(2);
            var ug = new UniformGrid();
            ug.Rows = 3; ug.Columns = 3;
            ug.Margin = new Thickness(20);
            int n = colors != null ? colors.Length : icons.Count;
            for (int i = 0; i < n && i < 9; i++)
            {
                var t = colors != null ? Tiles.Make(null, 54, colors[i]) : Tiles.Make(icons[i], 54, null);
                t.HorizontalAlignment = HorizontalAlignment.Center;
                t.VerticalAlignment = VerticalAlignment.Center;
                ug.Children.Add(t);
            }
            plate.Child = ug;
            g.Children.Add(plate);
            return g;
        }

        static byte[] Png(FrameworkElement v, int px)
        {
            v.Measure(new Size(256, 256));
            v.Arrange(new Rect(0, 0, 256, 256));
            v.UpdateLayout();
            double dpi = 96.0 * px / 256.0;
            var rtb = new RenderTargetBitmap(px, px, dpi, dpi, PixelFormats.Pbgra32);
            rtb.Render(v);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var ms = new MemoryStream()) { enc.Save(ms); return ms.ToArray(); }
        }

        static void WriteIco(string path, List<byte[]> pngs)
        {
            using (var bw = new BinaryWriter(File.Create(path)))
            {
                bw.Write((short)0); bw.Write((short)1); bw.Write((short)pngs.Count);
                int offset = 6 + 16 * pngs.Count;
                for (int i = 0; i < pngs.Count; i++)
                {
                    int s = Sizes[i];
                    bw.Write((byte)(s >= 256 ? 0 : s));
                    bw.Write((byte)(s >= 256 ? 0 : s));
                    bw.Write((byte)0); bw.Write((byte)0);
                    bw.Write((short)1); bw.Write((short)32);
                    bw.Write(pngs[i].Length);
                    bw.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (byte[] p in pngs) bw.Write(p);
            }
        }
    }

    // ---------------------------------------------------------------- making the pinnable shortcut

    static class Creator
    {
        // A new folder under Folders\ ("New Folder", "New Folder 2", ...) with a desktop shortcut to pin.
        public static string NewFolder(string[] files)
        {
            string root = Program.FoldersRoot;
            Directory.CreateDirectory(root);
            string folder = Unique(root, "New Folder");
            Directory.CreateDirectory(folder);
            if (files != null && files.Length > 0) Folder.Add(folder, files);
            MakeShortcut(folder, null);
            return folder;
        }

        public static string Unique(string parent, string name)
        {
            string p = IOPath.Combine(parent, name);
            for (int n = 2; Directory.Exists(p) || File.Exists(p) ||
                            File.Exists(IOPath.Combine(Desktop, IOPath.GetFileName(p) + ".lnk")); n++)
                p = IOPath.Combine(parent, name + " " + n);
            return p;
        }

        static string Desktop { get { return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory); } }

        public static string MakeShortcut(string folder, string outDir)
        {
            string name = Folder.Name(folder);
            string ico = FolderIcon.Ensure(folder, Folder.Load(folder), true);
            string lnk = IOPath.Combine(outDir ?? Desktop, name + ".lnk");
            Shortcut.Create(lnk, Program.ExePath, Shortcut.FolderArgs(folder), IOPath.GetDirectoryName(Program.ExePath), ico,
                "Open the " + name + " folder", "FolderPop." + Folder.Id(folder));
            return lnk;
        }
    }

    static class Shortcut
    {
        public static string FolderArgs(string folder) { return "--folder \"" + folder + "\""; }

        static string ParseFolder(string args)
        {
            string s = (args ?? "").Trim();
            if (s.StartsWith("--folder")) s = s.Substring(8).Trim();
            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                s = end > 0 ? s.Substring(1, end - 1) : s.Trim('"');
            }
            return s;
        }

        // The pinnable shortcut for a folder.
        public static void Create(string lnkPath, string exe, string args, string workDir, string icon,
                                  string desc, string appId)
        {
            var link = (IShellLinkW)new CShellLink();
            link.SetPath(exe);
            link.SetArguments(args);
            link.SetWorkingDirectory(workDir);
            link.SetIconLocation(icon, 0);
            link.SetDescription(desc);

            // A distinct AppUserModelID per folder lets several folders be pinned side by side.
            var store = (IPropertyStore)link;
            var key = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
            var pv = new PROPVARIANT { vt = 31, p = Marshal.StringToCoTaskMemUni(appId) };
            try { store.SetValue(ref key, ref pv); store.Commit(); }
            finally { Marshal.FreeCoTaskMem(pv.p); }

            ((IPersistFile)link).Save(lnkPath, true);
            Marshal.ReleaseComObject(link);
        }

        // An ordinary shortcut to an app, file or folder dropped into a folder.
        public static void CreatePlain(string lnkPath, string target)
        {
            var link = (IShellLinkW)new CShellLink();
            link.SetPath(target);
            link.SetWorkingDirectory(Directory.Exists(target) ? target : IOPath.GetDirectoryName(target));
            ((IPersistFile)link).Save(lnkPath, true);
            Marshal.ReleaseComObject(link);
        }

        // Update every desktop / pinned-taskbar shortcut for `folder`: point it at a new folder path,
        // a new icon and/or a new name. Pinned shortcuts keep their file name so the pin survives.
        public static void UpdateFor(string folder, string newFolder, string icon, string newName)
        {
            string target = Folder.Normalize(folder);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string[] dirs = {
                desktop,
                IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar") };
            foreach (string d in dirs)
            {
                if (!Directory.Exists(d)) continue;
                foreach (string lnk in Directory.GetFiles(d, "*.lnk"))
                {
                    bool matched = false;
                    try
                    {
                        var link = (IShellLinkW)new CShellLink();
                        ((IPersistFile)link).Load(lnk, 2);
                        var args = new StringBuilder(2048);
                        link.GetArguments(args, args.Capacity);
                        var path = new StringBuilder(2048);
                        link.GetPath(path, path.Capacity, IntPtr.Zero, 0);
                        bool ours = IOPath.GetFileName(path.ToString())
                                        .Equals("FolderPop.exe", StringComparison.OrdinalIgnoreCase);
                        if (ours && Folder.Normalize(ParseFolder(args.ToString())) == target)
                        {
                            matched = true;
                            if (newFolder != null)
                            {
                                link.SetArguments(FolderArgs(newFolder));
                                link.SetWorkingDirectory(IOPath.GetDirectoryName(Program.ExePath));
                            }
                            if (icon != null) link.SetIconLocation(icon, 0);
                            if (newName != null) link.SetDescription("Open the " + newName + " folder");
                            ((IPersistFile)link).Save(lnk, true);
                        }
                        Marshal.ReleaseComObject(link);
                    }
                    catch { }

                    if (matched && newName != null && d == desktop)
                    {
                        string dest = IOPath.Combine(d, newName + ".lnk");
                        if (!string.Equals(dest, lnk, StringComparison.OrdinalIgnoreCase) && !File.Exists(dest))
                            try { File.Move(lnk, dest); } catch { }
                    }
                }
            }
            Native.SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED: refresh icons
        }

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        class CShellLink { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr pfd, uint flags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
            void GetHotkey(out short hotkey);
            void SetHotkey(short hotkey);
            void GetShowCmd(out int showCmd);
            void SetShowCmd(int showCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int cch, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
            void Resolve(IntPtr hwnd, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            void GetCount(out uint count);
            void GetAt(uint index, out PROPERTYKEY key);
            void GetValue(ref PROPERTYKEY key, IntPtr pv);
            void SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
            void Commit();
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct PROPERTYKEY { public Guid fmtid; public uint pid; }

        [StructLayout(LayoutKind.Sequential)]
        struct PROPVARIANT { public ushort vt, r1, r2, r3; public IntPtr p; public IntPtr p2; }
    }

    // ---------------------------------------------------------------- big, alpha-correct shell icons

    static class ShellIcon
    {
        public static BitmapSource Get(string path, int size)
        {
            IntPtr hbm = IntPtr.Zero;
            try
            {
                IShellItemImageFactory f;
                SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out f);
                int hr = f.GetImage(new SIZE { cx = size, cy = size }, 0x1 | 0x4, out hbm); // BIGGERSIZEOK | ICONONLY
                Marshal.ReleaseComObject(f);
                if (hr != 0 || hbm == IntPtr.Zero) return Fallback(path);
                return FromHBitmap(hbm);
            }
            catch { return Fallback(path); }
            finally { if (hbm != IntPtr.Zero) Native.DeleteObject(hbm); }
        }

        static BitmapSource FromHBitmap(IntPtr hbm)
        {
            DIBSECTION ds;
            int n = GetObject(hbm, Marshal.SizeOf(typeof(DIBSECTION)), out ds);
            if (n == 0 || ds.dsBm.bmBitsPixel != 32 || ds.dsBm.bmBits == IntPtr.Zero)
            {
                var bs = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bs.Freeze();
                return bs;
            }
            int w = ds.dsBm.bmWidth, h = ds.dsBm.bmHeight, stride = ds.dsBm.bmWidthBytes;
            var px = new byte[stride * h];
            Marshal.Copy(ds.dsBm.bmBits, px, 0, px.Length);
            if (ds.dsBmih.biHeight > 0) // bottom-up DIB: flip rows
            {
                var row = new byte[stride];
                for (int y = 0; y < h / 2; y++)
                {
                    Buffer.BlockCopy(px, y * stride, row, 0, stride);
                    Buffer.BlockCopy(px, (h - 1 - y) * stride, px, y * stride, stride);
                    Buffer.BlockCopy(row, 0, px, (h - 1 - y) * stride, stride);
                }
            }
            bool anyAlpha = false;
            for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) { anyAlpha = true; break; }
            if (!anyAlpha) for (int i = 3; i < px.Length; i += 4) px[i] = 255;
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, px, stride);
            bmp.Freeze();
            return bmp;
        }

        static BitmapSource Fallback(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (var ic = Drawing.Icon.ExtractAssociatedIcon(path))
                {
                    var bs = Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    bs.Freeze();
                    return bs;
                }
            }
            catch { return null; }
        }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
        }

        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAP
        {
            public int bmType, bmWidth, bmHeight, bmWidthBytes;
            public ushort bmPlanes, bmBitsPixel;
            public IntPtr bmBits;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth, biHeight;
            public ushort biPlanes, biBitCount;
            public uint biCompression, biSizeImage;
            public int biXPelsPerMeter, biYPelsPerMeter;
            public uint biClrUsed, biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DIBSECTION
        {
            public BITMAP dsBm;
            public BITMAPINFOHEADER dsBmih;
            public uint dsBitfields0, dsBitfields1, dsBitfields2;
            public IntPtr dshSection;
            public uint dsOffset;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr pbc,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll")]
        static extern int GetObject(IntPtr h, int c, out DIBSECTION ds);
    }

    static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr h);
        [DllImport("shell32.dll")] public static extern void SHChangeNotify(int e, uint f, IntPtr a, IntPtr b);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT p, uint flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO mi);

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    }
}
