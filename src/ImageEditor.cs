// 簡單圖片編輯器：畫筆、螢光筆、箭頭、方框、文字、馬賽克、裁切；可撤銷／重做、複製、儲存回便利貼。
// 畫布座標＝完整底圖像素（裁切後也不變）；線寬、箭頭與字級以「畫面上的大小」為準，繪製時除以目前的縮放比例。
// 裁切只改「可見範圍 crop」，標註與底圖都保留；每個步驟是 ink 上的一個元素，裁切則是不在 ink 內的 CropMark。
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sh = System.Windows.Shapes;

namespace StickyNote
{
    class ImageEditor : Window
    {
        const int TPen = 0, TMarker = 1, TArrow = 2, TBox = 3, TText = 4, TMosaic = 5, TCrop = 6;
        static readonly string[] ToolNames = { "畫筆", "螢光筆", "箭頭", "方框", "文字", "馬賽克", "裁切" };
        static readonly string[] ToolTips = { "畫筆", "螢光筆", "箭頭", "方框", "文字", "馬賽克：拖出矩形，範圍內打上馬賽克（粗細＝顆粒大小）", "裁切：拖出矩形，放開即裁切（可撤銷，可再裁）" };
        static readonly string[] ColorNames = { "紅", "黃", "綠", "藍", "黑", "白" };
        static readonly string[] WidthNames = { "細", "中", "粗" };
        static readonly Brush[] Colors = { Br("#E53935"), Br("#FDD835"), Br("#43A047"), Br("#1E88E5"), Br("#212121"), Br("#FFFFFF") };
        static readonly double[] PenPx = { 2, 4, 7 }, MarkerPx = { 10, 16, 26 }, FontPx = { 16, 22, 32 }, MosaicPx = { 12, 20, 32 };   // 畫面上的像素
        static readonly Brush SelBg = Br("#CFE3F5"), SelLine = Br("#4A90D9"), Gray = Br("#999999"), DimBrush = Br("#99000000");
        const double MinDragPx = 6;   // 馬賽克／裁切的矩形在畫面上小於這個大小視為誤點
        static readonly ControlTemplate Tpl = MakeTemplate();

