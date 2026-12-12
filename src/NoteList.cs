// 「所有便利貼」視窗：列出每一則的名稱、內容預覽與建立時間，點一下就打開。
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace StickyNote
{
    class NoteList : Window
    {
        static NoteList open;
        readonly StackPanel panel = new StackPanel { Margin = new Thickness(10) };

        internal static void ShowList()
        {
            if (open == null) { open = new NoteList(); open.Show(); }
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
        }

        // 便利貼有變動時呼叫；清單沒開就不做事
        internal static void Changed() { if (open != null) open.Fill(); }

        NoteList()
        {
            Title = "所有便利貼"; Width = 420; Height = 520; MinWidth = 260; MinHeight = 200;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Microsoft JhengHei UI"); FontSize = 16; Background = Brushes.WhiteSmoke;
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Closed += delegate { open = null; };
            Fill();
        }

        void Fill()
        {
            panel.Children.Clear();
            for (int i = Hub.Notes.Count - 1; i >= 0; i--) panel.Children.Add(Row(Hub.Notes[i]));   // 新的在上面
        }

        static TextBlock Line(string text, double size, double opacity)
        {
            return new TextBlock { Text = text, FontSize = size, Opacity = opacity, TextTrimming = TextTrimming.CharacterEllipsis };
        }

        static Border Row(NoteWindow n)
        {
            StackPanel s = new StackPanel();
            TextBlock name = Line(n.Summary(), 16, 1);
            name.FontWeight = FontWeights.SemiBold;
            s.Children.Add(name);
            string p = n.Preview();
            if (p.Length > 0) s.Children.Add(Line(p, 14, 0.75));
            s.Children.Add(Line(n.Created() + (n.Hidden ? "　已收起" : ""), 12, 0.6));
            Border b = new Border { Child = s, Background = n.Background, CornerRadius = new CornerRadius(5), Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 8), BorderBrush = Brushes.Silver, BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = "點一下打開" };
            b.MouseLeftButtonUp += delegate { n.Reveal(); };
            return b;
        }
    }
}
