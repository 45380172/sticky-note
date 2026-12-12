// 便利貼：極簡 Windows 桌面便利貼（純文字＋圖片／檔案附件，無 Markdown，圖文可穿插）。
// 資料預設放在 exe 旁的 notes\ 資料夾；可由 exe 旁「儲存位置.txt」改位置；環境變數 STICKY_DATA 優先（測試用）。
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace StickyNote
{
    // 附件：IsLink 為 true 時 Name 是完整路徑（只存參照）；否則是 files\ 內的檔名（副本）
    // Orig：編輯過的圖片其原圖檔名（存在 <便利貼資料夾>\originals\），沒編輯過為 null
    // After：這個附件下方的文字；Box：對應的文字框（只是畫面，內容以 After 為準）
    class Att { public bool IsLink; public string Name, Orig; public string After = ""; public TextBox Box; }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Hub.ExePath = Process.GetCurrentProcess().MainModule.FileName;
            Hub.ExeDir = Path.GetDirectoryName(Hub.ExePath);
            // 換儲存位置後的重新啟動：先等舊行程結束，才不會被當成第二個實例
            for (int i = 0; i + 1 < args.Length; i++)
            {
                int pid;
                if (args[i] == "--wait" && int.TryParse(args[i + 1], out pid))
                {
                    try { using (Process old = Process.GetProcessById(pid)) old.WaitForExit(20000); }
                    catch (ArgumentException) { }          // 已經結束
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { }
                }
            }
            if (!Hub.ChooseDataDir()) return;   // 決定資料夾（在 mutex 之前）
            // mutex／event 名稱跟資料夾路徑雜湊，測試實例與正式實例互不干擾
            string hash;
            using (SHA1 sha = SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Hub.DataDir.ToLowerInvariant()))).Replace("-", "");
            bool first;
            Mutex mutex = new Mutex(true, "Local\\StickyNote.Mutex." + hash, out first);
            EventWaitHandle showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\StickyNote.Show." + hash);
            if (!first) { showEvt.Set(); return; }   // 已有實例：請它顯示全部
            Hub.InstanceMutex = mutex;
            Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Hub.Start(showEvt);
            app.Run();
            GC.KeepAlive(Hub.InstanceMutex);
        }
    }

    // 全域管理：便利貼清單、系統匣、快捷鍵、錯誤記錄
    static class Hub
    {
        public static string ExePath, ExeDir, DataDir;
        public static bool TestMode, Exiting, SaveBlocked;   // TestMode＝STICKY_DATA 指定了資料夾；SaveBlocked＝搬移期間暫停自動儲存
        public static Mutex InstanceMutex;
        public static double Dpi = 1;
        public static readonly List<NoteWindow> Notes = new List<NoteWindow>();
        static WF.NotifyIcon tray;
        static WF.ToolStripMenuItem listItem, autoItem;
        static HwndSource hotSrc;
        static bool crashing;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);

        public static void Start(EventWaitHandle showEvt)
        {
            Application app = Application.Current;
            using (SD.Graphics g = SD.Graphics.FromHwnd(IntPtr.Zero)) Dpi = g.DpiX / 96.0;
            app.DispatcherUnhandledException += (s, e) => { LogCrash(e.Exception); e.Handled = true; };
            AppDomain.CurrentDomain.UnhandledException += (s, e) => LogCrash(e.ExceptionObject as Exception);
            app.SessionEnding += (s, e) => { foreach (NoteWindow n in Notes.ToArray()) n.SaveEditors(); Exiting = true; SaveAll(); Cleanup(); };
            app.Exit += (s, e) => Cleanup();
            Directory.CreateDirectory(DataDir);
            LoadSettings();
            string[] dirs = Directory.GetDirectories(DataDir);
            Array.Sort(dirs, StringComparer.Ordinal);
            foreach (string d in dirs)
            {
                try { Notes.Add(new NoteWindow(d)); }
                catch (Exception) { }   // 單則載入失敗不影響其他則
            }
            BuildTray();
            RegisterHotkey();
            Thread th = new Thread(delegate()
            {
                while (showEvt.WaitOne())
                    try { app.Dispatcher.BeginInvoke(new Action(ShowAll)); } catch (Exception) { }
            });
            th.IsBackground = true;
            th.Start();
            if (Notes.Count == 0) NewNote(null);
            else if (Notes.All(n => n.Hidden)) ShowAll();   // 全部收起時也顯示，避免以為沒開
            else foreach (NoteWindow n in Notes) if (!n.Hidden) n.Show();
        }

        public static void Msg(string m) { MessageBox.Show(m, "便利貼", MessageBoxButton.OK, MessageBoxImage.Information); }

        // 剪貼簿被占用時會丟 COMException／ExternalException，重試幾次後放棄
        public static T Retry<T>(Func<T> f, int tries)
        {
            for (int i = 0; i < tries; i++)
            {
                try { return f(); }
                catch (ExternalException) { if (i < tries - 1) Thread.Sleep(60); }
            }
            return default(T);
        }
        public static IDataObject GetClip(int tries) { return Retry<IDataObject>(() => Clipboard.GetDataObject(), tries); }

        public static NoteWindow NewNote(Window anchor)
        {
            NoteWindow n = new NoteWindow(null);
            if (anchor != null) PlaceAt(n, anchor.Left + 30, anchor.Top + 30);
            else
            {
                SD.Point c = WF.Cursor.Position;
                PlaceAt(n, c.X / Dpi - 20, c.Y / Dpi - 15);
            }
            Notes.Add(n);
            n.MarkDirty();
            n.BringFront();
            n.FocusText();
            return n;
        }

        // 把視窗放在指定位置，並夾在該螢幕工作區內
        static void PlaceAt(Window w, double l, double t)
        {
            SD.Rectangle a = WF.Screen.FromPoint(new SD.Point((int)(l * Dpi), (int)(t * Dpi))).WorkingArea;
            w.Left = Math.Max(a.Left / Dpi, Math.Min(l, a.Right / Dpi - w.Width));
            w.Top = Math.Max(a.Top / Dpi, Math.Min(t, a.Bottom / Dpi - w.Height));
        }

        // 還原位置若已在所有螢幕外，拉回主螢幕可見區
        public static void KeepVisible(Window w)
        {
            SD.Rectangle bar = new SD.Rectangle((int)(w.Left * Dpi), (int)(w.Top * Dpi), (int)(w.Width * Dpi), (int)(30 * Dpi));
            foreach (WF.Screen s in WF.Screen.AllScreens)
            {
                SD.Rectangle i = SD.Rectangle.Intersect(s.WorkingArea, bar);
                if (i.Width >= 60 && i.Height >= 10) return;
            }
            SD.Rectangle a = WF.Screen.PrimaryScreen.WorkingArea;
            w.Left = a.Left / Dpi + 40;
            w.Top = a.Top / Dpi + 40;
        }

        public static void ShowAll()
        {
            NoteWindow last = null;
            foreach (NoteWindow n in Notes.ToArray()) { n.Reveal(); last = n; }
            if (last != null) last.BringFront();
        }
        public static void HideAll() { foreach (NoteWindow n in Notes.ToArray()) if (!n.Hidden) n.Collapse(); }

        // 全部存檔；任何一則存不進去（被鎖住）就回傳 false
        public static bool SaveAll()
        {
            bool ok = true;
            foreach (NoteWindow n in Notes.ToArray())
            {
                bool s = false;
                for (int i = 0; i < 3 && !s; i++) { s = n.Save(); if (!s) Thread.Sleep(150); }
                ok &= s;
            }
            return ok;
        }

        public static void Quit()
        {
            foreach (NoteWindow n in Notes.ToArray()) if (!n.CloseEditors(true)) return;   // 編輯視窗選「取消」就中止結束
            Exiting = true;
            SaveAll();
            Application.Current.Shutdown();
        }

        static void Cleanup()
        {
            if (hotSrc != null) { UnregisterHotKey(hotSrc.Handle, 1); hotSrc.Dispose(); hotSrc = null; }
            if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
        }

        static void LogCrash(Exception ex)
        {
            if (crashing) return;
            crashing = true;
            try { SaveAll(); } catch (Exception) { }
            try { File.AppendAllText(Path.Combine(ExeDir, "error.log"), DateTime.Now.ToString("s") + "\r\n" + ex + "\r\n\r\n"); } catch (Exception) { }
            try { Msg("便利貼發生未預期的錯誤，內容已先儲存。詳情請見 error.log。"); } catch (Exception) { }
            crashing = false;
        }

        // ───────── 共用設定：字型與上次的視窗大小（存在 notes\settings.txt） ─────────
        public static string FontName = "Microsoft JhengHei UI";
        public static float FontPt = 13.5f;
        public static bool FontBold, FontItalic;
        public static double NoteW = 440, NoteH = 480;   // 新便利貼沿用上次調整的大小
        public static int NoteColor;                     // 新便利貼沿用上次選的顏色
        static bool sizeDirty;
        static string SettingsPath { get { return Path.Combine(DataDir, "settings.txt"); } }

        class Owner : WF.IWin32Window { public IntPtr Handle { get; set; } }

        static void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return;
                foreach (string line in File.ReadAllLines(SettingsPath, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i), v = line.Substring(i + 1).Trim();
                    float pt;
                    if (k == "font" && v.Length > 0) FontName = v;
                    else if (k == "size" && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out pt) && pt >= 6 && pt <= 72) FontPt = pt;
                    else if (k == "bold") FontBold = v == "1";
                    else if (k == "italic") FontItalic = v == "1";
                    else if (k == "color") int.TryParse(v, out NoteColor);
                    else if (k == "w" && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out pt) && pt >= 220 && pt <= 4000) NoteW = pt;
                    else if (k == "h" && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out pt) && pt >= 140 && pt <= 4000) NoteH = pt;
                }
            }
            catch (IOException) { }                   // 讀不到就用預設字型
            catch (UnauthorizedAccessException) { }
        }

        public static void ChooseFont(Window owner)
        {
            SD.FontStyle st = (FontBold ? SD.FontStyle.Bold : 0) | (FontItalic ? SD.FontStyle.Italic : 0);
            using (SD.Font cur = new SD.Font(FontName, FontPt, st))
            using (WF.FontDialog d = new WF.FontDialog { Font = cur, ShowEffects = false, AllowVerticalFonts = false, FontMustExist = true, MinSize = 6, MaxSize = 72 })
            {
                try
                {
                    WF.DialogResult r = owner == null ? d.ShowDialog() : d.ShowDialog(new Owner { Handle = new WindowInteropHelper(owner).Handle });
                    if (r != WF.DialogResult.OK) return;
                    FontName = d.Font.Name; FontPt = d.Font.SizeInPoints; FontBold = d.Font.Bold; FontItalic = d.Font.Italic;
                }
                catch (ArgumentException) { Msg("這個字型不支援，請選其他字型。"); return; }   // 非 TrueType
            }
            foreach (NoteWindow n in Notes) n.ApplyFont();
            try { WriteSettings(); }
            catch (Exception ex) { Msg("字型已套用，但設定存檔失敗：" + ex.Message); }
        }

        static string SettingsText()
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            return "font=" + FontName + "\r\nsize=" + FontPt.ToString("0.##", inv) +
                "\r\nbold=" + (FontBold ? "1" : "0") + "\r\nitalic=" + (FontItalic ? "1" : "0") +
                "\r\nw=" + NoteW.ToString("0.##", inv) + "\r\nh=" + NoteH.ToString("0.##", inv) + "\r\ncolor=" + NoteColor.ToString(inv) + "\r\n";
        }

        static void WriteSettings()
        {
            File.WriteAllText(SettingsPath, SettingsText(), new UTF8Encoding(false));
            sizeDirty = false;
        }

        public static void RememberColor(int c) { NoteColor = c; sizeDirty = true; }
        public static void RememberSize(double w, double h) { NoteW = w; NoteH = h; sizeDirty = true; }

        // 隨便利貼自動儲存一起寫；失敗就留到下次儲存再試
        public static void SaveSize()
        {
            if (!sizeDirty) return;
            try { WriteSettings(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // ───────── 儲存位置：exe 旁「儲存位置.txt」（一行路徑，沒有或空白＝exe 旁 notes\） ─────────
        const string ConfigName = "儲存位置.txt", SubName = "便利貼";
        static string ConfigPath { get { return Path.Combine(ExeDir, ConfigName); } }
        static string DefaultDir { get { return Path.Combine(ExeDir, "notes"); } }
        static readonly List<string> made = new List<string>();   // 這次搬移／切換建立的東西，失敗時用來清掉
        static string madeRoot;

        static string ReadConfig()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return null;
                foreach (string l in File.ReadAllLines(ConfigPath, Encoding.UTF8))
                {
                    string t = l.Trim().Trim('"').Trim();
                    if (t.Length > 0) return t;
                }
                return null;
            }
            // 設定檔在但讀不到（例如被鎖住）：回傳說明文字，讓啟動時詢問，不可默默改用預設位置
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return "（暫時無法讀取 " + ConfigName + "）";
        }

        // 啟動時決定資料夾（不建立資料夾）。設定的位置找不到時詢問：回傳 false＝結束程式
        public static bool ChooseDataDir()
        {
            string env = Environment.GetEnvironmentVariable("STICKY_DATA");
            TestMode = !string.IsNullOrEmpty(env);
            if (TestMode) { DataDir = Path.GetFullPath(env); return true; }   // STICKY_DATA 優先，忽略設定檔
            DataDir = Path.GetFullPath(DefaultDir);
            string cfg = ReadConfig();
            if (cfg == null) return true;
            string want = null;
            try { want = Path.GetFullPath(Path.Combine(ExeDir, cfg)); } catch (Exception) { }
            if (want != null && SamePath(want, DataDir)) return true;
            if (want != null && Usable(want)) { DataDir = want; return true; }
            return MessageBox.Show("找不到儲存位置：\n" + cfg + "\n\n外接硬碟或雲端資料夾可能還沒連上。\n要不要這次先用預設位置？（設定檔不會變更）\n\n是＝這次先用預設位置　否＝結束",
                "便利貼", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        }

        static bool Usable(string p)
        {
            try
            {
                if (!Directory.Exists(p)) return false;
                foreach (string s in Directory.EnumerateFileSystemEntries(p)) break;
                return true;
            }
            catch (Exception) { return false; }
        }

        static string Norm(string p)
        {
            string f = Path.GetFullPath(p);
            return f.Length > 3 ? f.TrimEnd('\\', '/') : f;
        }
        static string WithSep(string p) { return p.EndsWith("\\") ? p : p + "\\"; }
        static bool SamePath(string a, string b) { return string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase); }
        static bool Inside(string parent, string child) { return Norm(child).StartsWith(WithSep(Norm(parent)), StringComparison.OrdinalIgnoreCase); }
        static bool LooksLikeStore(string p) { return File.Exists(Path.Combine(p, "settings.txt")); }
        static bool IsEmptyDir(string p) { return !Directory.EnumerateFileSystemEntries(p).Any(); }

        // 由使用者挑的資料夾決定最終位置（不含 UI）：非空且不像便利貼資料夾（沒有 settings.txt）就用其下的「便利貼」子資料夾
        internal static string ResolveTarget(string cur, string picked, out string err)
        {
            err = null;
            string p, dst;
            try
            {
                p = Norm(picked);
                dst = p;
                if (Directory.Exists(p) && !LooksLikeStore(p) && !IsEmptyDir(p))
                {
                    dst = Path.Combine(p, SubName);
                    bool taken = File.Exists(dst) || (Directory.Exists(dst) && !LooksLikeStore(dst) && !IsEmptyDir(dst));
                    if (taken) { err = "「" + p + "」已有其他檔案，其中的「" + SubName + "」也不是空的，無法當成儲存位置。\n請改選或新增一個空的資料夾。"; return null; }
                }
            }
            catch (Exception ex) { err = "無法使用這個資料夾：" + ex.Message; return null; }
            if (SamePath(dst, cur)) { err = "這就是目前的儲存位置。"; return null; }
            if (Inside(cur, dst)) { err = "新位置在目前位置之內，無法搬移。請選其他資料夾。"; return null; }
            if (Inside(dst, cur)) { err = "目前位置在新位置之內，無法搬移。請選其他資料夾。"; return null; }
            return dst;
        }

        // 先測試可寫入；測試用的暫時資料夾與檔案會清掉。成功回傳 null
        internal static string CheckWritable(string dst)
        {
            string root = MissingRoot(dst), t = null;
            try
            {
                Directory.CreateDirectory(dst);
                t = Path.Combine(dst, ".write-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(t, "x");
                File.Delete(t);
                if (root != null) Directory.Delete(root, true);
                return null;
            }
            catch (Exception ex)
            {
                if (t != null) ForceDelete(t);
                if (root != null) ForceDelete(root);
                return "無法寫入這個位置：" + ex.Message;
            }
        }

        // 路徑上第一個還不存在的資料夾（建立資料夾失敗或復原時，整段刪掉）
        static string MissingRoot(string dst)
        {
            string r = null, p = Norm(dst);
            while (!string.IsNullOrEmpty(p) && !Directory.Exists(p)) { r = p; p = Path.GetDirectoryName(p); }
            return r;
        }

        static void ForceDelete(string p)
        {
            try
            {
                if (File.Exists(p)) { File.SetAttributes(p, FileAttributes.Normal); File.Delete(p); }
                else if (Directory.Exists(p))
                {
                    foreach (string f in Directory.GetFiles(p, "*", System.IO.SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(p, true);
                }
            }
            catch (Exception) { }
        }

        static void PrepareDst(string dst)
        {
            made.Clear();
            madeRoot = MissingRoot(dst);
            Directory.CreateDirectory(dst);
        }

        // 清掉這次複製出去的東西
        internal static void UndoMove()
        {
            for (int i = made.Count - 1; i >= 0; i--) ForceDelete(made[i]);
            if (madeRoot != null) ForceDelete(madeRoot);
            made.Clear();
            madeRoot = null;
        }

        static void CopyTree(string s, string d, List<string[]> pairs)
        {
            Directory.CreateDirectory(d);
            foreach (string f in Directory.GetFiles(s))
            {
                string t = Path.Combine(d, Path.GetFileName(f));
                File.Copy(f, t, false);
                pairs.Add(new[] { f, t });
            }
            foreach (string sub in Directory.GetDirectories(s)) CopyTree(sub, Path.Combine(d, Path.GetFileName(sub)), pairs);
        }

        static string HashOf(string p)
        {
            using (FileStream fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (SHA256 sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(fs));
        }

        static bool SameFile(string a, string b)
        {
            return new FileInfo(a).Length == new FileInfo(b).Length && HashOf(a) == HashOf(b);
        }

        // 把 src 內的便利貼資料夾與 settings.txt「複製」到 dst 並逐檔比對（不含 UI、不刪舊資料）。
        // 同名資料夾加序號，絕不覆蓋 dst 內任何東西；dst 已有 settings.txt 就保留對方的。
        // 成功回傳 null；失敗會清掉這次複製出去的東西並回傳訊息。成功後若後續步驟失敗，呼叫 UndoMove() 復原。
        internal static string MoveData(string src, string dst)
        {
            made.Clear();
            madeRoot = null;
            try
            {
                src = Norm(src);
                dst = Norm(dst);
                if (!Directory.Exists(src)) return "找不到目前的資料夾：" + src;
                if (SamePath(src, dst) || Inside(src, dst) || Inside(dst, src)) return "新舊位置不可相同或互相包含。";
                PrepareDst(dst);
                List<string[]> pairs = new List<string[]>();
                string[] dirs = Directory.GetDirectories(src);
                Array.Sort(dirs, StringComparer.Ordinal);
                foreach (string d in dirs)
                {
                    string name = Path.GetFileName(d), target = Path.Combine(dst, name);
                    for (int i = 2; Directory.Exists(target) || File.Exists(target); i++)
                        target = Path.Combine(dst, name + "-" + i.ToString(CultureInfo.InvariantCulture));
                    made.Add(target);
                    CopyTree(d, target, pairs);
                }
                string ss = Path.Combine(src, "settings.txt"), ds = Path.Combine(dst, "settings.txt");
                if (File.Exists(ss) && !File.Exists(ds))
                {
                    made.Add(ds);
                    File.Copy(ss, ds, false);
                    pairs.Add(new[] { ss, ds });
                }
                foreach (string[] pr in pairs)
                    if (!SameFile(pr[0], pr[1])) throw new IOException("複製後比對不一致：" + Path.GetFileName(pr[0]));
                return null;
            }
            catch (Exception ex)
            {
                UndoMove();
                return "搬移失敗：" + ex.Message;
            }
        }

        // 只移走已複製過去的東西（各便利貼資料夾與 settings.txt）；使用者自己放在裡面的其他檔案留著
        static bool RecycleOld(string src)
        {
            try
            {
                foreach (string d in Directory.GetDirectories(src)) FileSystem.DeleteDirectory(d, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                string ss = Path.Combine(src, "settings.txt");
                if (File.Exists(ss)) FileSystem.DeleteFile(ss, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                if (Directory.GetDirectories(src).Length > 0) return false;
            }
            catch (Exception) { return false; }
            try { if (IsEmptyDir(src)) Directory.Delete(src); } catch (Exception) { }   // 空資料夾刪不掉無妨
            return true;
        }

        static MessageBoxResult Ask(Window owner, string text, MessageBoxButton b)
        {
            return owner != null && owner.IsVisible ? MessageBox.Show(owner, text, "便利貼", b, MessageBoxImage.Question)
                                                    : MessageBox.Show(text, "便利貼", b, MessageBoxImage.Question);
        }

        public static void ChangeLocation(Window owner)
        {
            if (TestMode) { Msg("目前由環境變數 STICKY_DATA 指定資料夾，無法變更儲存位置。"); return; }
            string picked;
            using (WF.FolderBrowserDialog d = new WF.FolderBrowserDialog { ShowNewFolderButton = true, SelectedPath = DataDir,
                Description = "目前的儲存位置：" + DataDir + "　請選擇新的資料夾（可新增資料夾）。" })
            {
                WF.DialogResult r = owner == null || !owner.IsVisible ? d.ShowDialog() : d.ShowDialog(new Owner { Handle = new WindowInteropHelper(owner).Handle });
                if (r != WF.DialogResult.OK) return;
                picked = d.SelectedPath;
            }
            string err, dst = ResolveTarget(DataDir, picked, out err);
            if (dst == null) { Msg(err); return; }
            err = CheckWritable(dst);
            if (err != null) { Msg(err); return; }
            MessageBoxResult a = Ask(owner, "新的儲存位置：\n" + dst + "\n\n是＝把現有便利貼（含圖片、檔案）搬過去\n否＝只切換位置，現有的留在原處\n取消＝不變更",
                MessageBoxButton.YesNoCancel);
            if (a == MessageBoxResult.Yes || a == MessageBoxResult.No) SwitchTo(dst, a == MessageBoxResult.Yes);
        }

        // 切換儲存位置並重新啟動。move＝先把現有便利貼複製過去；失敗回傳 false，設定不變、繼續用舊位置
        internal static bool SwitchTo(string dst, bool move)
        {
            string cur = DataDir;
            foreach (NoteWindow n in Notes.ToArray()) if (!n.CloseEditors(true)) return false;   // 編輯視窗選「取消」就中止
            if (!SaveAll()) { Msg("有便利貼暫時存不進去（檔案可能被鎖住），位置沒有變更。請稍後再試。"); return false; }
            SaveBlocked = true;   // 搬移期間不讓自動儲存寫回舊資料夾
            bool ok = false;
            try
            {
                if (move)
                {
                    string err = MoveData(cur, dst);
                    if (err != null) { Msg(err + "\n位置沒有變更，現有便利貼維持原狀。"); return false; }
                }
                else PrepareDst(dst);
                string sp = Path.Combine(dst, "settings.txt");
                if (!File.Exists(sp)) { made.Add(sp); File.WriteAllText(sp, SettingsText(), new UTF8Encoding(false)); }
                File.WriteAllText(ConfigPath, dst + "\r\n", new UTF8Encoding(false));
                ok = true;
            }
            catch (Exception ex)
            {
                UndoMove();
                Msg("切換失敗：" + ex.Message + "\n位置沒有變更。");
                return false;
            }
            finally { if (!ok) SaveBlocked = false; }
            made.Clear();
            madeRoot = null;
            if (move && !RecycleOld(cur)) Msg("便利貼已搬到新位置。舊位置的資料夾無法移到資源回收筒，仍留在：\n" + cur + "\n確認新位置沒問題後，可自行刪除。");
            Restart();
            return true;
        }

        // 先釋放快捷鍵、系統匣圖示與 mutex，再啟動新的自己（帶本行程 ID，讓新行程等舊的結束），然後結束
        static void Restart()
        {
            Exiting = true;
            Cleanup();
            if (InstanceMutex != null)
            {
                try { InstanceMutex.ReleaseMutex(); } catch (ApplicationException) { }
                InstanceMutex.Close();
                InstanceMutex = null;
            }
            try { Process.Start(new ProcessStartInfo(ExePath, "--wait " + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture)) { UseShellExecute = false }); }
            catch (Exception ex) { Msg("無法自動重新啟動，請手動重新開啟便利貼：" + ex.Message); }
            Application.Current.Shutdown();
        }

        public static bool GetAutoStart()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("StickyNote") != null;
        }
        public static void OpenDataFolder() { Process.Start("explorer.exe", "\"" + DataDir + "\""); }
        public static void SetAutoStart(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue("StickyNote", "\"" + ExePath + "\"");
                    else k.DeleteValue("StickyNote", false);
                }
            }
            catch (Exception ex) { Msg("無法變更開機啟動設定：" + ex.Message); }
        }

        static void BuildTray()
        {
            tray = new WF.NotifyIcon { Icon = SD.Icon.ExtractAssociatedIcon(ExePath), Text = "便利貼", Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == WF.MouseButtons.Left) ShowAll(); };
            WF.ContextMenuStrip menu = new WF.ContextMenuStrip();
            menu.Items.Add("新便利貼", null, (s, e) => NewNote(null));
            menu.Items.Add("顯示全部", null, (s, e) => ShowAll());
            menu.Items.Add("全部收起", null, (s, e) => HideAll());
            menu.Items.Add("所有便利貼…", null, (s, e) => NoteList.ShowList());
            listItem = new WF.ToolStripMenuItem("便利貼清單");
            menu.Items.Add(listItem);
            autoItem = new WF.ToolStripMenuItem("開機時自動啟動") { CheckOnClick = true };
            autoItem.Click += (s, e) => SetAutoStart(autoItem.Checked);
            menu.Items.Add(autoItem);
            menu.Items.Add("字型…", null, (s, e) => ChooseFont(Notes.FirstOrDefault(n => n.IsVisible)));
            menu.Items.Add("儲存位置…", null, (s, e) => ChangeLocation(Notes.FirstOrDefault(n => n.IsVisible))).Enabled = !TestMode;
            menu.Items.Add("開啟資料夾", null, (s, e) => OpenDataFolder());
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add("結束", null, (s, e) => Quit());
            menu.Opening += (s, e) =>
            {
                autoItem.Checked = GetAutoStart();
                listItem.DropDownItems.Clear();
                foreach (NoteWindow n in Notes.ToArray())
                {
                    NoteWindow note = n;
                    listItem.DropDownItems.Add(note.Summary().Replace("&", "&&"), null, (s2, e2) => note.Reveal());
                }
                listItem.Enabled = listItem.DropDownItems.Count > 0;
            };
            tray.ContextMenuStrip = menu;
        }

        // 全域快捷鍵 Ctrl+Alt+N；測試實例不註冊，失敗只在匣圖示提示一次
        static void RegisterHotkey()
        {
            if (TestMode) return;
            HwndSourceParameters p = new HwndSourceParameters("StickyNoteHotkey");
            p.ParentWindow = new IntPtr(-3);   // HWND_MESSAGE：僅收訊息的視窗
            hotSrc = new HwndSource(p);
            hotSrc.AddHook(delegate(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
            {
                if (msg == 0x0312 && w.ToInt32() == 1) { NewNote(null); handled = true; }
                return IntPtr.Zero;
            });
            if (!RegisterHotKey(hotSrc.Handle, 1, 0x4003, 0x4E))
                tray.ShowBalloonTip(4000, "便利貼", "快捷鍵 Ctrl+Alt+N 已被其他程式使用，無法註冊。", WF.ToolTipIcon.Warning);
        }
    }

    // 讓檔案總管的半透明拖曳影像在便利貼上方也看得到（Windows 內建元件）
    [ComImport, Guid("4657278B-411B-11D2-839A-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDropTargetHelper
    {
        void DragEnter(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data, ref DragPt pt, int effect);
        void DragLeave();
        void DragOver(ref DragPt pt, int effect);
        void Drop([MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data, ref DragPt pt, int effect);
        void Show(bool show);
    }
    struct DragPt { public int X, Y; }

    class NoteWindow : Window
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        // 五種紙色：內容區、頂列（略深）
        static readonly string[][] Palette = {
            new[] { "#FFF6C8", "#F0E08E" }, new[] { "#FFE0E6", "#F4C3CF" }, new[] { "#DDF2D5", "#BFE0B3" },
            new[] { "#D8EAFB", "#B8D4F0" }, new[] { "#F4F4F0", "#DADAD3" } };
        static readonly string[] ImgExt = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" };
        static readonly FontFamily Icons = new FontFamily("Segoe MDL2 Assets");
        static readonly Brush Dark = B("#333333"), Gray = B("#777777"), Red = B("#C0392B"), Hover = B("#28000000"), RowBg = B("#18000000");
        static readonly ControlTemplate BtnTemplate = MakeTemplate();
        const long MaxCopy = 50L * 1024 * 1024;
        public static NoteWindow DragSource;   // 拖出中的來源，避免拖回同一則重複加入

        readonly string dir;
        readonly List<Att> atts = new List<Att>();
        readonly List<Button> buttons = new List<Button>();
        readonly Dictionary<Att, ImageEditor> editors = new Dictionary<Att, ImageEditor>();
        readonly DispatcherTimer saveTimer = new DispatcherTimer();
        int color;
        bool pin, dirty, deleted, loading = true, realClose;
        public bool Hidden;
        Point? dragOrigin;
        TextBox tb;                  // 最上面的文字框；每個附件下面另有一個（Att.Box）
        TextBox focusedBox, lastBox; // 目前有焦點的文字框／最後有焦點過的文字框（插入附件的位置）
        TextBlock hint, pinIcon;
        ScrollViewer scroll;
        StackPanel stack, attPanel;
        Grid titleBar;
        Button pinBtn;
        string noteName = "";        // 使用者取的名稱；空白＝自動用第一行文字
        TextBlock nameText;
        TextBox nameBox;
        Border dropLine;             // 拖曳時的插入線
        Att dragAtt;                 // 正在拖曳的自家附件（同一則內放開＝移動位置）
        IDropTargetHelper ghost;     // 非 null＝正在顯示拖曳影像
        readonly DispatcherTimer dragEnd = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };

        // 附件在 note.txt 裡的標記行：⟦附件：檔名⟧，其後接該附件下方的文字
        const string MkHead = "\u27E6附件\uFF1A", MkTail = "\u27E7";   // ⟦附件：檔名⟧

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

        string FilesDir { get { return Path.Combine(dir, "files"); } }
        string OrigDir { get { return Path.Combine(dir, "originals"); } }
        string PathOf(Att a) { return a.IsLink ? a.Name : Path.Combine(FilesDir, a.Name); }
        // 只要有附件，或任何一個文字框有字（附件下方的文字也算），就不是空白
        bool IsBlank()
        {
            if (atts.Count > 0 || noteName.Length > 0) return false;
            return string.IsNullOrWhiteSpace(tb.Text);
        }

        // 換行統一用 \n 處理；TextBox 裡一律用 \r\n
        static string Nl(string s) { return s.Replace("\r\n", "\n").Replace('\r', '\n'); }
        static string ToBox(string s) { return s.Replace("\n", "\r\n"); }
        static int RawIdx(string norm, int i) { int c = 0; for (int k = 0; k < i && k < norm.Length; k++) if (norm[k] == '\n') c++; return i + c; }

        static SolidColorBrush B(string hex)
        {
            SolidColorBrush b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        static ControlTemplate MakeTemplate()
        {
            FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border), "bd");
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            ControlTemplate t = new ControlTemplate(typeof(Button));
            t.VisualTree = bd;
            Trigger tr = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            tr.Setters.Add(new Setter(Border.BackgroundProperty, Hover, "bd"));
            t.Triggers.Add(tr);
            return t;
        }

        // 建立新便利貼（existing 為 null）或載入既有資料夾
        public NoteWindow(string existing)
        {
            dir = existing ?? NewDir();
            Left = 120 + (Hub.Notes.Count % 8) * 30;
            Top = 100 + (Hub.Notes.Count % 8) * 30;
            BuildUi();
            if (existing != null) { Load(); Hub.KeepVisible(this); }
            else color = Math.Max(0, Math.Min(Hub.NoteColor, Palette.Length - 1));
            Refresh(false);
            ApplyFont();
            ApplyColor();
            UpdatePin();
            UpdateTitle();
            loading = false;
            saveTimer.Tick += delegate { Save(); };
        }

        static string NewDir()
        {
            string p;
            do { p = Path.Combine(Hub.DataDir, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")); if (Directory.Exists(p)) Thread.Sleep(2); }
            while (Directory.Exists(p));
            return p;
        }

        // ───────── 介面 ─────────
        Button MakeBtn(string glyph, string tip, RoutedEventHandler click)
        {
            Button b = new Button { Content = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 13, Foreground = Dark },
                ToolTip = tip, Focusable = false, Width = 30, Height = 30, Template = BtnTemplate, Background = Brushes.Transparent };
            b.Click += click;
            buttons.Add(b);
            return b;
        }

        void BuildUi()
        {
            Title = "便利貼"; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.CanResize; ShowInTaskbar = true;
            MinWidth = 250; MinHeight = 140; Width = Hub.NoteW; Height = Hub.NoteH; AllowDrop = true; UseLayoutRounding = true;
            WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(0, 0, 0, 1), UseAeroCaptionButtons = false });

            titleBar = new Grid { Height = 30 };
            titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleBar.ColumnDefinitions.Add(new ColumnDefinition());
            titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleBar.Children.Add(MakeBtn("\uE710", "新便利貼", delegate { Hub.NewNote(this); }));
            StackPanel left = new StackPanel { Orientation = Orientation.Horizontal };
            Button addBtn = (Button)titleBar.Children[0];
            titleBar.Children.Clear();
            left.Children.Add(addBtn);
            left.Children.Add(MakeBtn("\uE8FD", "所有便利貼", delegate { NoteList.ShowList(); }));
            titleBar.Children.Add(left);
            nameText = new TextBlock { FontFamily = new FontFamily("Microsoft JhengHei UI"), FontSize = 14, Foreground = Dark, Margin = new Thickness(6, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = "雙擊可以命名" };
            nameBox = new TextBox { FontFamily = nameText.FontFamily, FontSize = 14, Margin = new Thickness(4, 3, 4, 3), MaxLength = 60,
                VerticalContentAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
            nameBox.LostKeyboardFocus += delegate { EndRename(true); };
            nameBox.PreviewKeyDown += (s, e) =>
            {
                if (e.Key != Key.Enter && e.Key != Key.Escape) return;
                e.Handled = true;
                EndRename(e.Key == Key.Enter);
                FocusText();
            };
            Grid.SetColumn(nameText, 1); Grid.SetColumn(nameBox, 1);
            titleBar.Children.Add(nameText); titleBar.Children.Add(nameBox);
            StackPanel right = new StackPanel { Orientation = Orientation.Horizontal };
            Grid.SetColumn(right, 2);
            right.Children.Add(MakeBtn("\uE723", "加入檔案", OnAddFile));
            Button setBtn = null;
            setBtn = MakeBtn("\uE713", "設定", delegate { ShowSettingsMenu(setBtn); });
            right.Children.Add(setBtn);
            right.Children.Add(MakeBtn("\uE790", "換顏色", delegate { color = (color + 1) % Palette.Length; Hub.RememberColor(color); ApplyColor(); MarkDirty(); }));
            pinBtn = MakeBtn("\uE718", "置頂", delegate { pin = !pin; UpdatePin(); MarkDirty(); });
            pinIcon = (TextBlock)pinBtn.Content;
            right.Children.Add(pinBtn);
            right.Children.Add(MakeBtn("\uE74D", "刪除", delegate { Delete(); }));
            right.Children.Add(MakeBtn("\uE711", "收起", delegate { Collapse(); }));
            titleBar.Children.Add(right);
            titleBar.MouseLeftButtonDown += (s, e) =>
            {
                if (nameBox.IsMouseOver) return;
                if (e.ClickCount == 2) { BeginRename(); e.Handled = true; return; }
                try { DragMove(); } catch (InvalidOperationException) { }
            };

            tb = NewBox(null);
            hint = new TextBlock { Text = "寫點什麼，或貼上圖片、拖入檔案…", Foreground = B("#70000000"), IsHitTestVisible = false,
                Margin = new Thickness(12, 10, 10, 0), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top };
            Grid textGrid = new Grid();
            textGrid.Children.Add(tb);
            textGrid.Children.Add(hint);
            attPanel = new StackPanel();   // 依序放：附件、該附件下方的文字框
            stack = new StackPanel();
            stack.Children.Add(textGrid);
            stack.Children.Add(attPanel);
            scroll = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Background = Brushes.Transparent };
            scroll.Resources[SystemParameters.VerticalScrollBarWidthKey] = 8.0;   // 細捲軸
            Grid.SetRow(scroll, 1);
            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.Children.Add(titleBar);
            root.Children.Add(scroll);
            dropLine = new Border { Height = 3, Background = B("#2F7DE1"), CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
            Grid.SetRow(dropLine, 1);
            root.Children.Add(dropLine);
            Content = root;

            // 點內容區下方的空白處：聚焦到最後一個文字框的結尾
            scroll.MouseLeftButtonDown += delegate
            {
                if (stack.IsMouseOver) return;
                TextBox last = BoxAt(atts.Count - 1);
                FocusBox(last, last.Text.Length, 0);
            };
            LocationChanged += delegate { if (!loading) MarkDirty(); };
            SizeChanged += delegate { if (!loading && IsVisible && WindowState == WindowState.Normal) { Hub.RememberSize(ActualWidth, ActualHeight); MarkDirty(); } };
            MouseEnter += delegate { UpdateFade(); };
            MouseLeave += delegate { UpdateFade(); };
            PreviewDragEnter += OnDragOver;
            PreviewDragOver += OnDragOver;
            PreviewDrop += OnDrop;
            // 在子元素之間移動也會觸發 DragLeave，稍等一下沒有再收到 DragOver 才算真的離開
            PreviewDragLeave += delegate { dragEnd.Stop(); dragEnd.Start(); };
            dragEnd.Tick += delegate { EndDragUi(); };
            CommandManager.AddPreviewCanExecuteHandler(this, OnPasteCan);
            CommandManager.AddPreviewExecutedHandler(this, OnPasteRun);
        }

        // 只套在內容區，頂列圖示不受影響
        public void ApplyFont()
        {
            scroll.FontFamily = new FontFamily(Hub.FontName);
            scroll.FontSize = Hub.FontPt * 96.0 / 72.0;
            scroll.FontWeight = Hub.FontBold ? FontWeights.Bold : FontWeights.Normal;
            scroll.FontStyle = Hub.FontItalic ? FontStyles.Italic : FontStyles.Normal;
        }

        void ApplyColor()
        {
            Background = B(Palette[color][0]);
            titleBar.Background = B(Palette[color][1]);
        }

        void UpdatePin()
        {
            Topmost = pin;
            pinIcon.Text = pin ? "\uE842" : "\uE718";
            pinIcon.Foreground = pin ? Red : Dark;
            pinBtn.Background = pin ? Hover : Brushes.Transparent;
            pinBtn.ToolTip = pin ? "取消置頂" : "置頂";
            UpdateFade();
        }

        // 滑鼠不在視窗上時按鈕淡化（置頂中的圖釘保持清楚）
        void UpdateFade()
        {
            foreach (Button b in buttons) b.Opacity = (IsMouseOver || (b == pinBtn && pin)) ? 1.0 : 0.35;
        }

        // 設定選單：字型、儲存位置、開啟資料夾、開機啟動
        void ShowSettingsMenu(Button anchor)
        {
            ContextMenu m = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            m.Items.Add(MenuItemOf("字型…", () => Hub.ChooseFont(this)));
            MenuItem loc = MenuItemOf("儲存位置…", () => Hub.ChangeLocation(this));
            loc.IsEnabled = !Hub.TestMode;   // STICKY_DATA 指定時不可變更
            m.Items.Add(loc);
            m.Items.Add(MenuItemOf("開啟資料夾", () => Hub.OpenDataFolder()));
            MenuItem auto = new MenuItem { Header = "開機時自動啟動", IsCheckable = true, IsChecked = Hub.GetAutoStart() };
            auto.Click += (s, e) => Hub.SetAutoStart(auto.IsChecked);
            m.Items.Add(auto);
            m.IsOpen = true;
        }

        // ───────── 文字框：最上面一個（tb），每個附件下面各一個（Att.Box） ─────────
        TextBox NewBox(Att owner)
        {
            TextBox b = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Foreground = B("#2B2B2B"), VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Cursor = Cursors.IBeam, Tag = owner };
            if (owner != null) b.Text = ToBox(owner.After);
            b.TextChanged += delegate
            {
                Att a = b.Tag as Att;
                if (a != null) a.After = Nl(b.Text);
                UpdateHint();
                SizeBox(b);
                if (!loading) MarkDirty();
                KeepCaret(b);
            };
            b.SelectionChanged += delegate { KeepCaret(b); };
            b.GotFocus += delegate { focusedBox = b; lastBox = b; SizeBox(b); };
            b.LostFocus += delegate { if (focusedBox == b) focusedBox = null; SizeBox(b); };
            // TextBox 內部 ScrollViewer 會吃掉滾輪，改為捲動外層
            b.PreviewMouseWheel += delegate(object s, MouseWheelEventArgs e) { scroll.ScrollToVerticalOffset(scroll.VerticalOffset - e.Delta / 2.0); e.Handled = true; };
            b.PreviewKeyDown += OnBoxKey;
            return b;
        }

        // 文字框代號：-1＝最上面，k＝第 k 個附件下方，-2＝不屬於目前的清單
        int BoxIndex(TextBox b)
        {
            if (b == null) return -2;
            if (b == tb) return -1;
            Att a = b.Tag as Att;
            if (a == null || a.Box != b) return -2;
            int k = atts.IndexOf(a);
            return k < 0 ? -2 : k;
        }
        TextBox BoxAt(int i) { return i < 0 ? tb : atts[i].Box; }

        void UpdateHint()
        {
            hint.Visibility = atts.Count == 0 && tb.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // 附件之間空的、沒焦點的文字框縮成約 10px 細縫；最後一個永遠至少一行高；整則沒附件時最上面維持 60px
        void SizeBox(TextBox b)
        {
            Att a = b.Tag as Att;
            if (BoxIndex(b) == -2) return;
            bool top = a == null, last = top ? atts.Count == 0 : atts[atts.Count - 1] == a;
            bool empty = b.Text.Length == 0;
            if (empty && b != focusedBox && !last) { b.MinHeight = 0; b.Height = 10; b.Padding = new Thickness(10, 0, 10, 0); }
            else
            {
                b.Height = double.NaN;
                b.MinHeight = last ? (top ? 60 : 32) : (empty ? 28 : 0);
                b.Padding = top ? new Thickness(10, 8, 10, 4) : new Thickness(10, 3, 10, 3);
            }
        }

        void SizeAll()
        {
            SizeBox(tb);
            foreach (Att a in atts) if (a.Box != null) SizeBox(a.Box);
        }

        // 把焦點與選取範圍（TextBox 原始索引）放到指定文字框；視窗沒啟用時只設邏輯焦點，不搶其他視窗的鍵盤焦點
        void FocusBox(TextBox b, int start, int len)
        {
            focusedBox = b; lastBox = b;
            SizeBox(b);
            if (IsActive) b.Focus(); else FocusManager.SetFocusedElement(this, b);
            int s = Math.Max(0, Math.Min(start, b.Text.Length));
            b.Select(s, Math.Max(0, Math.Min(len, b.Text.Length - s)));
        }

        // 方向鍵跨文字框：最後一行按 ↓ 到下一框開頭、第一行按 ↑ 到上一框結尾；附件下方框開頭按 Backspace 只移焦點，不刪附件
        void OnBoxKey(object s, KeyEventArgs e)
        {
            TextBox b = (TextBox)s;
            int i = BoxIndex(b);
            if (i == -2 || Keyboard.Modifiers != ModifierKeys.None) return;
            if (e.Key == Key.Down || e.Key == Key.Up)
            {
                int line = b.GetLineIndexFromCharacterIndex(b.CaretIndex), n = b.LineCount;
                if (line < 0 || n <= 0) return;
                if (e.Key == Key.Down && line == n - 1 && i + 1 < atts.Count)
                {
                    TextBox t = BoxAt(i + 1);
                    FocusBox(t, 0, 0);
                    e.Handled = true;
                }
                else if (e.Key == Key.Up && line == 0 && i >= 0)
                {
                    TextBox t = BoxAt(i - 1);
                    FocusBox(t, t.Text.Length, 0);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Back && i >= 0 && b.CaretIndex == 0 && b.SelectionLength == 0)
            {
                TextBox t = BoxAt(i - 1);
                FocusBox(t, t.Text.Length, 0);
                e.Handled = true;
            }
        }

        // 讓游標保持在可視範圍內（TextBox 自動增高，由外層 ScrollViewer 捲動）
        void KeepCaret(TextBox box)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (loading || !IsVisible || !box.IsKeyboardFocused) return;
                try
                {
                    Rect r = box.GetRectFromCharacterIndex(box.CaretIndex);
                    if (r.IsEmpty) return;
                    Point p = box.TranslatePoint(new Point(0, r.Top), scroll);
                    double h = r.Height + 6;
                    if (p.Y < 0) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + p.Y - 3);
                    else if (p.Y + h > scroll.ViewportHeight) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + p.Y + h - scroll.ViewportHeight);
                }
                catch (InvalidOperationException) { }
            }), DispatcherPriority.Background);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            int round = 2;   // Win11 圓角（DWMWCP_ROUND）；舊系統呼叫失敗無妨
            try { DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, 4); } catch (Exception) { }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!realClose && !Hub.Exiting) { e.Cancel = true; Collapse(); return; }   // Alt+F4 視為收起
            base.OnClosing(e);
        }

        public void FocusText() { tb.Focus(); Keyboard.Focus(tb); }
        public void BringFront()
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Topmost = true; Topmost = pin;
            Activate();
        }
        public void Reveal() { if (Hidden) { Hidden = false; MarkDirty(); } BringFront(); }

        // 工作列與 Alt+Tab 顯示的名稱：首行文字或附件名
        void UpdateTitle()
        {
            Title = IsBlank() ? "便利貼" : Summary();
            nameText.Text = noteName.Length > 0 ? noteName : "未命名";
            nameText.Opacity = noteName.Length > 0 ? 1 : 0.4;
        }

        // ───────── 命名 ─────────
        internal void BeginRename()
        {
            nameBox.Text = noteName;
            nameText.Visibility = Visibility.Collapsed;
            nameBox.Visibility = Visibility.Visible;
            UpdateLayout();
            nameBox.Focus();
            nameBox.SelectAll();
        }

        internal void EndRename(bool apply)
        {
            if (nameBox.Visibility != Visibility.Visible) return;
            nameBox.Visibility = Visibility.Collapsed;
            nameText.Visibility = Visibility.Visible;
            string t = Nl(nameBox.Text).Replace('\n', ' ').Trim();
            if (apply && t != noteName) { noteName = t; MarkDirty(); }
        }

        // 清單用：內容預覽（名稱就是第一行時不重複顯示，改列附件數）與建立時間
        internal string Preview()
        {
            string t = noteName.Length > 0 ? FirstLine(tb.Text) : null;
            for (int i = 0; noteName.Length > 0 && t == null && i < atts.Count; i++) t = FirstLine(atts[i].After);
            string files = atts.Count > 0 ? atts.Count.ToString(Inv) + " 個附件" : "";
            return t == null ? files : files.Length > 0 ? t + "　" + files : t;
        }

        internal string Created()
        {
            DateTime d;
            string n = Path.GetFileName(dir);
            return n.Length >= 15 && DateTime.TryParseExact(n.Substring(0, 15), "yyyyMMdd-HHmmss", Inv, DateTimeStyles.None, out d) ? d.ToString("yyyy/MM/dd HH:mm", Inv) : "";
        }

        static string FirstLine(string s)
        {
            foreach (string line in s.Split('\n'))
            {
                string t = line.Trim();
                if (t.Length > 0) return t;
            }
            return null;
        }

        // 依序看最上面與各附件下方的文字，第一行有字的就用；都沒有字才用附件名
        public string Summary()
        {
            if (noteName.Length > 0) return noteName;
            string t = FirstLine(tb.Text);
            for (int i = 0; t == null && i < atts.Count; i++) t = FirstLine(atts[i].After);
            if (t != null) return t.Length > 20 ? t.Substring(0, 20) + "…" : t;
            if (atts.Count > 0) return atts[0].IsLink ? Path.GetFileName(atts[0].Name.TrimEnd('\\')) : atts[0].Name;
            return "（空白）";
        }

        // ───────── 儲存／載入 ─────────
        public void MarkDirty()
        {
            if (deleted) return;
            dirty = true;
            UpdateTitle();
            saveTimer.Stop();
            saveTimer.Interval = TimeSpan.FromSeconds(0.6);
            saveTimer.Start();
        }

        // 回傳 false 表示被鎖住而失敗：保留 dirty，5 秒後再試
        public bool Save()
        {
            saveTimer.Stop();
            if (deleted || !dirty) return true;
            if (Hub.SaveBlocked)   // 搬移儲存位置期間先不寫，之後由計時器再試
            {
                saveTimer.Interval = TimeSpan.FromSeconds(1);
                saveTimer.Start();
                return false;
            }
            try
            {
                Directory.CreateDirectory(dir);
                WriteAtomic(Path.Combine(dir, "note.txt"), BuildNote());
                WriteAtomic(Path.Combine(dir, "meta.txt"), BuildMeta());
                dirty = false;
                Hub.SaveSize();
                NoteList.Changed();
                return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            saveTimer.Interval = TimeSpan.FromSeconds(5);
            saveTimer.Start();
            return false;
        }

        static void WriteAtomic(string path, string content)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        // note.txt：最上面的文字，之後每個附件依序一行「⟦附件：檔名⟧」再接它下方的文字。
        // 換行統一寫成 CRLF；使用者自己打出的標記樣子的行，前面補一個零寬空白（載入時拿掉）。
        static string MarkerOf(Att a)
        {
            string n = a.IsLink ? Path.GetFileName(a.Name.TrimEnd('\\')) : a.Name;
            if (n.Length == 0) n = a.Name;
            return MkHead + n.Replace('\r', ' ').Replace('\n', ' ') + MkTail;
        }

        static bool MarkerLike(string line)
        {
            int i = 0;
            while (i < line.Length && line[i] == '\u200B') i++;
            return line.Length - i >= MkHead.Length + MkTail.Length && string.CompareOrdinal(line, i, MkHead, 0, MkHead.Length) == 0
                && line.EndsWith(MkTail, StringComparison.Ordinal);
        }

        static string Escape(string s)
        {
            string[] ls = s.Split('\n');
            for (int i = 0; i < ls.Length; i++) if (MarkerLike(ls[i])) ls[i] = "\u200B" + ls[i];
            return string.Join("\n", ls);
        }

        string BuildNote()
        {
            StringBuilder sb = new StringBuilder(Escape(Nl(tb.Text)));
            foreach (Att a in atts) sb.Append('\n').Append(MarkerOf(a)).Append('\n').Append(Escape(Nl(a.After)));
            return sb.ToString().Replace("\n", "\r\n");
        }

        // 以 meta 的附件順序逐一比對標記：整行等於「下一個尚未比對到的附件」的標記才算，其他一律當一般文字保留
        void ParseNote(string raw)
        {
            string[] lines = Nl(raw).Split('\n');
            List<string> cur = new List<string>();
            int seg = 0;   // 0＝最上面，k＝第 k-1 個附件下方
            Action flush = delegate
            {
                string text = string.Join("\n", cur.ToArray());
                if (seg == 0) tb.Text = ToBox(text); else atts[seg - 1].After = text;
                cur.Clear();
            };
            foreach (string line in lines)
            {
                if (seg < atts.Count && line == MarkerOf(atts[seg])) { flush(); seg++; }
                else cur.Add(line.Length > 0 && line[0] == '\u200B' && MarkerLike(line) ? line.Substring(1) : line);
            }
            flush();
        }

        string BuildMeta()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("x=" + Left.ToString("0.##", Inv));
            sb.AppendLine("y=" + Top.ToString("0.##", Inv));
            sb.AppendLine("w=" + Width.ToString("0.##", Inv));
            sb.AppendLine("h=" + Height.ToString("0.##", Inv));
            sb.AppendLine("color=" + color.ToString(Inv));
            if (noteName.Length > 0) sb.AppendLine("name=" + noteName);
            sb.AppendLine("pin=" + (pin ? "1" : "0"));
            sb.AppendLine("hidden=" + (Hidden ? "1" : "0"));
            foreach (Att a in atts) sb.AppendLine(a.IsLink ? "link=" + a.Name : "file=" + a.Name + (a.Orig != null ? "|" + a.Orig : ""));
            return sb.ToString();
        }

        void Load()
        {
            string note = Path.Combine(dir, "note.txt"), meta = Path.Combine(dir, "meta.txt");
            if (!File.Exists(note) && !File.Exists(meta) && !Directory.Exists(FilesDir)) throw new InvalidDataException();
            string noteRaw = File.Exists(note) ? File.ReadAllText(note, Encoding.UTF8) : null;
            if (File.Exists(meta))
                foreach (string line in File.ReadAllLines(meta, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1);
                    double d;
                    bool num = double.TryParse(v, NumberStyles.Float, Inv, out d) && !double.IsNaN(d) && !double.IsInfinity(d);
                    switch (k)
                    {
                        case "x": if (num) Left = d; break;
                        case "y": if (num) Top = d; break;
                        case "w": if (num) Width = Math.Max(MinWidth, d); break;
                        case "h": if (num) Height = Math.Max(MinHeight, d); break;
                        case "color": if (num) color = Math.Abs((int)d) % Palette.Length; break;
                        case "name": noteName = v.Trim(); break;
                        case "pin": pin = v.Trim() == "1"; break;
                        case "hidden": Hidden = v.Trim() == "1"; break;
                        case "file":   // 檔名|原圖檔名（| 不會出現在檔名中；舊格式只有檔名）
                            string[] pr = v.Split('|');
                            if (pr[0].Length > 0) atts.Add(new Att { Name = pr[0], Orig = pr.Length > 1 && pr[1].Length > 0 ? pr[1] : null });
                            break;
                        case "link": if (v.Length > 0) atts.Add(new Att { IsLink = true, Name = v }); break;
                    }
                }
            if (Directory.Exists(FilesDir))   // files\ 內有、meta 沒列的檔案也補上
                foreach (string f in Directory.GetFiles(FilesDir))
                {
                    string n = Path.GetFileName(f);
                    if (!n.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !atts.Any(a => !a.IsLink && string.Equals(a.Name, n, StringComparison.OrdinalIgnoreCase)))
                        atts.Add(new Att { Name = n });
                }
            if (noteRaw != null) ParseNote(noteRaw);   // 舊版沒有標記：文字全部落在最上面
        }

        // ───────── 收起／刪除 ─────────
        public void Collapse()
        {
            EndRename(true);
            if (IsBlank()) { Discard(false); return; }   // 完全空白：直接刪掉資料夾
            Hidden = true;
            dirty = true;
            Save();
            Hide();
        }

        void Delete()
        {
            if (!IsBlank() && MessageBox.Show(this, "確定要刪除這則便利貼嗎？\n內容與附件副本會移到資源回收筒。", "刪除便利貼",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (!CloseEditors(true)) return;   // 編輯視窗有未儲存變更且選「取消」就中止刪除
            Discard(true);
        }

        void Discard(bool recycle)
        {
            deleted = true;   // 之後任何待執行的儲存都不會再重建資料夾
            saveTimer.Stop();
            try
            {
                if (Directory.Exists(dir))
                {
                    if (recycle) FileSystem.DeleteDirectory(dir, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    else Directory.Delete(dir, true);
                }
            }
            catch (Exception ex)
            {
                if (recycle) { deleted = false; Hub.Msg("刪除失敗：" + ex.Message); return; }
            }
            realClose = true;
            Hub.Notes.Remove(this);
            NoteList.Changed();
            Close();
        }

        // ───────── 附件 ─────────
        void OnAddFile(object s, RoutedEventArgs e)
        {
            OpenFileDialog dlg = new OpenFileDialog { Multiselect = true, Title = "加入檔案" };
            if (dlg.ShowDialog(this) == true) AddPaths(dlg.FileNames, true);
        }

        void OnDragOver(object s, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            dragEnd.Stop();
            double vy = e.GetPosition(scroll).Y;   // 靠近上下緣時自動捲動
            if (vy < 24) scroll.ScrollToVerticalOffset(scroll.VerticalOffset - 10);
            else if (vy > scroll.ActualHeight - 24) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + 10);
            int idx, c;
            double y = DropTarget(e.GetPosition(stack), out idx, out c);
            y = stack.TranslatePoint(new Point(0, y), scroll).Y - 1.5;
            dropLine.Margin = new Thickness(10, Math.Max(0, Math.Min(y, scroll.ActualHeight - 3)), 14, 0);
            dropLine.Visibility = Visibility.Visible;
            ShowGhost(e);
        }

        void OnDrop(object s, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            EndDragUi();
            int idx, c;
            DropTarget(e.GetPosition(stack), out idx, out c);
            if (DragSource == this) { if (dragAtt != null) MoveAtt(dragAtt, idx, c); return; }
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null) return;
            List<Att> news = new List<Att>();
            foreach (string p in files) AddPath(p, news);
            InsertAt(news, idx, c, true);
        }

        // 依滑鼠位置（相對於 stack）決定插入點：文字上＝那一段文字後面；附件上半＝附件前、下半＝附件後；空白處＝最後面。
        // idx／c＝文字框代號與 TextBox 原始索引；回傳插入線的 y（相對於 stack）
        double DropTarget(Point p, out int idx, out int c)
        {
            for (int i = -1; i < atts.Count; i++)
            {
                if (i >= 0)
                {
                    FrameworkElement item = (FrameworkElement)attPanel.Children[i * 2];
                    double top = item.TranslatePoint(new Point(0, 0), stack).Y, h = item.ActualHeight;
                    if (p.Y < top + h / 2) { idx = i - 1; c = BoxAt(i - 1).Text.Length; return top - 2; }
                    if (p.Y < top + h) { idx = i; c = 0; return top + h + 2; }
                }
                TextBox b = BoxAt(i);
                double bt = b.TranslatePoint(new Point(0, 0), stack).Y;
                if (p.Y >= bt + b.ActualHeight && i < atts.Count - 1) continue;
                idx = i;
                if (b.Text.Length == 0) { c = 0; return bt + Math.Min(b.ActualHeight / 2, 8); }
                c = b.Text.Length;
                if (p.Y < bt + b.ActualHeight)
                {
                    int k = b.GetCharacterIndexFromPoint(stack.TranslatePoint(new Point(p.X, Math.Max(p.Y, bt + 1)), b), true);
                    int nl = k < 0 ? -1 : b.Text.IndexOf('\n', k);
                    if (nl >= 0) c = nl > 0 && b.Text[nl - 1] == '\r' ? nl - 1 : nl;   // 這一段（到換行為止）的結尾
                }
                Rect r = b.GetRectFromCharacterIndex(c);
                return bt + (r.IsEmpty ? b.ActualHeight : r.Bottom + 1);
            }
            idx = atts.Count - 1; c = BoxAt(idx).Text.Length;
            return stack.ActualHeight;
        }

        // 同一則內拖曳附件＝換位置；它原本下面的文字留在原處（併回上一個文字框）
        void MoveAtt(Att a, int idx, int c)
        {
            int k = atts.IndexOf(a);
            if (k < 0) return;
            Att owner = idx < 0 ? null : atts[idx];
            int at = Nl(BoxAt(idx).Text.Substring(0, c)).Length;
            string prev = k == 0 ? Nl(tb.Text) : atts[k - 1].After;
            if ((owner == a && at == 0) || (idx == k - 1 && at == prev.Length)) return;   // 放回原位
            string merged = Join(prev, a.After);
            if (owner == a) { at += merged.Length - a.After.Length; owner = k == 0 ? null : atts[k - 1]; }
            atts.Remove(a);
            a.After = "";
            if (k == 0) tb.Text = ToBox(merged); else atts[k - 1].After = merged;
            Refresh(true);
            int ni = owner == null ? -1 : atts.IndexOf(owner);
            InsertAt(new List<Att> { a }, ni, RawIdx(Nl(BoxAt(ni).Text), at), true);
        }

        static string Join(string prev, string add)
        {
            return prev.Length > 0 && add.Length > 0 && !prev.EndsWith("\n") && !add.StartsWith("\n") ? prev + "\n" + add : prev + add;
        }

        void ShowGhost(DragEventArgs e)
        {
            try
            {
                SD.Point m = WF.Cursor.Position;
                DragPt pt = new DragPt { X = m.X, Y = m.Y };
                if (ghost != null) { ghost.DragOver(ref pt, (int)e.Effects); return; }
                System.Runtime.InteropServices.ComTypes.IDataObject d = e.Data as System.Runtime.InteropServices.ComTypes.IDataObject;
                if (d == null) return;
                ghost = (IDropTargetHelper)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("4657278A-411B-11D2-839A-00C04FD918D0")));
                ghost.DragEnter(new WindowInteropHelper(this).Handle, d, ref pt, (int)e.Effects);
            }
            catch (Exception) { }   // 只是視覺效果，失敗不影響拖放
        }

        void EndDragUi()
        {
            dragEnd.Stop();
            dropLine.Visibility = Visibility.Collapsed;
            if (ghost == null) return;
            try { ghost.DragLeave(); } catch (Exception) { }
            ghost = null;
        }
        // 剪貼簿內容分類：1 檔案、2 文字、3 圖片、0 其他
        static int ClipKind(IDataObject d)
        {
            try
            {
                if (d == null) return 0;
                if (d.GetDataPresent(DataFormats.FileDrop)) return 1;
                if (d.GetDataPresent(DataFormats.UnicodeText)) return 2;
                if (d.GetDataPresent("PNG") || d.GetDataPresent(DataFormats.Bitmap) || d.GetDataPresent(DataFormats.Dib)) return 3;
            }
            catch (Exception) { }
            return 0;
        }

        // TextBox 在剪貼簿只有圖片時會停用貼上，所以在視窗層級先接手檔案／圖片，文字仍交還 TextBox
        void OnPasteCan(object s, CanExecuteRoutedEventArgs e)
        {
            if (e.Command != ApplicationCommands.Paste) return;
            int k = ClipKind(Hub.GetClip(1));
            if (k == 1 || k == 3) { e.CanExecute = true; e.Handled = true; }
        }

        void OnPasteRun(object s, ExecutedRoutedEventArgs e)
        {
            if (e.Command != ApplicationCommands.Paste) return;
            IDataObject d = Hub.GetClip(5);
            int k = ClipKind(d);
            if (k == 1)
            {
                e.Handled = true;
                string[] files = null;
                try { files = d.GetData(DataFormats.FileDrop) as string[]; } catch (ExternalException) { }
                if (files != null) AddPaths(files, true);
            }
            else if (k == 3) { e.Handled = true; PasteImage(d); }
            else if (d == null) { e.Handled = true; Hub.Msg("剪貼簿正被其他程式使用，請稍後再試。"); }
        }

        void PasteImage(IDataObject d)
        {
            string name = UniqueName(FilesDir, "貼上圖片-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png");
            string path = Path.Combine(FilesDir, name);
            try
            {
                Directory.CreateDirectory(FilesDir);
                MemoryStream png = d.GetDataPresent("PNG") ? d.GetData("PNG") as MemoryStream : null;
                if (png != null) File.WriteAllBytes(path, png.ToArray());
                else
                {
                    BitmapSource src = Hub.Retry<BitmapSource>(() => Clipboard.GetImage(), 5);
                    if (src == null) throw new IOException("無法從剪貼簿取得圖片");
                    // 轉成 Bgr32 再存，避免 alpha=0 的圖變成全透明
                    PngBitmapEncoder enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(src, PixelFormats.Bgr32, null, 0)));
                    using (FileStream fs = File.Create(path)) enc.Save(fs);
                }
                InsertAtts(new List<Att> { new Att { Name = name } }, true);
            }
            catch (Exception ex) { TryDelete(path); Hub.Msg("貼上圖片失敗：" + ex.Message); }
        }

        static string UniqueName(string folder, string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name), n = name;
            for (int i = 2; File.Exists(Path.Combine(folder, n)) || Directory.Exists(Path.Combine(folder, n)); i++)
                n = stem + " (" + i.ToString(Inv) + ")" + ext;
            return n;
        }

        static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch (Exception) { } }

        // atCaret＝true：插在最後有焦點的文字框的游標處；false：加在最後
        void AddPaths(IEnumerable<string> paths, bool atCaret)
        {
            List<Att> news = new List<Att>();
            foreach (string p in paths) AddPath(p, news);
            InsertAtts(news, atCaret);
        }

        // 把新附件插進清單：游標前的文字留在原框，游標後的文字移到（最後一個）新附件下方；有選取文字時以選取結尾為插入點
        internal void InsertAtts(List<Att> news, bool atCaret)
        {
            if (news.Count == 0) return;
            bool useCaret = atCaret && BoxIndex(lastBox) != -2;   // 沒有焦點過的文字框就加在最後
            int idx = useCaret ? BoxIndex(lastBox) : atts.Count - 1;
            TextBox src = BoxAt(idx);
            string raw = src.Text;
            int c = raw.Length;
            if (useCaret) c = Math.Min(raw.Length, src.SelectionStart + src.SelectionLength);
            InsertAt(news, idx, c, useCaret);
        }

        // 插在第 idx 個文字框的第 c 個字元處（TextBox 原始索引）；split＝在文字中間切開，切開處多餘的一個換行去掉
        void InsertAt(List<Att> news, int idx, int c, bool split)
        {
            if (news.Count == 0) return;
            string raw = BoxAt(idx).Text;
            if (c > 0 && c < raw.Length && raw[c - 1] == '\r' && raw[c] == '\n') c++;
            string before = Nl(raw.Substring(0, c)), after = Nl(raw.Substring(c));
            // 在游標處切開時，切開處多餘的一個換行去掉（附件本身就是分隔），其他字元一個都不動
            if (split)
            {
                if (before.EndsWith("\n")) before = before.Substring(0, before.Length - 1);
                else if (after.StartsWith("\n")) after = after.Substring(1);
            }
            if (idx < 0) tb.Text = ToBox(before); else atts[idx].After = before;
            Att lastNew = news[news.Count - 1];
            lastNew.After = after;
            atts.InsertRange(idx + 1, news);
            Refresh(true, atts.IndexOf(lastNew), 0);
            TextBox target = lastNew.Box;
            Dispatcher.BeginInvoke(new Action(delegate { if (BoxIndex(target) != -2) target.BringIntoView(); }), DispatcherPriority.Loaded);
        }

        // ≤50MB 的檔案複製進 files\；較大的檔案與資料夾只存連結。新附件放進 news，由呼叫端統一插入
        void AddPath(string p, List<Att> news)
        {
            string dst = null;
            try
            {
                p = Path.GetFullPath(p);
                if (p.StartsWith(FilesDir + "\\", StringComparison.OrdinalIgnoreCase)) return;
                bool isDir = Directory.Exists(p);
                if (!isDir && !File.Exists(p)) return;
                if (isDir || new FileInfo(p).Length > MaxCopy)
                {
                    if (!atts.Concat(news).Any(a => a.IsLink && string.Equals(a.Name, p, StringComparison.OrdinalIgnoreCase)))
                        news.Add(new Att { IsLink = true, Name = p });
                    return;
                }
                Directory.CreateDirectory(FilesDir);
                string name = UniqueName(FilesDir, Path.GetFileName(p));
                dst = Path.Combine(FilesDir, name);
                File.Copy(p, dst, false);
                news.Add(new Att { Name = name });
            }
            catch (Exception ex)
            {
                if (dst != null) TryDelete(dst);   // 不留半截檔
                Hub.Msg("無法加入「" + Path.GetFileName(p) + "」：" + ex.Message);
            }
        }

        void Refresh(bool changed) { Refresh(changed, -2, 0); }

        // 重建附件清單與各文字框。文字以 Att.After／tb 為準，所以不會遺失；
        // focusIdx＝-2 時保留目前的焦點、游標（選取）與捲動位置，否則把焦點放到指定文字框（caretNorm＝以 \n 計的位置）
        void Refresh(bool changed, int focusIdx, int caretNorm)
        {
            int fi = -2, ss = 0, sl = 0;
            if (focusIdx == -2)
            {
                TextBox fb = FocusManager.GetFocusedElement(this) as TextBox;
                if (BoxIndex(fb) == -2) fb = focusedBox;
                fi = BoxIndex(fb);
                if (fi != -2) { ss = fb.SelectionStart; sl = fb.SelectionLength; }
            }
            double off = scroll.VerticalOffset;
            attPanel.Children.Clear();
            foreach (Att a in atts)
            {
                attPanel.Children.Add(BuildItem(a));
                a.Box = NewBox(a);
                attPanel.Children.Add(a.Box);
            }
            UpdateHint();
            SizeAll();
            if (focusIdx != -2)
            {
                fi = focusIdx;
                ss = RawIdx(Nl(BoxAt(fi).Text), caretNorm);
            }
            if (fi != -2)
            {
                TextBox nb = BoxAt(fi);
                FocusBox(nb, ss, sl);
            }
            else { focusedBox = null; if (BoxIndex(lastBox) == -2) lastBox = null; }
            scroll.UpdateLayout();
            scroll.ScrollToVerticalOffset(off);
            if (changed) MarkDirty();
        }

        FrameworkElement BuildItem(Att a)
        {
            string path = PathOf(a);
            bool isDir = Directory.Exists(path), exists = isDir || File.Exists(path);
            FrameworkElement body = null;
            BitmapSource bs = null;
            Button pencil = null;   // 滑鼠移到圖片上才出現的「編輯圖片」小按鈕
            if (exists && !isDir && Array.IndexOf(ImgExt, Path.GetExtension(path).ToLowerInvariant()) >= 0)
            {
                bs = LoadImage(path, 1200);
                if (bs != null)
                {
                    Image img = new Image { Source = bs, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left };
                    pencil = new Button { Content = new TextBlock { Text = "\uE70F", FontFamily = Icons, FontSize = 12, Foreground = Dark }, ToolTip = "編輯圖片",
                        Focusable = false, Width = 24, Height = 24, Margin = new Thickness(0, 4, 4, 0), Template = BtnTemplate, Background = B("#D0FFFFFF"),
                        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
                    pencil.Click += (s, e) => EditImage(a);
                    Grid ig = new Grid { HorizontalAlignment = HorizontalAlignment.Left };   // 寬度跟著縮圖，鉛筆才會貼在圖的右上角
                    ig.Children.Add(img);
                    ig.Children.Add(pencil);
                    if (a.IsLink)
                    {
                        StackPanel sp = new StackPanel();
                        sp.Children.Add(ig);
                        sp.Children.Add(new TextBlock { Text = "連結：" + Path.GetFileName(path), FontSize = 14, Foreground = Gray, TextTrimming = TextTrimming.CharacterEllipsis });
                        body = sp;
                    }
                    else body = ig;
                }
            }
            if (body == null) body = BuildRow(a, path, isDir, exists);   // 非圖片或解碼失敗：檔案樣式
            Border host = new Border { Margin = new Thickness(8, 3, 8, 3), Background = Brushes.Transparent, Child = body, ToolTip = a.IsLink ? path : a.Name };
            if (pencil != null)
            {
                host.MouseEnter += (s, e) => pencil.Visibility = Visibility.Visible;
                host.MouseLeave += (s, e) => pencil.Visibility = Visibility.Collapsed;
            }
            host.PreviewMouseLeftButtonDown += (s, e) =>
            {
                if (pencil != null && pencil.IsMouseOver) return;   // 點鉛筆不觸發拖曳或雙擊開啟
                dragOrigin = e.GetPosition(null);
                if (e.ClickCount == 2) Open(a);
            };
            host.PreviewMouseLeftButtonUp += (s, e) => dragOrigin = null;
            host.PreviewMouseMove += (s, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || !dragOrigin.HasValue || !exists) return;
                Point p = e.GetPosition(null);
                if (Math.Abs(p.X - dragOrigin.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(p.Y - dragOrigin.Value.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                dragOrigin = null;
                DragSource = this;
                dragAtt = a;
                host.Opacity = 0.4;
                try
                {
                    DataObject data = new DataObject();
                    data.SetData(DataFormats.FileDrop, new[] { PathOf(a) });
                    DragDrop.DoDragDrop(host, data, DragDropEffects.Copy);
                }
                catch (Exception) { }
                finally { DragSource = null; dragAtt = null; host.Opacity = 1; EndDragUi(); }
            };
            ContextMenu cm = new ContextMenu();
            cm.Items.Add(MenuItemOf("開啟", () => Open(a)));
            if (bs != null) cm.Items.Add(MenuItemOf("編輯圖片", () => EditImage(a)));
            if (a.Orig != null) cm.Items.Add(MenuItemOf("還原成原圖", () => RestoreOrig(a)));
            cm.Items.Add(MenuItemOf("在資料夾中顯示", () => Reveal(PathOf(a))));
            cm.Items.Add(MenuItemOf("複製", () => CopyAtt(a)));
            cm.Items.Add(MenuItemOf("從便利貼移除", () => RemoveAtt(a)));
            host.ContextMenu = cm;
            return host;
        }

        FrameworkElement BuildRow(Att a, string path, bool isDir, bool exists)
        {
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ImageSource ico = null;
            if (exists && !isDir)
                try
                {
                    using (SD.Icon ic = SD.Icon.ExtractAssociatedIcon(path))
                    {
                        BitmapSource bs = Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                        bs.Freeze();
                        ico = bs;
                    }
                }
                catch (Exception) { }
            if (ico != null) g.Children.Add(new Image { Source = ico, Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center });
            else g.Children.Add(new TextBlock { Text = isDir ? "\uE8D5" : exists ? "\uE8A5" : "\uE783", FontFamily = Icons, FontSize = 18,
                Foreground = Dark, VerticalAlignment = VerticalAlignment.Center, Width = 20 });
            string shown = a.IsLink ? Path.GetFileName(path.TrimEnd('\\')) : a.Name;
            TextBlock name = new TextBlock { Text = shown.Length > 0 ? shown : path, Foreground = B("#2B2B2B"), Margin = new Thickness(8, 0, 6, 0),
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(name, 1);
            g.Children.Add(name);
            if (!exists || a.IsLink)
            {
                TextBlock tag = new TextBlock { Text = exists ? "連結" : "找不到", FontSize = 14, Foreground = exists ? Gray : Red, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(tag, 2);
                g.Children.Add(tag);
            }
            return new Border { Background = RowBg, CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 5, 8, 5), Child = g };
        }

        static MenuItem MenuItemOf(string header, Action act)
        {
            MenuItem m = new MenuItem { Header = header };
            m.Click += (s, e) => act();
            return m;
        }

        // 讀圖：OnLoad 不鎖檔、大圖限制解碼寬度、處理 EXIF 方向；失敗回傳 null
        internal static BitmapSource LoadImage(string path, int maxW)
        {
            try
            {
                int orient = 1, w;
                using (FileStream fs = File.OpenRead(path))
                {
                    BitmapFrame fr = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.None).Frames[0];
                    w = fr.PixelWidth;
                    try
                    {
                        BitmapMetadata m = fr.Metadata as BitmapMetadata;
                        object o = m == null ? null : m.GetQuery("System.Photo.Orientation");
                        if (o != null) orient = Convert.ToInt32(o, Inv);
                    }
                    catch (Exception) { }
                }
                BitmapImage bi = new BitmapImage();
                using (FileStream fs = File.OpenRead(path))
                {
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    if (maxW > 0 && w > maxW) bi.DecodePixelWidth = maxW;
                    bi.StreamSource = fs;
                    bi.EndInit();
                }
                bi.Freeze();
                BitmapSource res = bi;
                // EXIF 方向 2..8：依序套用旋轉／翻轉
                Transform[] ts = null;
                switch (orient)
                {
                    case 2: ts = new Transform[] { new ScaleTransform(-1, 1) }; break;
                    case 3: ts = new Transform[] { new RotateTransform(180) }; break;
                    case 4: ts = new Transform[] { new ScaleTransform(1, -1) }; break;
                    case 5: ts = new Transform[] { new RotateTransform(90), new ScaleTransform(-1, 1) }; break;
                    case 6: ts = new Transform[] { new RotateTransform(90) }; break;
                    case 7: ts = new Transform[] { new RotateTransform(270), new ScaleTransform(-1, 1) }; break;
                    case 8: ts = new Transform[] { new RotateTransform(270) }; break;
                }
                if (ts != null)
                    foreach (Transform t in ts) { TransformedBitmap tr = new TransformedBitmap(res, t); tr.Freeze(); res = tr; }
                return res;
            }
            catch (Exception) { return null; }
        }

        void Open(Att a)
        {
            string p = PathOf(a);
            if (!File.Exists(p) && !Directory.Exists(p)) { Hub.Msg("找不到：" + p); return; }
            try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); }
            catch (Exception ex) { Hub.Msg("無法開啟：" + ex.Message); }
        }

        void Reveal(string p)
        {
            try
            {
                if (File.Exists(p) || Directory.Exists(p)) Process.Start("explorer.exe", "/select,\"" + p + "\"");
                else if (Directory.Exists(Path.GetDirectoryName(p))) Process.Start("explorer.exe", "\"" + Path.GetDirectoryName(p) + "\"");
                else Hub.Msg("找不到：" + p);
            }
            catch (Exception ex) { Hub.Msg("無法開啟資料夾：" + ex.Message); }
        }

        void CopyAtt(Att a)
        {
            string p = PathOf(a);
            if (!File.Exists(p) && !Directory.Exists(p)) { Hub.Msg("找不到：" + p); return; }
            DataObject d = new DataObject();
            d.SetData(DataFormats.FileDrop, new[] { p });
            if (Array.IndexOf(ImgExt, Path.GetExtension(p).ToLowerInvariant()) >= 0)
            {
                BitmapSource bs = LoadImage(p, 0);
                if (bs != null) d.SetImage(bs);
            }
            if (!Hub.Retry<bool>(() => { Clipboard.SetDataObject(d, true); return true; }, 5)) Hub.Msg("剪貼簿正被其他程式使用，請稍後再試。");
        }

        // 副本丟資源回收筒；連結只移除參照，絕不碰原始檔
        void RemoveAtt(Att a)
        {
            if (!CloseEditor(a, true)) return;   // 編輯視窗有未儲存變更且選「取消」就中止移除
            if (!a.IsLink)
            {
                try
                {
                    Recycle(PathOf(a));
                    if (a.Orig != null) Recycle(Path.Combine(OrigDir, a.Orig));   // 原圖一併丟資源回收筒
                }
                catch (Exception ex) { Hub.Msg("無法移除：" + ex.Message); return; }
            }
            // 它下方的文字併回上一個文字框（兩邊都有字且交界沒有換行時補一個），焦點放在交界處
            int k = atts.IndexOf(a);
            string prev = k <= 0 ? Nl(tb.Text) : atts[k - 1].After, add = a.After;
            string merged = Join(prev, add);

            atts.Remove(a);
            if (k <= 0) tb.Text = ToBox(merged); else atts[k - 1].After = merged;
            Refresh(true, k - 1, prev.Length);
        }

        static void Recycle(string p) { if (File.Exists(p)) FileSystem.DeleteFile(p, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin); }

        // ───────── 圖片編輯 ─────────
        internal void EditImage(Att a)
        {
            ImageEditor ed;
            if (editors.TryGetValue(a, out ed)) { ed.BringFront(); return; }   // 同一張圖已開：帶到前面
            BitmapSource bs = LoadImage(PathOf(a), 0);
            if (bs == null) { Hub.Msg("無法讀取這張圖片。"); return; }
            ed = new ImageEditor(this, a, bs);
            editors[a] = ed;
            ed.Show();
        }

        internal void EditorClosed(Att a) { editors.Remove(a); }

        bool CloseEditor(Att a, bool ask)
        {
            ImageEditor ed;
            if (!editors.TryGetValue(a, out ed)) return true;
            if (ask) return ed.TryClose();
            ed.ForceClose();
            return true;
        }

        // ask＝true 時有未儲存變更會詢問，使用者取消就回傳 false
        internal bool CloseEditors(bool ask)
        {
            foreach (ImageEditor ed in editors.Values.ToArray())
            {
                if (ask) { if (!ed.TryClose()) return false; }
                else ed.ForceClose();
            }
            return true;
        }

        internal void SaveEditors() { foreach (ImageEditor ed in editors.Values.ToArray()) ed.SaveIfDirty(); }

        // 把編輯後的圖存回附件；成功回傳 null，失敗回傳訊息（此時原圖與附件維持原狀）。
        // 第一次儲存：合成圖先寫暫存檔 → 原檔搬進 originals\ → 暫存檔換成正式檔名；link 圖片絕不動原始檔，改在 files\ 新增編輯後的 PNG。
        internal string ApplyEdit(Att a, BitmapSource img)
        {
            string cur = PathOf(a), tmp = Path.Combine(FilesDir, Guid.NewGuid().ToString("N") + ".tmp"), origPath = null, newName = null;
            try
            {
                Directory.CreateDirectory(FilesDir);
                PngBitmapEncoder enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(img));
                using (FileStream fs = File.Create(tmp)) enc.Save(fs);
                if (!a.IsLink && a.Orig == null)
                {
                    Directory.CreateDirectory(OrigDir);
                    origPath = Path.Combine(OrigDir, UniqueName(OrigDir, a.Name));
                    File.Move(cur, origPath);
                }
                if (a.IsLink || origPath != null)
                {
                    bool png = !a.IsLink && string.Equals(Path.GetExtension(a.Name), ".png", StringComparison.OrdinalIgnoreCase);
                    string stem = Path.GetFileNameWithoutExtension(a.IsLink ? cur.TrimEnd('\\') : a.Name);
                    newName = UniqueName(FilesDir, png ? a.Name : stem + ".png");
                    File.Move(tmp, Path.Combine(FilesDir, newName));
                }
                else if (File.Exists(cur)) File.Replace(tmp, cur, null);   // 已有原圖：只換掉編輯後的檔
                else File.Move(tmp, cur);
            }
            catch (Exception ex)
            {
                TryDelete(tmp);
                string extra = "";
                if (origPath != null && File.Exists(origPath) && !File.Exists(cur))
                {
                    try { File.Move(origPath, cur); }   // 復原：原圖搬回原位
                    catch (Exception) { extra = "\n原圖仍保留在：" + origPath; }
                }
                return "儲存圖片失敗：" + ex.Message + extra;
            }
            if (newName != null)
            {
                a.Name = newName;
                a.Orig = origPath == null ? null : Path.GetFileName(origPath);
                a.IsLink = false;
            }
            Refresh(true);   // 縮圖立即更新
            Save();          // meta.txt 馬上寫，避免檔案已搬動但清單還沒更新
            return null;
        }

        // 編輯後的檔丟資源回收筒，原圖移回 files\
        void RestoreOrig(Att a)
        {
            string op = Path.Combine(OrigDir, a.Orig), cur = PathOf(a), tmp = Path.Combine(FilesDir, Guid.NewGuid().ToString("N") + ".tmp");
            if (!File.Exists(op)) { Hub.Msg("找不到原圖：" + op); return; }
            if (MessageBox.Show(this, "確定要還原成原圖嗎？\n編輯後的圖片會移到資源回收筒。", "還原成原圖",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            CloseEditor(a, false);   // 已確認還原，編輯視窗直接關掉
            try { Directory.CreateDirectory(FilesDir); File.Move(op, tmp); }
            catch (Exception ex) { Hub.Msg("還原失敗：" + ex.Message); return; }
            try { Recycle(cur); }
            catch (Exception ex)
            {
                try { File.Move(tmp, op); } catch (Exception) { }
                Hub.Msg("還原失敗：" + ex.Message);
                return;
            }
            try
            {
                string name = UniqueName(FilesDir, a.Orig);
                File.Move(tmp, Path.Combine(FilesDir, name));
                a.Name = name;
                a.Orig = null;
            }
            catch (Exception ex)
            {
                try { File.Move(tmp, op); } catch (Exception) { }
                Hub.Msg("還原失敗：" + ex.Message + "\n編輯後的圖片已在資源回收筒，可從那裡還原。");
                return;
            }
            Refresh(true);
            Save();
        }
    }
}