        readonly NoteWindow note;
        readonly Att att;
        readonly BitmapSource baseImg;
        readonly int bw, bh;
        readonly Canvas canvas, ink, overlay, holder;   // canvas＝底圖＋標註層 ink＋拖曳預覽 overlay（皆為完整圖片像素）；holder＝只露出 crop 範圍的外層
        readonly List<UIElement> done = new List<UIElement>(), undone = new List<UIElement>();
        readonly List<Button> toolBtns = new List<Button>(), colorBtns = new List<Button>(), widthBtns = new List<Button>();
        readonly TextBlock status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), MinWidth = 48, Foreground = Br("#2E7D32") };
        readonly DispatcherTimer flash = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        Button undoBtn, redoBtn;
        int tool, ci, wi = 1, prevTool, dragTool;
        UIElement cur, savedTop;
        Point start, last, boxPos;
        double scale = 1;
        TextBox editBox;
        bool force, closed, regionDrag;   // regionDrag＝正在拖馬賽克／裁切的矩形（預覽在 overlay，不是步驟）
        Int32Rect crop;                   // 目前可見範圍（完整圖片像素）
        Sh.Rectangle pvWhite, pvDash;
        Sh.Path pvDim;

        // 裁切步驟的標記：不在 ink 內，只記錄裁切前後的可見範圍
        sealed class CropMark : FrameworkElement
        {
            internal readonly Int32Rect Prev, Now;
            internal CropMark(Int32Rect prev, Int32Rect now) { Prev = prev; Now = now; }
        }

        static SolidColorBrush Br(string hex)
        {
            SolidColorBrush b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        static ControlTemplate MakeTemplate()
        {
            FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border), "bd");
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            cp.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
            bd.AppendChild(cp);
            ControlTemplate t = new ControlTemplate(typeof(Button));
            t.VisualTree = bd;
            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.7, "bd"));
            Trigger off = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            off.Setters.Add(new Setter(UIElement.OpacityProperty, 0.3, "bd"));
            t.Triggers.Add(hover);
            t.Triggers.Add(off);
            return t;
        }

        string DisplayName { get { return att.IsLink ? Path.GetFileName(att.Name.TrimEnd('\\')) : att.Name; } }
        UIElement LastStep() { return done.Count > 0 ? done[done.Count - 1] : null; }
        // 與上次儲存時的最後一步不同才算有變更；撤銷回儲存點就不算
        internal bool Dirty { get { return LastStep() != savedTop; } }

        internal ImageEditor(NoteWindow note, Att att, BitmapSource src)
        {
            this.note = note; this.att = att; baseImg = src;
            bw = src.PixelWidth; bh = src.PixelHeight;
            Title = "編輯圖片 - " + DisplayName;
            ShowInTaskbar = true; ResizeMode = ResizeMode.CanResize;
            FontFamily = new FontFamily("Microsoft JhengHei UI"); FontSize = 14;
            MinWidth = 380; MinHeight = 320;
            Rect wa = SystemParameters.WorkArea;
            double aw = wa.Width * 0.85, ah = wa.Height * 0.85;
            double s0 = Math.Min(1, Math.Min((aw - 56) / bw, (ah - 150) / bh));   // 初始大小依圖片比例，夾在工作區約 85% 內
            Width = Math.Max(MinWidth, Math.Min(aw, Math.Max(560, bw * s0 + 56)));
            Height = Math.Max(MinHeight, Math.Min(ah, bh * s0 + 150));
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            WrapPanel bar = new WrapPanel { Margin = new Thickness(6, 3, 6, 3) };
            StackPanel g = NewGroup(bar);
            for (int i = 0; i < ToolNames.Length; i++)
            {
                int k = i;
                if (i == TMosaic) g = NewGroup(bar);   // 馬賽克／裁切自成一組，窄視窗時整組換行
                Button b = Btn(ToolNames[i], ToolTips[i], delegate { SetTool(k); });
                toolBtns.Add(b); g.Children.Add(b);
            }
            g = NewGroup(bar);
            for (int i = 0; i < Colors.Length; i++)
            {
                int k = i;
                Button b = Btn(null, ColorNames[i] + "色", delegate { SetColor(k); });
                b.Width = 22; b.Height = 22; b.MinWidth = 0; b.Padding = new Thickness(0); b.Background = Colors[i];
                colorBtns.Add(b); g.Children.Add(b);
            }
            g = NewGroup(bar);
            double[] lh = { 2, 4, 7 };
            for (int i = 0; i < WidthNames.Length; i++)
            {
                int k = i;
                Button b = Btn(new Border { Width = 16, Height = lh[i], Background = Br("#333333"), CornerRadius = new CornerRadius(2) },
                    WidthNames[i] + "線", delegate { SetWidth(k); });
                widthBtns.Add(b); g.Children.Add(b);
            }
            g = NewGroup(bar);
            undoBtn = Btn("撤銷", "撤銷 (Ctrl+Z)", delegate { Undo(); });
            redoBtn = Btn("重做", "重做 (Ctrl+Y 或 Ctrl+Shift+Z)", delegate { Redo(); });
            g.Children.Add(undoBtn); g.Children.Add(redoBtn);
            g = NewGroup(bar);
            g.Children.Add(Btn("複製", "複製圖片，含標註 (Ctrl+C)", delegate { CopyToClipboard(); }));
            g.Children.Add(Btn("儲存", "儲存回便利貼 (Ctrl+S)", delegate { Save(); }));
            g.Children.Add(status);
            flash.Tick += delegate { flash.Stop(); status.Text = ""; };

            Image img = new Image { Source = baseImg, Width = bw, Height = bh, Stretch = Stretch.Fill };   // 明確指定像素尺寸，不受圖片 DPI 影響
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            ink = new Canvas { Width = bw, Height = bh, ClipToBounds = true };
            canvas = new Canvas { Width = bw, Height = bh, ClipToBounds = true, Background = Brushes.Transparent, Cursor = Cursors.Cross };
            overlay = new Canvas { Width = bw, Height = bh, IsHitTestVisible = false };
            canvas.Children.Add(img);
            canvas.Children.Add(ink);
            canvas.Children.Add(overlay);
            canvas.PreviewMouseLeftButtonDown += OnDown;
            canvas.MouseMove += OnMove;
            canvas.MouseLeftButtonUp += delegate { EndDrag(); };
            canvas.LostMouseCapture += delegate { EndDrag(); };

            crop = new Int32Rect(0, 0, bw, bh);
            holder = new Canvas { Width = bw, Height = bh, ClipToBounds = true };   // 裁切後只露出 crop 範圍；canvas 位移 (-x,-y)
            holder.Children.Add(canvas);
            Viewbox view = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(8), Child = holder };
            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.Children.Add(new Border { Background = Br("#F6F6F6"), BorderBrush = Br("#DDDDDD"), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar });
            Border area = new Border { Background = Br("#E4E4E4"), Child = view };
            Grid.SetRow(area, 1);
            root.Children.Add(area);
            Content = root;
            UpdateUi();
        }

        static StackPanel NewGroup(Panel parent)
        {
            StackPanel g = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 14, 2) };
            parent.Children.Add(g);
            return g;
        }

        static Button Btn(object content, string tip, Action act)
        {
            Button b = new Button { Content = content, ToolTip = tip, Focusable = false, Template = Tpl, Height = 28, MinWidth = 30,
                Margin = new Thickness(1, 0, 1, 0), Padding = new Thickness(8, 0, 8, 0), Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(1) };
            b.Click += delegate { act(); };
            return b;
        }

        // 目前選取的工具／顏色／粗細要看得出來；撤銷、重做無步驟時停用
        void UpdateUi()
        {
            for (int i = 0; i < toolBtns.Count; i++) Mark(toolBtns[i], i == tool);
            for (int i = 0; i < widthBtns.Count; i++) Mark(widthBtns[i], i == wi);
            for (int i = 0; i < colorBtns.Count; i++)
            {
                colorBtns[i].BorderBrush = i == ci ? SelLine : Gray;
                colorBtns[i].BorderThickness = new Thickness(i == ci ? 3 : 1);
            }
            undoBtn.IsEnabled = done.Count > 0;
            redoBtn.IsEnabled = undone.Count > 0;
        }

        static void Mark(Button b, bool on)
        {
            b.Background = on ? SelBg : Brushes.Transparent;
            b.BorderBrush = on ? SelLine : Brushes.Transparent;
        }

        void SetTool(int t)
        {
            CommitText();
            if (tool != TCrop) prevTool = tool;   // 記住裁切前用的工具，裁完切回去
            tool = t;
            canvas.Cursor = t == TText ? Cursors.IBeam : Cursors.Cross;
            UpdateUi();
        }
        void SetColor(int i) { ci = i; if (editBox != null) editBox.Foreground = Colors[i]; UpdateUi(); }
        void SetWidth(int i) { wi = i; UpdateUi(); }

        void Flash(string m) { status.Text = m; flash.Stop(); flash.Start(); }

        // Viewbox 目前的縮放比例（1＝原尺寸）
        double Scale()
        {
            try
            {
                UpdateLayout();   // 裁切或縮放視窗後先更新版面，才拿得到新的比例
                GeneralTransform t = canvas.TransformToAncestor(this);
                double s = t.Transform(new Point(1, 0)).X - t.Transform(new Point(0, 0)).X;
                if (s > 0.001 && !double.IsInfinity(s)) return s;
            }
            catch (InvalidOperationException) { }
            return 1;
        }

        // ───────── 繪圖 ─────────
        void OnDown(object s, MouseButtonEventArgs e)
        {
            if (editBox != null && editBox.IsMouseOver) return;   // 點在輸入框內：交給 TextBox
            CommitText();   // 點別處：定稿
            e.Handled = true;
            Point p = e.GetPosition(ink);
            scale = Scale();
            if (tool == TText) { StartText(p); return; }
            if (tool == TMosaic || tool == TCrop) { BeginRegion(p); return; }
            start = last = p;
            Brush br = Colors[ci];
            double w = (tool == TMarker ? MarkerPx : PenPx)[wi] / scale;
            if (tool == TPen || tool == TMarker)
            {
                Sh.Polyline pl = new Sh.Polyline { Stroke = br, StrokeThickness = w, StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = tool == TMarker ? 0.45 : 1, IsHitTestVisible = false };
                pl.Points.Add(p);
                pl.Points.Add(new Point(p.X + 0.01, p.Y));   // 單點一下也要留下一個點
                cur = pl;
            }
            else if (tool == TArrow) cur = new Sh.Path { Stroke = br, Fill = br, StrokeThickness = w, StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false };
            else
            {
                Sh.Rectangle r = new Sh.Rectangle { Stroke = br, StrokeThickness = w, StrokeLineJoin = PenLineJoin.Round, IsHitTestVisible = false };
                Canvas.SetLeft(r, p.X); Canvas.SetTop(r, p.Y);
                cur = r;
            }
            ink.Children.Add(cur);
            canvas.CaptureMouse();
        }

        void OnMove(object s, MouseEventArgs e)
        {
            if (cur == null) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }
            if (regionDrag) { last = ClampPt(e.GetPosition(ink)); UpdateRegion(); return; }
            Point p = last = e.GetPosition(ink);
            Sh.Polyline pl = cur as Sh.Polyline;
            Sh.Path path = cur as Sh.Path;
            Sh.Rectangle r = cur as Sh.Rectangle;
            if (pl != null) pl.Points.Add(p);
            else if (path != null) path.Data = ArrowGeo(start, p, path.StrokeThickness, scale);
            else if (r != null)
            {
                Canvas.SetLeft(r, Math.Min(start.X, p.X)); Canvas.SetTop(r, Math.Min(start.Y, p.Y));
                r.Width = Math.Abs(p.X - start.X); r.Height = Math.Abs(p.Y - start.Y);
            }
        }

        // 線＋實心三角箭頭畫在同一個 Path；箭頭大小隨線寬與縮放
        static Geometry ArrowGeo(Point a, Point b, double w, double s)
        {
            Vector v = b - a;
            double len = v.Length;
            if (len < 0.001) v = new Vector(1, 0); else v.Normalize();
            double head = Math.Min(len, 4 * w + 8 / s);
            Point bc = b - v * head;
            Vector n = new Vector(-v.Y, v.X) * (head * 0.45);
            StreamGeometry g = new StreamGeometry();
            using (StreamGeometryContext c = g.Open())
            {
                c.BeginFigure(a, false, false);
                c.LineTo(bc, true, false);
                c.BeginFigure(b, true, true);
                c.LineTo(bc + n, true, true);
                c.LineTo(bc - n, true, true);
            }
            g.Freeze();
            return g;
        }

        void EndDrag()
        {
            if (cur == null) return;
            if (regionDrag) { EndRegion(true); return; }
            UIElement e = cur;
            cur = null;
            bool tooShort = !(e is Sh.Polyline) && (last - start).Length < 6 / scale;   // 誤點的箭頭／方框不留下
            if (tooShort) ink.Children.Remove(e); else Register(e);
            if (canvas.IsMouseCaptured) canvas.ReleaseMouseCapture();
        }

        // ───────── 馬賽克／裁切 ─────────
        // 拖曳中只在 overlay 顯示預覽（虛線外框；裁切另把範圍外變暗），放開才成為一步
        Point ClampPt(Point p)
        {
            return new Point(Math.Max(crop.X, Math.Min(p.X, crop.X + crop.Width)), Math.Max(crop.Y, Math.Min(p.Y, crop.Y + crop.Height)));
        }

        void BeginRegion(Point p)
        {
            start = last = ClampPt(p);
            regionDrag = true; dragTool = tool;
            pvWhite = new Sh.Rectangle { Stroke = Brushes.White, IsHitTestVisible = false };
            pvDash = new Sh.Rectangle { Stroke = Br("#222222"), StrokeDashArray = new DoubleCollection(new double[] { 4, 3 }), IsHitTestVisible = false };
            if (tool == TCrop) { pvDim = new Sh.Path { Fill = DimBrush, IsHitTestVisible = false }; overlay.Children.Add(pvDim); }
            overlay.Children.Add(pvWhite);
            overlay.Children.Add(pvDash);
            cur = pvDash;
            UpdateRegion();
            canvas.CaptureMouse();
        }

        void UpdateRegion()
        {
            Rect sel = new Rect(start, last);
            foreach (Sh.Rectangle r in new Sh.Rectangle[] { pvWhite, pvDash })
            {
                r.StrokeThickness = 1.5 / scale;
                Canvas.SetLeft(r, sel.X); Canvas.SetTop(r, sel.Y);
                r.Width = sel.Width; r.Height = sel.Height;
            }
            if (pvDim == null) return;
            if ((last - start).Length < 3 / scale) { pvDim.Data = null; return; }   // 剛按下去還沒拖：不變暗
            GeometryGroup gg = new GeometryGroup { FillRule = FillRule.EvenOdd };
            gg.Children.Add(new RectangleGeometry(new Rect(crop.X, crop.Y, crop.Width, crop.Height)));
            gg.Children.Add(new RectangleGeometry(sel));
            pvDim.Data = gg;
        }

        // apply＝false 為取消（不留下任何步驟）
        void EndRegion(bool apply)
        {
            Rect r = new Rect(start, last);
            int t = dragTool;
            regionDrag = false; cur = null;
            overlay.Children.Clear();
            pvWhite = null; pvDash = null; pvDim = null;
            if (canvas.IsMouseCaptured) canvas.ReleaseMouseCapture();
            if (!apply) return;
            if (t == TCrop) ApplyCrop(r); else ApplyMosaic(r);
        }

        // 把 r（完整圖片像素）夾進可見範圍並對齊整數像素；畫面上小於 MinDragPx 的誤點回傳 false
        bool RegionOf(Rect r, out Int32Rect o)
        {
            o = new Int32Rect(0, 0, 0, 0);
            if (r.IsEmpty) return false;
            double l = Math.Floor(Math.Max(r.Left, crop.X)), t = Math.Floor(Math.Max(r.Top, crop.Y));
            double rt = Math.Ceiling(Math.Min(r.Right, crop.X + crop.Width)), b = Math.Ceiling(Math.Min(r.Bottom, crop.Y + crop.Height));
            if (!(rt > l && b > t)) return false;
            double s = Scale();
            if ((rt - l) * s < MinDragPx || (b - t) * s < MinDragPx) return false;
            o = new Int32Rect((int)l, (int)t, (int)(rt - l), (int)(b - t));
            return true;
        }

        void SetCrop(Int32Rect c)
        {
            crop = c;
            holder.Width = c.Width; holder.Height = c.Height;
            Canvas.SetLeft(canvas, -c.X); Canvas.SetTop(canvas, -c.Y);
        }

        // 裁切：成立才回傳 true 並成為一步；與目前可見範圍相同也不算
        internal bool ApplyCrop(Rect r)
        {
            CommitText();
            if (cur != null) return false;
            Int32Rect c;
            if (!RegionOf(r, out c)) return false;
            if (c.X == crop.X && c.Y == crop.Y && c.Width == crop.Width && c.Height == crop.Height) return false;
            CropMark m = new CropMark(crop, c);
            SetCrop(c);
            Register(m);
            if (tool == TCrop) SetTool(prevTool);   // 裁完切回先前的工具，避免誤裁第二次
            return true;
        }

        // 馬賽克：取當下合成畫面（底圖＋標註）該區域，依區塊平均色（預乘 alpha）產生點陣圖，蓋在 ink 上
        internal bool ApplyMosaic(Rect r)
        {
            CommitText();
            if (cur != null) return false;
            Int32Rect c;
            if (!RegionOf(r, out c)) return false;
            int b = (int)Math.Max(6, Math.Round(MosaicPx[wi] / Scale()));   // 顆粒：畫面約 12／20／32 px，且不小於 6 個圖片像素
            int w = c.Width, h = c.Height, stride = w * 4;
            byte[] src = new byte[stride * h], dst = new byte[stride * h];
            RenderFull().CopyPixels(c, src, stride, 0);
            for (int y0 = 0; y0 < h; y0 += b)
                for (int x0 = 0; x0 < w; x0 += b)
                {
                    int x1 = Math.Min(w, x0 + b), y1 = Math.Min(h, y0 + b), n = (x1 - x0) * (y1 - y0);   // 邊緣不足一格也照實平均
                    long c0 = 0, c1 = 0, c2 = 0, c3 = 0;
                    for (int y = y0; y < y1; y++)
                        for (int x = x0; x < x1; x++)
                        {
                            int i = y * stride + x * 4;
                            c0 += src[i]; c1 += src[i + 1]; c2 += src[i + 2]; c3 += src[i + 3];
                        }
                    byte v0 = (byte)((c0 + n / 2) / n), v1 = (byte)((c1 + n / 2) / n), v2 = (byte)((c2 + n / 2) / n), v3 = (byte)((c3 + n / 2) / n);
                    int pad = 255 - v3;   // 一律補白成不透明：半透明的馬賽克會讓底下原內容透出來
                    v0 = (byte)Math.Min(255, v0 + pad); v1 = (byte)Math.Min(255, v1 + pad); v2 = (byte)Math.Min(255, v2 + pad); v3 = 255;
                    for (int y = y0; y < y1; y++)
                        for (int x = x0; x < x1; x++)
                        {
                            int i = y * stride + x * 4;
                            dst[i] = v0; dst[i + 1] = v1; dst[i + 2] = v2; dst[i + 3] = v3;
                        }
                }
            BitmapSource bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, dst, stride);
            bmp.Freeze();
            Image img = new Image { Source = bmp, Width = w, Height = h, Stretch = Stretch.Fill, IsHitTestVisible = false };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
            Canvas.SetLeft(img, c.X); Canvas.SetTop(img, c.Y);
            ink.Children.Add(img);
            Register(img);
            return true;
        }

        // ───────── 文字 ─────────
        void StartText(Point p)
        {
            double s = scale, fs = FontPx[wi] / s;
            boxPos = p;
            editBox = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxWidth = crop.Width, MinWidth = fs * 3,
                Foreground = Colors[ci], CaretBrush = Colors[ci], FontFamily = new FontFamily(Hub.FontName), FontSize = fs,
                Background = Brushes.Transparent, BorderBrush = Gray, BorderThickness = new Thickness(1 / s), Padding = new Thickness(2 / s) };
            editBox.TextChanged += delegate { ClampBox(); Dispatcher.BeginInvoke(new Action(ClampBox), DispatcherPriority.Loaded); };   // 版面更新後再校正一次
            ink.Children.Add(editBox);
            ClampBox();
            TextBox box = editBox;
            Dispatcher.BeginInvoke(new Action(delegate { box.Focus(); Keyboard.Focus(box); }), DispatcherPriority.Input);
        }

        // 靠近右／下邊界時把輸入框往內移，確保看得到字
        void ClampBox()
        {
            if (editBox == null) return;
            editBox.UpdateLayout();   // 文字剛改過，先更新版面才拿得到新尺寸
            editBox.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size d = editBox.DesiredSize;
            Canvas.SetLeft(editBox, Math.Max(crop.X, Math.Min(boxPos.X, crop.X + crop.Width - d.Width)));   // 以目前可見範圍為界
            Canvas.SetTop(editBox, Math.Max(crop.Y, Math.Min(boxPos.Y, crop.Y + crop.Height - d.Height)));
        }

        void CommitText()
        {
            if (editBox == null) return;
            ClampBox();
            TextBox b = editBox;
            editBox = null;
            bool focused = b.IsKeyboardFocusWithin;
            ink.Children.Remove(b);
            if (focused) Focus();
            if (b.Text.Trim().Length == 0) return;   // 空白不留下
            TextBlock t = new TextBlock { Text = b.Text, Foreground = b.Foreground, FontFamily = b.FontFamily, FontSize = b.FontSize,
                TextWrapping = TextWrapping.Wrap, MaxWidth = crop.Width, Padding = new Thickness(b.Padding.Left + b.BorderThickness.Left), IsHitTestVisible = false };
            Canvas.SetLeft(t, Canvas.GetLeft(b)); Canvas.SetTop(t, Canvas.GetTop(b));
            ink.Children.Add(t);
            Register(t);
        }

        // ───────── 步驟（撤銷／重做） ─────────
        void Register(UIElement e) { done.Add(e); undone.Clear(); UpdateUi(); }

        // 新增一個圖形（一筆／一個圖形／一段文字為一步）；新增後清空重做
        internal void AddShape(UIElement e)
        {
            CommitText();
            if (!ink.Children.Contains(e)) ink.Children.Add(e);
            Register(e);
        }

        internal bool Undo()
        {
            CommitText();
            if (cur != null || done.Count == 0) return false;
            UIElement e = LastStep();
            done.RemoveAt(done.Count - 1);
            CropMark m = e as CropMark;
            if (m != null) SetCrop(m.Prev); else ink.Children.Remove(e);
            undone.Add(e);
            UpdateUi();
            return true;
        }

        internal bool Redo()
        {
            CommitText();
            if (cur != null || undone.Count == 0) return false;
            UIElement e = undone[undone.Count - 1];
            undone.RemoveAt(undone.Count - 1);
            CropMark m = e as CropMark;
            if (m != null) SetCrop(m.Now); else ink.Children.Add(e);
            done.Add(e);
            UpdateUi();
            return true;
        }

        // ───────── 合成／複製／儲存 ─────────
        // 底圖＋標註，原始像素尺寸、96 dpi；不含工具列、輸入框、拖曳預覽。裁切過就只輸出可見範圍（與完整合成圖該區域逐像素相同）
        internal BitmapSource Flatten()
        {
            if (regionDrag) EndRegion(false); else EndDrag();   // 拖到一半的馬賽克／裁切：取消，不套用
            CommitText();
            BitmapSource full = RenderFull();
            if (crop.X == 0 && crop.Y == 0 && crop.Width == bw && crop.Height == bh) return full;
            int stride = crop.Width * 4;
            byte[] px = new byte[stride * crop.Height];
            full.CopyPixels(crop, px, stride, 0);
            BitmapSource part = BitmapSource.Create(crop.Width, crop.Height, 96, 96, PixelFormats.Pbgra32, null, px, stride);
            part.Freeze();
            return part;
        }

        // 完整底圖＋標註（不受裁切影響）
        RenderTargetBitmap RenderFull()
        {
            ink.UpdateLayout();   // 剛定稿的文字要先排版，否則會漏畫
            ink.Measure(new Size(bw, bh));   // 視窗尚未顯示（沒有排版）時也要能正確輸出
            ink.Arrange(new Rect(0, 0, bw, bh));
            Rect all = new Rect(0, 0, bw, bh);
            DrawingVisual dv = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.NearestNeighbor);   // 1:1 輸出，底圖像素不重新取樣
            using (DrawingContext dc = dv.RenderOpen())
            {
                dc.DrawImage(baseImg, all);
                dc.DrawRectangle(new VisualBrush(ink) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = all, Stretch = Stretch.Fill }, null, all);
            }
            RenderTargetBitmap rtb = new RenderTargetBitmap(bw, bh, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        // 圖片（Bitmap）與 "PNG" 串流都放進剪貼簿，不需先儲存
        internal bool CopyToClipboard()
        {
            BitmapSource bmp = Flatten();
            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            MemoryStream ms = new MemoryStream();
            enc.Save(ms);
            ms.Position = 0;
            DataObject d = new DataObject();
            d.SetImage(bmp);
            d.SetData("PNG", ms);
            if (!Hub.Retry<bool>(() => { Clipboard.SetDataObject(d, true); return true; }, 5))
            {
                Hub.Msg("剪貼簿正被其他程式使用，請稍後再試。");
                return false;
            }
            Flash("已複製");
            return true;
        }

        internal bool Save() { return SaveCore(false); }

        bool SaveCore(bool quiet)
        {
            BitmapSource img = Flatten();
            string err = note.ApplyEdit(att, img);
            if (err != null) { if (!quiet) Hub.Msg(err); return false; }
            savedTop = LastStep();
            Title = "編輯圖片 - " + DisplayName;
            Flash("已儲存");
            UpdateUi();
            return true;
        }

        // 登出時：有未儲存變更就直接存，不跳視窗
        internal void SaveIfDirty() { CommitText(); if (Dirty) SaveCore(true); }

        // ───────── 視窗 ─────────
        internal void BringFront()
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show();
            Activate();
        }

        // 使用者可取消的關閉：回傳是否真的關了
        internal bool TryClose() { BringFront(); Close(); return closed; }
        internal void ForceClose() { force = true; Close(); }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!force && !Hub.Exiting)
            {
                CommitText();
                if (Dirty)
                {
                    MessageBoxResult r = MessageBox.Show(this, "圖片有未儲存的變更。\n要儲存嗎？（是＝儲存、否＝不儲存）", "編輯圖片", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                    if (r == MessageBoxResult.Cancel || (r == MessageBoxResult.Yes && !Save())) { e.Cancel = true; return; }
                }
            }
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            closed = true;
            flash.Stop();
            note.EditorClosed(att);
            base.OnClosed(e);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0, shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            bool typing = editBox != null && editBox.IsKeyboardFocusWithin;   // 輸入文字時 Ctrl+Z／Y 交給 TextBox
            if (e.Key == Key.Escape && regionDrag) EndRegion(false);
            else if (e.Key == Key.Escape && editBox != null) CommitText();
            else if (ctrl && e.Key == Key.S) Save();
            else if (ctrl && !typing && e.Key == Key.Z && !shift) Undo();
            else if (ctrl && !typing && (e.Key == Key.Y || (e.Key == Key.Z && shift))) Redo();
            else if (ctrl && e.Key == Key.C && (!typing || editBox.SelectionLength == 0)) CopyToClipboard();   // 輸入中但沒選字：複製整張圖
            else return;
            e.Handled = true;
        }
    }
}
