// SnapClip - a sticky-note board for your recent screenshots + a crash-safe
// clipboard history. Ctrl+Shift+S shows / hides it. Runs in the tray.
//
// Built for .NET Framework 4.x (included in every Windows 10 / 11 install).

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("SnapClip")]
[assembly: AssemblyProduct("SnapClip")]
[assembly: AssemblyDescription("Recent screenshots and clipboard history")]
[assembly: AssemblyCompany("SnapClip")]
[assembly: AssemblyCopyright("SnapClip")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace SnapClip
{
    // ------------------------------------------------------------------ Win32
    static class Native
    {
        public const int WM_HOTKEY = 0x0312, WM_CLIPBOARDUPDATE = 0x031D;
        public const int WM_APP_SHOW = 0x8001, WM_APP_TRIM = 0x8002;
        public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

        [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool AddClipboardFormatListener(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool RemoveClipboardFormatListener(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr w, string l);
        [DllImport("psapi.dll")] public static extern bool EmptyWorkingSet(IntPtr hProcess);
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("shell32.dll")] public static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);
    }

    // --------------------------------------------------------------- Program
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (var mutex = new Mutex(true, "Local\\SnapClip.Instance", out first))
            {
                if (!first)
                {
                    // Already running: just ask that copy to open its board.
                    try { using (var ev = EventWaitHandle.OpenExisting("Local\\SnapClip.Show")) ev.Set(); } catch { }
                    return;
                }
                try { Native.SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => Log(e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log(e.ExceptionObject as Exception);
                Application.Run(new App());
                GC.KeepAlive(mutex);
            }
        }

        public static void Log(Exception ex)
        {
            if (ex == null) return;
            try
            {
                Directory.CreateDirectory(Settings.DataDir);
                File.AppendAllText(Path.Combine(Settings.DataDir, "error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + ex + "\r\n\r\n");
            }
            catch { }
        }
    }

    // -------------------------------------------------------------- Settings
    static class Settings
    {
        public static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SnapClip");
        public static string IniPath { get { return Path.Combine(DataDir, "settings.ini"); } }

        public const int MaxClips = 300;          // copied items kept
        public const int MaxChars = 200000;       // longest single item kept

        public static string ShotsDir;
        public static string Hotkey = "Ctrl+Shift+S";
        public static int PerPage = 10;
        public static int LastTab = 0;

        public static void Load()
        {
            try { Directory.CreateDirectory(DataDir); } catch { }
            var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(IniPath))
                    foreach (var raw in File.ReadAllLines(IniPath))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0 || line[0] == ';' || line[0] == '[') continue;
                        int i = line.IndexOf('=');
                        if (i > 0) kv[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                    }
            }
            catch { }
            string v; int n;
            ShotsDir = kv.TryGetValue("ScreenshotsFolder", out v) && Directory.Exists(v) ? v : Shots.DefaultFolder();
            if (kv.TryGetValue("ScreenshotsPerPage", out v) && int.TryParse(v, out n) && n > 0 && n <= 50) PerPage = n;
            if (kv.TryGetValue("Hotkey", out v) && v.Length > 0) Hotkey = v;
            if (kv.TryGetValue("LastTab", out v) && int.TryParse(v, out n)) LastTab = n == 1 ? 1 : 0;
        }

        public static void Save()
        {
            try
            {
                File.WriteAllText(IniPath,
                    "[Settings]\r\n" +
                    "ScreenshotsFolder=" + ShotsDir + "\r\n" +
                    "ScreenshotsPerPage=" + PerPage + "\r\n" +
                    "Hotkey=" + Hotkey + "\r\n" +
                    "LastTab=" + LastTab + "\r\n");
            }
            catch { }
        }
    }

    // ------------------------------------------------------- Clipboard store
    class Clip { public string Time; public string Text; }

    static class ClipStore
    {
        static int sinceTrim;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        public static string LogPath { get { return Path.Combine(Settings.DataDir, "clipboard-history.log"); } }

        public static string Now() { return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture); }

        // One line per item. Newlines/tabs are escaped so a line never breaks.
        static string Enc(string s)
        {
            return s.Replace("\u0001", "").Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
        }
        static string Dec(string s)
        {
            return s.Replace("\\\\", "\u0001").Replace("\\r", "\r").Replace("\\n", "\n").Replace("\\t", "\t").Replace("\u0001", "\\");
        }

        // Writes straight through to the disk, so a crash right after a copy loses nothing.
        public static void Append(Clip c)
        {
            try
            {
                var bytes = Utf8.GetBytes(c.Time + "\t" + Enc(c.Text) + "\n");
                using (var fs = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            if (++sinceTrim >= 25) { sinceTrim = 0; Trim(); }
        }

        // Newest first.
        public static List<Clip> Read()
        {
            var list = new List<Clip>();
            try
            {
                if (!File.Exists(LogPath)) return list;
                var lines = File.ReadAllText(LogPath, Encoding.UTF8).Split('\n');
                for (int i = lines.Length - 1; i >= 0 && list.Count < Settings.MaxClips; i--)
                {
                    var line = lines[i].TrimEnd('\r');
                    int p = line.IndexOf('\t');
                    if (p <= 0) continue;
                    list.Add(new Clip { Time = line.Substring(0, p), Text = Dec(line.Substring(p + 1)) });
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            return list;
        }

        public static void Write(List<Clip> newestFirst)
        {
            try
            {
                var sb = new StringBuilder();
                for (int i = Math.Min(newestFirst.Count, Settings.MaxClips) - 1; i >= 0; i--)
                    sb.Append(newestFirst[i].Time).Append('\t').Append(Enc(newestFirst[i].Text)).Append('\n');
                var tmp = LogPath + ".tmp";
                var bytes = Utf8.GetBytes(sb.ToString());
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                if (File.Exists(LogPath))
                {
                    try { File.Replace(tmp, LogPath, null); }
                    catch { File.Copy(tmp, LogPath, true); File.Delete(tmp); }
                }
                else File.Move(tmp, LogPath);
            }
            catch (Exception ex) { Program.Log(ex); }
        }

        public static void Trim()
        {
            try
            {
                if (!File.Exists(LogPath)) return;
                int lines = File.ReadAllText(LogPath, Encoding.UTF8).Count(ch => ch == '\n');
                if (lines > Settings.MaxClips + 20) Write(Read());
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }

    // ------------------------------------------------------------ Screenshots
    static class Shots
    {
        static readonly HashSet<string> Exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".png", ".jpg", ".jpeg", ".bmp", ".gif" };

        public static string DefaultFolder()
        {
            var s = KnownFolder(new Guid("b7bede81-df94-4682-a7d8-57a52620b86f"));      // Screenshots
            if (!string.IsNullOrEmpty(s) && Directory.Exists(s)) return s;
            var pics = KnownFolder(new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB"));   // Pictures
            if (string.IsNullOrEmpty(pics)) pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            var cands = new List<string> { Path.Combine(pics, "Screenshots") };
            var od = Environment.GetEnvironmentVariable("OneDrive");
            if (!string.IsNullOrEmpty(od)) cands.Add(Path.Combine(od, "Pictures", "Screenshots"));
            foreach (var c in cands) if (Directory.Exists(c)) return c;
            return pics;
        }

        static string KnownFolder(Guid id)
        {
            try
            {
                IntPtr p;
                int hr = Native.SHGetKnownFolderPath(id, 0, IntPtr.Zero, out p);
                string s = (hr == 0 && p != IntPtr.Zero) ? Marshal.PtrToStringUni(p) : null;
                if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
                return s;
            }
            catch { return null; }
        }

        // Every picture in the folder, newest first (file times are 100-ns precise,
        // so two shots taken in the same second still come out in the right order).
        public static List<FileInfo> List(string dir, out int total)
        {
            var list = new List<FileInfo>();
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
                    if (Exts.Contains(f.Extension)) list.Add(f);
            }
            catch { }
            total = list.Count;
            list.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            return list;
        }

        static Image Open(string path, out FileStream fs)
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Image.FromStream(fs, false, false);
        }

        // A small copy of the picture; the full-size image is released right away.
        public static Bitmap Thumb(string path, int maxW, int maxH)
        {
            FileStream fs = null;
            try
            {
                using (var img = Open(path, out fs))
                {
                    double r = Math.Min(1.0, Math.Min((double)maxW / img.Width, (double)maxH / img.Height));
                    int w = Math.Max(1, (int)(img.Width * r)), h = Math.Max(1, (int)(img.Height * r));
                    var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(img, 0, 0, w, h);
                    }
                    return bmp;
                }
            }
            catch { return null; }
            finally { if (fs != null) fs.Dispose(); }
        }

        public static bool CopyImage(string path)
        {
            FileStream fs = null;
            try
            {
                using (var img = Open(path, out fs))
                using (var bmp = new Bitmap(img))
                using (var png = new MemoryStream())
                {
                    bmp.Save(png, ImageFormat.Png);
                    var data = new DataObject();
                    data.SetData(DataFormats.Bitmap, true, bmp);
                    data.SetData("PNG", false, png);
                    Clipboard.SetDataObject(data, true, 5, 100);
                }
                return true;
            }
            catch (Exception ex) { Program.Log(ex); return false; }
            finally { if (fs != null) fs.Dispose(); }
        }
    }

    // --------------------------------------------------------------- Hotkeys
    static class Hotkeys
    {
        public static bool TryParse(string text, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (var raw in text.Split('+'))
            {
                var t = raw.Trim();
                if (t.Length == 0) continue;
                var l = t.ToLowerInvariant();
                if (l == "ctrl" || l == "control") mods |= Native.MOD_CONTROL;
                else if (l == "shift") mods |= Native.MOD_SHIFT;
                else if (l == "alt") mods |= Native.MOD_ALT;
                else if (l == "win") mods |= Native.MOD_WIN;
                else if (t.Length == 1 && char.IsLetterOrDigit(t[0])) vk = char.ToUpperInvariant(t[0]);
                else
                {
                    Keys k;
                    if (Enum.TryParse(t, true, out k)) vk = (uint)k; else return false;
                }
            }
            return vk != 0;
        }
    }

    class HotkeyDialog : Form
    {
        public string Result;
        readonly TextBox box;
        readonly Button ok;

        public HotkeyDialog(string current)
        {
            float S; using (var g = Graphics.FromHwnd(IntPtr.Zero)) S = g.DpiX / 96f;
            Func<int, int> D = v => (int)Math.Round(v * S);
            Text = "SnapClip shortcut";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false; TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(D(300), D(130));

            var lbl = new Label
            {
                Text = "Press the new shortcut (use Ctrl and/or Alt,\ne.g. Ctrl+Alt+S).  Current: " + current,
                Location = new Point(D(12), D(10)), Size = new Size(D(276), D(36))
            };
            box = new TextBox
            {
                ReadOnly = true, Text = current, ShortcutsEnabled = false, BackColor = Color.White,
                Location = new Point(D(12), D(52)), Width = D(276), TextAlign = HorizontalAlignment.Center
            };
            ok = new Button { Text = "Save", Location = new Point(D(132), D(92)), Size = new Size(D(75), D(26)) };
            var cancel = new Button { Text = "Cancel", Location = new Point(D(213), D(92)), Size = new Size(D(75), D(26)), DialogResult = DialogResult.Cancel };
            ok.Enabled = false;
            ok.Click += (s, e) => { DialogResult = DialogResult.OK; Close(); };
            CancelButton = cancel;
            box.KeyDown += OnKey;
            Controls.AddRange(new Control[] { lbl, box, ok, cancel });
            Shown += (s, e) => box.Focus();
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            e.SuppressKeyPress = true; e.Handled = true;
            var k = e.KeyCode;
            if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin) return;
            if (k == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); return; }
            bool fkey = k >= Keys.F1 && k <= Keys.F24;
            if (!e.Control && !e.Alt && !fkey) { box.Text = "Add Ctrl and/or Alt"; ok.Enabled = false; return; }
            var parts = new List<string>();
            if (e.Control) parts.Add("Ctrl");
            if (e.Alt) parts.Add("Alt");
            if (e.Shift) parts.Add("Shift");
            string name = k.ToString();
            if (k >= Keys.D0 && k <= Keys.D9) name = ((char)('0' + (k - Keys.D0))).ToString();
            parts.Add(name);
            Result = string.Join("+", parts.ToArray());
            box.Text = Result;
            ok.Enabled = true;
        }
    }

    // ------------------------------------------------------ Startup (Run key)
    static class Startup
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public static bool IsOn()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && k.GetValue("SnapClip") != null; }
            catch { return false; }
        }
        public static void Set(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (on) k.SetValue("SnapClip", "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue("SnapClip", false);
                }
            }
            catch (Exception ex) { Program.Log(ex); }
        }
    }

    // --------------------------------------------------- hidden message window
    class MsgWindow : NativeWindow
    {
        readonly App app;
        public MsgWindow(App app)
        {
            this.app = app;
            CreateHandle(new CreateParams { Caption = "SnapClipMsg", Parent = new IntPtr(-3) }); // message-only
        }
        protected override void WndProc(ref Message m)
        {
            try
            {
                switch (m.Msg)
                {
                    case Native.WM_HOTKEY: app.Toggle(); return;
                    case Native.WM_CLIPBOARDUPDATE: app.OnClipboard(); return;
                    case Native.WM_APP_SHOW: app.ShowBoard(); return;
                    case Native.WM_APP_TRIM: App.TrimMemory(); return;
                }
            }
            catch (Exception ex) { Program.Log(ex); }
            base.WndProc(ref m);
        }
    }

    // -------------------------------------------------------------------- App
    class App : ApplicationContext
    {
        readonly MsgWindow win;
        readonly NotifyIcon tray;
        readonly ToolStripMenuItem miPause, miStartup;
        readonly EventWaitHandle showEvent;
        Board board;
        public Point? BoardPos;
        public string LastClip = "";
        public bool Paused;

        public App()
        {
            Settings.Load();
            ClipStore.Trim();
            var recent = ClipStore.Read();
            LastClip = recent.Count > 0 ? recent[0].Text : "";
            recent = null;

            win = new MsgWindow(this);
            if (!TryRegister(Settings.Hotkey))
                MessageBox.Show("The shortcut " + Settings.Hotkey + " is already used by another app.\n\n" +
                    "Right-click the SnapClip icon in the tray (bottom-right) → \"Change shortcut…\".",
                    "SnapClip", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Native.AddClipboardFormatListener(win.Handle);

            var menu = new ContextMenuStrip();
            var miOpen = new ToolStripMenuItem("Open SnapClip", null, (s, e) => ShowBoard());
            miOpen.Font = new Font(miOpen.Font, FontStyle.Bold);
            miPause = new ToolStripMenuItem("Pause clipboard recording", null, (s, e) => SetPaused(!Paused));
            miStartup = new ToolStripMenuItem("Start with Windows", null, (s, e) => { Startup.Set(!Startup.IsOn()); miStartup.Checked = Startup.IsOn(); });
            miStartup.Checked = Startup.IsOn();
            menu.Items.Add(miOpen);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miPause);
            menu.Items.Add(new ToolStripMenuItem("Change screenshots folder…", null, (s, e) => ChooseFolder()));
            menu.Items.Add(new ToolStripMenuItem("Change shortcut…", null, (s, e) => ChangeHotkey()));
            menu.Items.Add(miStartup);
            menu.Items.Add(new ToolStripMenuItem("Open data folder", null, (s, e) => OpenFolder(Settings.DataDir)));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, (s, e) => ExitThread()));

            tray = new NotifyIcon { Icon = AppIcon(SystemInformation.SmallIconSize), ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Toggle(); };
            UpdateTrayText();

            // A second launch (Start menu, desktop icon) just opens the board here.
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\SnapClip.Show");
            var h = win.Handle;
            var t = new Thread(() =>
            {
                while (true)
                {
                    showEvent.WaitOne();
                    Native.PostMessage(h, Native.WM_APP_SHOW, IntPtr.Zero, IntPtr.Zero);
                }
            });
            t.IsBackground = true;
            t.Start();

            TrimMemory();
        }

        public static Icon AppIcon(Size size)
        {
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SnapClip.ico"))
                    if (s != null) return new Icon(s, size);
            }
            catch { }
            return SystemIcons.Application;
        }

        public static void TrimMemory()
        {
            try
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Native.EmptyWorkingSet(Native.GetCurrentProcess());
            }
            catch { }
        }

        public static void OpenFolder(string dir)
        {
            try { Directory.CreateDirectory(dir); Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
        }

        void UpdateTrayText()
        {
            var t = "SnapClip  ·  " + Settings.Hotkey;
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
        }

        bool TryRegister(string hotkey)
        {
            uint mods, vk;
            if (!Hotkeys.TryParse(hotkey, out mods, out vk)) return false;
            Native.UnregisterHotKey(win.Handle, 1);
            return Native.RegisterHotKey(win.Handle, 1, mods | Native.MOD_NOREPEAT, vk);
        }

        void ChangeHotkey()
        {
            Native.UnregisterHotKey(win.Handle, 1);   // so the old combo can be pressed in the box
            string result = null;
            using (var dlg = new HotkeyDialog(Settings.Hotkey))
                if (dlg.ShowDialog() == DialogResult.OK) result = dlg.Result;
            if (result != null && TryRegister(result))
            {
                Settings.Hotkey = result;
                Settings.Save();
                UpdateTrayText();
                if (board != null) board.RefreshHint();
                return;
            }
            if (result != null)
                MessageBox.Show(result + " is already used by another app. Keeping " + Settings.Hotkey + ".",
                    "SnapClip", MessageBoxButtons.OK, MessageBoxIcon.Information);
            TryRegister(Settings.Hotkey);
        }

        void ChooseFolder()
        {
            using (var dlg = new FolderBrowserDialog { Description = "Pick the folder your screenshots are saved in", SelectedPath = Settings.ShotsDir })
            {
                var r = board != null ? dlg.ShowDialog(board) : dlg.ShowDialog();
                if (r != DialogResult.OK) return;
                Settings.ShotsDir = dlg.SelectedPath;
                Settings.Save();
                if (board != null) board.Reload();
            }
        }

        public void SetPaused(bool p)
        {
            Paused = p;
            miPause.Checked = p;
            if (board != null) board.SyncPause();
        }

        public void Toggle()
        {
            if (board != null) board.Close();
            else ShowBoard();
        }

        public void ShowBoard()
        {
            if (board != null) { board.Activate(); return; }
            board = new Board(this, Settings.LastTab);
            board.FormClosed += (s, e) =>
            {
                BoardPos = board.Location;
                board = null;
                Settings.Save();
                Native.PostMessage(win.Handle, Native.WM_APP_TRIM, IntPtr.Zero, IntPtr.Zero); // free RAM once it's gone
            };
            board.Show();
            board.Activate();
            Native.SetForegroundWindow(board.Handle);
        }

        public void SetClipboardText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try { Clipboard.SetDataObject(text, true, 5, 100); } catch (Exception ex) { Program.Log(ex); }
        }

        public void OnClipboard()
        {
            if (Paused) return;
            string text = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    var d = Clipboard.GetDataObject();
                    if (d == null) return;
                    if (d.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return;   // password managers
                    if (d.GetDataPresent("CanIncludeInClipboardHistory"))
                    {
                        var ms = d.GetData("CanIncludeInClipboardHistory") as MemoryStream;
                        if (ms != null && ms.Length >= 4)
                        {
                            var b = new byte[4];
                            ms.Read(b, 0, 4);
                            if (BitConverter.ToInt32(b, 0) == 0) return;
                        }
                    }
                    if (!d.GetDataPresent(DataFormats.UnicodeText)) return;   // pictures / files: not text
                    text = d.GetData(DataFormats.UnicodeText) as string;
                    break;
                }
                catch (ExternalException) { Thread.Sleep(40); }   // clipboard busy, try again
            }
            if (text == null) return;
            if (text.Length > Settings.MaxChars) text = text.Substring(0, Settings.MaxChars);
            if (text.Trim().Length == 0 || text == LastClip) return;
            LastClip = text;
            var c = new Clip { Time = ClipStore.Now(), Text = text };
            ClipStore.Append(c);
            if (board != null) board.OnNewClip(c);
        }

        protected override void ExitThreadCore()
        {
            try
            {
                if (board != null) board.Close();
                Native.UnregisterHotKey(win.Handle, 1);
                Native.RemoveClipboardFormatListener(win.Handle);
                tray.Visible = false;
                tray.Dispose();
                win.DestroyHandle();
            }
            catch { }
            base.ExitThreadCore();
        }
    }

    // ------------------------------------------------------- the sticky board
    class Board : Form
    {
        const int TW = 160, TH = 90, GAP = 10, W = 2 * TW + GAP, M = 12;
        static readonly Color Paper = Color.FromArgb(255, 244, 163);
        static readonly Color PaperDark = Color.FromArgb(243, 230, 140);
        static readonly Color PaperLight = Color.FromArgb(255, 253, 232);
        static readonly Color Ink = Color.FromArgb(59, 51, 0);

        readonly App app;
        readonly float S;
        readonly Font fNormal, fBold, fSmall;
        readonly Button bShots, bClips;
        readonly Panel body;
        readonly Label status;
        readonly System.Windows.Forms.Timer statusTimer, clearTimer;
        readonly ContextMenuStrip picMenu, clipMenu;
        readonly ToolTip tip = new ToolTip();
        int tab, page;
        volatile int gen;
        volatile bool closing;

        // screenshots view
        List<PictureBox> pendingPics;
        Point? dragStart;
        bool dragged;

        // clipboard view
        TextBox search, preview;
        ListView lv;
        CheckBox pauseBox;
        Button clearBtn;
        List<Clip> clips = new List<Clip>();
        readonly List<Clip> view = new List<Clip>();
        bool clearArmed;

        int D(int v) { return (int)Math.Round(v * S); }

        public Board(App app, int startTab)
        {
            this.app = app;
            tab = startTab == 1 ? 1 : 0;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) S = g.DpiX / 96f;

            Text = "SnapClip";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            MaximizeBox = false; MinimizeBox = false;
            TopMost = true; ShowInTaskbar = false; KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Paper; ForeColor = Ink;
            fNormal = new Font("Segoe UI", 9f);
            fBold = new Font("Segoe UI", 9f, FontStyle.Bold);
            fSmall = new Font("Segoe UI", 8f);
            Font = fNormal;

            bShots = Btn("Screenshots", D(M), D(M), W / 2 - 3, 28);
            bClips = Btn("Clipboard", D(M + W / 2 + 3), D(M), W / 2 - 3, 28);
            bShots.Click += (s, e) => SwitchTab(0);
            bClips.Click += (s, e) => SwitchTab(1);
            body = new Panel { Location = new Point(D(M), D(M + 28 + 8)), Width = D(W) };
            status = new Label { AutoSize = false, Font = fSmall, ForeColor = Color.FromArgb(128, 112, 20) };
            Controls.AddRange(new Control[] { bShots, bClips, body, status });

            statusTimer = new System.Windows.Forms.Timer { Interval = 4000 };
            statusTimer.Tick += (s, e) => { statusTimer.Stop(); RefreshHint(); };
            clearTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            clearTimer.Tick += (s, e) => DisarmClear();

            picMenu = new ContextMenuStrip();
            picMenu.Items.Add("Copy picture", null, (s, e) => CopyShot(MenuPath()));
            picMenu.Items.Add("Open", null, (s, e) => OpenFile(MenuPath()));
            picMenu.Items.Add("Show in folder", null, (s, e) => ShowInFolder(MenuPath()));
            picMenu.Items.Add("Copy as file (paste into a folder / upload)", null, (s, e) => CopyAsFile(MenuPath()));
            picMenu.Items.Add("Copy file path", null, (s, e) => { var p = MenuPath(); if (p != null) app.SetClipboardText(p); });

            clipMenu = new ContextMenuStrip();
            clipMenu.Items.Add("Copy", null, (s, e) => CopySelected());
            clipMenu.Items.Add("Delete", null, (s, e) => DeleteSelected());

            KeyDown += OnKey;
            FormClosing += (s, e) => { closing = true; };
            Shown += (s, e) => { StartThumbLoader(); if (tab == 1 && search != null) search.Focus(); };

            BuildBody();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            var wa = Screen.FromPoint(app.BoardPos ?? Cursor.Position).WorkingArea;
            Location = app.BoardPos ?? new Point(wa.Right - Width - D(16), wa.Bottom - Height - D(16));
            KeepOnScreen();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                closing = true;
                ClearBody();
                tip.Dispose(); picMenu.Dispose(); clipMenu.Dispose();
                statusTimer.Dispose(); clearTimer.Dispose();
                fBold.Dispose(); fSmall.Dispose();
                clips = new List<Clip>(); view.Clear();
            }
            base.Dispose(disposing);
        }

        Button Btn(string text, int xPx, int yPx, int w, int h)
        {
            return new Button
            {
                Text = text, Location = new Point(xPx, yPx), Size = new Size(D(w), D(h)),
                UseVisualStyleBackColor = true, ForeColor = SystemColors.ControlText
            };
        }

        void KeepOnScreen()
        {
            var wa = Screen.FromPoint(new Point(Left + Width / 2, Top + 10)).WorkingArea;
            int x = Math.Max(wa.Left, Math.Min(Left, wa.Right - Width));
            int y = Math.Max(wa.Top, Math.Min(Top, wa.Bottom - Height));
            Location = new Point(x, y);
        }

        string Hint()
        {
            return (tab == 0
                ? "click = copy · double-click = open · drag into any app · right-click = more"
                : "double-click / Enter = copy back · Del = delete · type to search")
                + "\n" + Settings.Hotkey + " = show / hide · Esc = close";
        }
        public void RefreshHint() { if (!IsDisposed) status.Text = Hint(); }

        void SetStatus(string msg)
        {
            status.Text = msg;
            statusTimer.Stop(); statusTimer.Start();
        }

        void SwitchTab(int t)
        {
            tab = t;
            Settings.LastTab = t;
            BuildBody();
            StartThumbLoader();
            if (t == 1 && search != null) search.Focus();
        }

        public void Reload() { page = 0; BuildBody(); StartThumbLoader(); }

        void ClearBody()
        {
            gen++;
            pendingPics = null;
            var old = body.Controls.Cast<Control>().ToList();
            body.Controls.Clear();
            foreach (var c in old)
            {
                var pb = c as PictureBox;
                if (pb != null && pb.Image != null) { var im = pb.Image; pb.Image = null; im.Dispose(); }
                c.Dispose();
            }
            search = null; preview = null; lv = null; pauseBox = null; clearBtn = null;
        }

        void BuildBody()
        {
            SuspendLayout();
            ClearBody();
            bShots.Font = tab == 0 ? fBold : fNormal;
            bClips.Font = tab == 1 ? fBold : fNormal;

            int contentH = tab == 0 ? BuildShots() : BuildClips();

            // Never taller than the screen: scroll instead (handy on small laptops).
            var wa = Screen.FromPoint(IsHandleCreated ? new Point(Left + Width / 2, Top + 10) : Cursor.Position).WorkingArea;
            int chrome = D(M + 28 + 8) + D(8 + 30 + 10) + SystemInformation.ToolWindowCaptionHeight + 2 * SystemInformation.FixedFrameBorderSize.Height + D(8);
            int maxBody = Math.Max(D(200), wa.Height - chrome);
            body.AutoScroll = false;
            if (contentH > maxBody)
            {
                body.Size = new Size(D(W) + SystemInformation.VerticalScrollBarWidth, maxBody);
                body.AutoScroll = true;
            }
            else body.Size = new Size(D(W), contentH);

            status.Location = new Point(D(M), body.Bottom + D(8));
            status.Size = new Size(body.Width, D(30));
            status.Text = Hint();
            ClientSize = new Size(body.Right + D(M), status.Bottom + D(10));
            ResumeLayout();
            if (IsHandleCreated) KeepOnScreen();
        }

        // ---------------------------------------------------- screenshots view
        int BuildShots()
        {
            int total;
            var all = Shots.List(Settings.ShotsDir, out total);
            int per = Math.Max(1, Settings.PerPage);
            int maxPage = total == 0 ? 0 : (total - 1) / per;
            if (page > maxPage) page = maxPage;
            int first = page * per;
            var slice = all.Skip(first).Take(per).ToList();
            all = null;

            var info = new Label
            {
                Text = total == 0 ? "No screenshots yet" : string.Format("{0}–{1} of {2}  (newest first)", first + 1, first + slice.Count, total),
                Location = new Point(0, 0), Size = new Size(D(W - 150), D(24)), TextAlign = ContentAlignment.MiddleLeft, Font = fSmall
            };
            var bNew = Btn("‹ Newer", D(W - 144), 0, 46, 24);
            var bOld = Btn("Older ›", D(W - 96), 0, 46, 24);
            var bDir = Btn("Folder", D(W - 48), 0, 48, 24);
            bNew.Font = bOld.Font = bDir.Font = fSmall;
            bNew.Enabled = page > 0;
            bOld.Enabled = page < maxPage;
            bNew.Click += (s, e) => { page--; BuildBody(); StartThumbLoader(); };
            bOld.Click += (s, e) => { page++; BuildBody(); StartThumbLoader(); };
            bDir.Click += (s, e) => App.OpenFolder(Settings.ShotsDir);
            tip.SetToolTip(bDir, Settings.ShotsDir);
            body.Controls.AddRange(new Control[] { info, bNew, bOld, bDir });

            int y0 = 24 + 8;
            if (total == 0)
            {
                body.Controls.Add(new Label
                {
                    Text = "No pictures found in:\n" + Settings.ShotsDir +
                           "\n\nTake a screenshot (Win+Shift+S or PrtScn), or\nright-click the SnapClip tray icon →\n\"Change screenshots folder…\"",
                    TextAlign = ContentAlignment.MiddleCenter, BorderStyle = BorderStyle.FixedSingle,
                    Location = new Point(0, D(y0)), Size = new Size(D(W), D(140))
                });
                return D(y0 + 140);
            }

            var pics = new List<PictureBox>();
            int rowH = TH + 22;
            for (int i = 0; i < slice.Count; i++)
            {
                int col = i % 2, row = i / 2;
                int x = col * (TW + GAP), y = y0 + row * rowH;
                string path = slice[i].FullName;
                var pb = new PictureBox
                {
                    Location = new Point(D(x), D(y)), Size = new Size(D(TW), D(TH)),
                    SizeMode = PictureBoxSizeMode.CenterImage, BackColor = PaperDark,
                    Cursor = Cursors.Hand, Tag = path, ContextMenuStrip = picMenu
                };
                WirePicture(pb);
                tip.SetToolTip(pb, Path.GetFileName(path));
                var lbl = new Label
                {
                    Text = "#" + (first + i + 1) + "   " + Stamp(slice[i].LastWriteTime),
                    Location = new Point(D(x), D(y + TH + 2)), Size = new Size(D(TW), D(17)),
                    TextAlign = ContentAlignment.TopCenter, Font = fSmall, Tag = path, ContextMenuStrip = picMenu
                };
                body.Controls.Add(pb);
                body.Controls.Add(lbl);
                pics.Add(pb);
            }
            pendingPics = pics;
            return D(y0 + ((slice.Count + 1) / 2) * rowH);
        }

        // Thumbnails are made one by one on a low-priority thread, so the board
        // appears instantly and only ~10 small images ever sit in memory.
        void StartThumbLoader()
        {
            var pics = pendingPics;
            pendingPics = null;
            if (pics == null || !IsHandleCreated) { pendingPics = pics; return; }
            int myGen = gen, tw = D(TW), th = D(TH);
            var paths = pics.Select(p => (string)p.Tag).ToList();
            var t = new Thread(() =>
            {
                for (int i = 0; i < paths.Count; i++)
                {
                    if (closing || myGen != gen) return;
                    var bmp = Shots.Thumb(paths[i], tw, th);
                    if (bmp == null) continue;
                    int idx = i;
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (closing || myGen != gen || pics[idx].IsDisposed) { bmp.Dispose(); return; }
                            pics[idx].Image = bmp;
                        });
                    }
                    catch { bmp.Dispose(); return; }
                }
            });
            t.IsBackground = true;
            t.Priority = ThreadPriority.BelowNormal;
            t.Start();
        }

        void WirePicture(PictureBox pb)
        {
            pb.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) { dragStart = e.Location; dragged = false; } };
            pb.MouseMove += (s, e) =>
            {
                if (e.Button != MouseButtons.Left || dragStart == null) return;
                var ds = SystemInformation.DragSize;
                if (Math.Abs(e.X - dragStart.Value.X) > ds.Width || Math.Abs(e.Y - dragStart.Value.Y) > ds.Height)
                {
                    dragStart = null; dragged = true;
                    var data = new DataObject(DataFormats.FileDrop, new string[] { (string)pb.Tag });
                    pb.DoDragDrop(data, DragDropEffects.Copy);
                }
            };
            pb.MouseUp += (s, e) => { dragStart = null; };
            pb.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left && !dragged) CopyShot((string)pb.Tag); };
            pb.DoubleClick += (s, e) => OpenFile((string)pb.Tag);
        }

        string MenuPath()
        {
            var c = picMenu.SourceControl;
            return c == null ? null : c.Tag as string;
        }

        void CopyShot(string path)
        {
            if (path == null) return;
            SetStatus(Shots.CopyImage(path) ? "Copied ✓  Ctrl+V to paste the picture anywhere" : "Couldn't copy that picture");
        }

        void CopyAsFile(string path)
        {
            if (path == null) return;
            try { Clipboard.SetFileDropList(new StringCollection { path }); SetStatus("File copied ✓  paste it into a folder, chat or upload box"); }
            catch (Exception ex) { Program.Log(ex); }
        }

        static void OpenFile(string path)
        {
            if (path == null) return;
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
        }

        static void ShowInFolder(string path)
        {
            if (path == null) return;
            try { Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }
        }

        static string Stamp(DateTime t)
        {
            return t.Date == DateTime.Today ? t.ToString("HH:mm:ss") : t.ToString("d MMM, HH:mm:ss");
        }

        // ------------------------------------------------------ clipboard view
        int BuildClips()
        {
            int y = 0;
            search = new TextBox { Location = new Point(0, y), Width = D(W), BackColor = Color.White };
            body.Controls.Add(search);
            Native.SendMessage(search.Handle, 0x1501, new IntPtr(1), "Search what you copied…");
            search.TextChanged += (s, e) => FillList();
            search.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { CopySelected(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Down && lv.Items.Count > 0) { lv.Focus(); e.Handled = true; }
            };
            y = search.Bottom + D(6);

            lv = new ListView
            {
                View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable, BackColor = PaperLight,
                Location = new Point(0, y), Size = new Size(D(W), D(200)), ContextMenuStrip = clipMenu
            };
            lv.Columns.Add("When", D(74));
            lv.Columns.Add("Text", D(W) - D(78) - SystemInformation.VerticalScrollBarWidth);
            lv.SelectedIndexChanged += (s, e) => ShowSelected();
            lv.ItemActivate += (s, e) => CopySelected();
            lv.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; } };
            body.Controls.Add(lv);
            y = lv.Bottom + D(6);

            preview = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = true,
                MaxLength = int.MaxValue, BackColor = PaperLight,
                Location = new Point(0, y), Size = new Size(D(W), D(130))
            };
            body.Controls.Add(preview);
            y = preview.Bottom + D(6);

            var bCopy = Btn("Copy", 0, y, 78, 26);
            var bDel = Btn("Delete", D(84), y, 70, 26);
            clearBtn = Btn("Clear all", D(160), y, 74, 26);
            pauseBox = new CheckBox { Text = "Pause", Location = new Point(D(244), y + D(4)), Size = new Size(D(W - 244), D(20)), Checked = app.Paused };
            bCopy.Click += (s, e) => CopySelected();
            bDel.Click += (s, e) => DeleteSelected();
            clearBtn.Click += (s, e) => ClearAll();
            pauseBox.CheckedChanged += (s, e) => { if (pauseBox.Checked != app.Paused) app.SetPaused(pauseBox.Checked); };
            tip.SetToolTip(pauseBox, "Stop recording what you copy (e.g. before copying passwords)");
            body.Controls.AddRange(new Control[] { bCopy, bDel, clearBtn, pauseBox });

            clips = ClipStore.Read();
            FillList();
            return y + D(26);
        }

        void FillList()
        {
            if (lv == null) return;
            string q = search.Text;
            lv.BeginUpdate();
            lv.Items.Clear();
            view.Clear();
            foreach (var c in clips)
            {
                if (q.Length > 0 && c.Text.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                view.Add(c);
                lv.Items.Add(new ListViewItem(new string[] { NiceTime(c.Time), PreviewLine(c.Text) }));
            }
            lv.EndUpdate();
            if (view.Count > 0)
            {
                lv.Items[0].Selected = true;
                lv.Items[0].Focused = true;
                lv.EnsureVisible(0);
                ShowSelected();
            }
            else preview.Text = clips.Count == 0
                ? "Nothing copied yet.\r\n\r\nAnything you copy or cut from now on shows up here, and stays here even after a crash or restart."
                : "No matches.";
        }

        int SelectedIndex() { return lv != null && lv.SelectedIndices.Count > 0 ? lv.SelectedIndices[0] : -1; }

        void ShowSelected()
        {
            int i = SelectedIndex();
            if (i >= 0 && i < view.Count) preview.Text = view[i].Text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        void CopySelected()
        {
            int i = SelectedIndex();
            if (i < 0 || i >= view.Count) return;
            var c = view[i];
            clips.Remove(c);
            clips.Insert(0, new Clip { Time = ClipStore.Now(), Text = c.Text });   // move to top
            ClipStore.Write(clips);
            app.LastClip = c.Text;    // so it isn't recorded twice
            app.SetClipboardText(c.Text);
            FillList();
            SetStatus("Copied ✓  Ctrl+V to paste");
        }

        void DeleteSelected()
        {
            int i = SelectedIndex();
            if (i < 0 || i >= view.Count) return;
            clips.Remove(view[i]);
            ClipStore.Write(clips);
            app.LastClip = clips.Count > 0 ? clips[0].Text : "";
            FillList();
            if (view.Count > 0)
            {
                int j = Math.Min(i, view.Count - 1);
                lv.Items[j].Selected = true; lv.Items[j].Focused = true; lv.EnsureVisible(j);
            }
            SetStatus("Deleted");
        }

        void ClearAll()
        {
            if (!clearArmed)   // click twice to confirm, no pop-up
            {
                clearArmed = true;
                clearBtn.Text = "Sure?";
                clearTimer.Stop(); clearTimer.Start();
                return;
            }
            clips.Clear();
            ClipStore.Write(clips);
            app.LastClip = "";
            DisarmClear();
            FillList();
            SetStatus("History cleared");
        }

        void DisarmClear()
        {
            clearTimer.Stop();
            clearArmed = false;
            if (clearBtn != null && !clearBtn.IsDisposed) clearBtn.Text = "Clear all";
        }

        public void SyncPause()
        {
            if (pauseBox != null && !pauseBox.IsDisposed && pauseBox.Checked != app.Paused) pauseBox.Checked = app.Paused;
            SetStatus(app.Paused ? "Clipboard recording paused" : "Clipboard recording on");
        }

        public void OnNewClip(Clip c)
        {
            if (tab != 1 || lv == null || IsDisposed) return;
            clips.Insert(0, c);
            if (clips.Count > Settings.MaxClips) clips.RemoveAt(clips.Count - 1);
            FillList();
        }

        static string NiceTime(string t)
        {
            DateTime d;
            if (!DateTime.TryParseExact(t, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return t;
            return d.Date == DateTime.Today ? d.ToString("HH:mm:ss") : d.ToString("d MMM HH:mm");
        }

        static string PreviewLine(string text)
        {
            var s = text.Length > 160 ? text.Substring(0, 160) : text;
            return s.Replace("\r\n", " ⏎ ").Replace("\n", " ⏎ ").Replace("\r", " ").Replace("\t", " ");
        }

        // ------------------------------------------------------------ keyboard
        void OnKey(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                if (tab == 1 && search != null && search.Focused && search.Text.Length > 0) search.Text = "";
                else Close();
                e.Handled = true; e.SuppressKeyPress = true;
            }
            else if (e.Control && e.KeyCode == Keys.F && tab == 1 && search != null)
            {
                search.Focus(); search.SelectAll(); e.Handled = true; e.SuppressKeyPress = true;
            }
            else if (e.Control && e.KeyCode == Keys.Tab)
            {
                SwitchTab(tab == 0 ? 1 : 0); e.Handled = true;
            }
        }
    }
}
