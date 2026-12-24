using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("FpsMouse")]
[assembly: AssemblyProduct("FpsMouse")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace FpsMouse
{
    // Settings sit next to the exe. The pairing code is encrypted for this Windows user.
    sealed class Config
    {
        static string FilePath { get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "FpsMouse.ini"); } }
        public string Role = "", Host = "", Code = "", Target = "DeskIn";

        public static Config Load()
        {
            Config c = new Config();
            if (!File.Exists(FilePath)) return c;
            foreach (string line in File.ReadAllLines(FilePath))
            {
                int i = line.IndexOf('=');
                if (i < 0) continue;
                string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                if (k == "role") c.Role = v;
                else if (k == "host") c.Host = v;
                else if (k == "target" && v != "") c.Target = v;
                else if (k == "code")
                {
                    try { c.Code = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(v), null, DataProtectionScope.CurrentUser)); }
                    catch (Exception) { c.Code = ""; } // copied from another PC or user: pair again
                }
            }
            return c;
        }

        public void Save()
        {
            string code = Code == "" ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(Code), null, DataProtectionScope.CurrentUser));
            File.WriteAllLines(FilePath, new string[] { "role=" + Role, "host=" + Host, "target=" + Target, "code=" + code });
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            Native.SetProcessDPIAware();
            Native.timeBeginPeriod(1);
            bool first;
            using (Mutex m = new Mutex(true, "FpsMouse.SingleInstance", out first))
            {
                if (!first)
                {
                    // Restarting as administrator: give the old copy a moment to leave.
                    try { first = m.WaitOne(3000); } catch (AbandonedMutexException) { first = true; }
                    if (!first) { MessageBox.Show("FpsMouse 已經在執行，請看右下角的系統匣圖示。", "FpsMouse"); return; }
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(Config.Load()));
                m.ReleaseMutex();
            }
        }
    }

    sealed class MainForm : Form
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        readonly Config config;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Dictionary<Color, Icon> icons = new Dictionary<Color, Icon>();
        readonly Toast toast = new Toast();
        Label status;
        HostServer server;
        ClientLink link;
        Capture capture;
        IPAddress bound;
        string startError = "";
        bool quitting, startHidden;
        int ticks;

        public MainForm(Config c)
        {
            config = c;
            Text = "FpsMouse";
            Font = new Font("Microsoft JhengHei UI", 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(460, 330);
            BackColor = Color.White;
            tray.Text = "FpsMouse";
            tray.MouseDoubleClick += delegate { Reveal(); };
            tray.ContextMenuStrip = new ContextMenuStrip();
            tray.ContextMenuStrip.Opening += delegate { BuildMenu(); };
            BuildMenu();
            tray.Visible = true;
            startHidden = config.Role != "" && config.Code != "";
            Build();
            timer.Interval = 250;
            timer.Tick += delegate { Tick(); };
            timer.Start();
            Restart();
            IntPtr force = Handle; // so Invoke works while the window stays hidden
        }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden) { startHidden = false; value = false; }
            base.SetVisibleCore(value);
        }

        void Reveal() { Show(); WindowState = FormWindowState.Normal; Activate(); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (config.Role != "") toast.Say("FpsMouse 會繼續在系統匣執行");
                return;
            }
            StopAll();
            tray.Visible = false;
            base.OnFormClosing(e);
        }

        void Quit() { quitting = true; Close(); Application.Exit(); }

        // ---- window contents ----

        Label AddLabel(string text, int y, int h, float size, Color color)
        {
            Label l = new Label();
            l.Text = text; l.SetBounds(24, y, 412, h); l.ForeColor = color;
            l.Font = new Font(Font.FontFamily, size);
            Controls.Add(l);
            return l;
        }

        Button AddButton(string text, int x, int y, int w, int h, Action click)
        {
            Button b = new Button();
            b.Text = text; b.SetBounds(x, y, w, h);
            b.Click += delegate { click(); };
            Controls.Add(b);
            return b;
        }

        void Build()
        {
            SuspendLayout();
            while (Controls.Count > 0) Controls[0].Dispose();
            if (config.Role == "host") BuildHost();
            else if (config.Role == "client") BuildClient();
            else BuildChoice();
            // Controls are laid out at 96 dpi; scale them to the current screen.
            float f = CreateGraphics().DpiX / 96f;
            if (f != 1f) foreach (Control c in Controls)
                c.SetBounds((int)(c.Left * f), (int)(c.Top * f), (int)(c.Width * f), (int)(c.Height * f));
            ClientSize = new Size((int)(460 * f), (int)(330 * f));
            ResumeLayout();
        }

        void BuildChoice()
        {
            AddLabel("這台電腦是哪一台？", 24, 36, 15f, Color.Black);
            AddButton("主機\n（放在家裡、跑遊戲的電腦）", 24, 76, 412, 72, delegate { SetRole("host"); });
            AddButton("筆電\n（帶出門、用 DeskIn 連回去的電腦）", 24, 160, 412, 72, delegate { SetRole("client"); });
            AddLabel("兩台都要開著 Tailscale。", 250, 28, 10f, Color.DimGray);
            status = AddLabel("", 282, 40, 10f, Color.DimGray);
        }

        void BuildHost()
        {
            AddLabel("主機", 20, 34, 15f, Color.Black);
            status = AddLabel("", 58, 48, 10.5f, Color.DimGray);
            AddLabel("在筆電的 FpsMouse 貼上這組配對碼（只需一次）：", 116, 26, 10f, Color.Black);
            TextBox t = new TextBox();
            t.ReadOnly = true; t.SetBounds(24, 146, 412, 28); t.Font = new Font("Consolas", 10.5f);
            t.Text = PairText();
            Controls.Add(t);
            AddButton("複製配對碼", 24, 186, 200, 36, delegate { if (PairText() != "") { Clipboard.SetText(PairText()); toast.Say("已複製配對碼"); } });
            AddButton("換一組新的", 236, 186, 200, 36, delegate
            {
                if (MessageBox.Show("換新之後，筆電要重新配對。確定嗎？", "FpsMouse", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
                config.Code = Proto.NewCode(); config.Save(); Build(); Restart();
            });
            AddLabel("知道配對碼又在你 Tailscale 裡的裝置就能控制滑鼠，別外流。\n關閉視窗後會繼續在右下角系統匣執行。", 240, 60, 9f, Color.DimGray);
        }

        void BuildClient()
        {
            AddLabel("筆電", 20, 34, 15f, Color.Black);
            status = AddLabel("", 58, 48, 10.5f, Color.DimGray);
            AddLabel("貼上主機顯示的配對碼：", 116, 26, 10f, Color.Black);
            TextBox t = new TextBox();
            t.SetBounds(24, 146, 300, 28); t.Font = new Font("Consolas", 10.5f);
            if (config.Code != "") { t.UseSystemPasswordChar = true; t.Text = config.Host + "/" + config.Code; }
            t.Enter += delegate { t.UseSystemPasswordChar = false; t.Clear(); };
            Controls.Add(t);
            AddButton("配對", 336, 144, 100, 32, delegate { Pair(t.Text); });
            AddLabel("平常不用管它：遊戲鎖住滑鼠時會自動接手，回到選單或桌面就交還給 DeskIn。\n\nCtrl+Alt+G：關閉／自動／強制開啟\n滑鼠卡住時：按 Ctrl+Alt+Del 一定會放開", 192, 120, 9.5f, Color.DimGray);
        }

        string PairText() { return bound == null ? "" : bound + "/" + config.Code; }

        void SetRole(string role)
        {
            config.Role = role;
            if (role == "host" && config.Code == "") config.Code = Proto.NewCode();
            if (!TrySave()) { config.Role = ""; return; }
            Build();
            Restart();
        }

        bool TrySave()
        {
            try { config.Save(); return true; }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                MessageBox.Show("無法把設定存在程式旁邊，請把 FpsMouse.exe 移到別的資料夾（例如 文件）再開。\n\n" + e.Message, "FpsMouse");
                return false;
            }
        }

        void Pair(string text)
        {
            string[] p = text.Trim().Split('/');
            IPAddress ip;
            if (p.Length != 2 || !IPAddress.TryParse(p[0], out ip) || p[1].Replace("-", "").Trim().Length != 20)
            {
                MessageBox.Show("配對碼格式不對，應該像這樣：\n100.x.x.x/XXXXX-XXXXX-XXXXX-XXXXX", "FpsMouse");
                return;
            }
            config.Host = ip.ToString();
            config.Code = p[1].Trim().ToUpperInvariant();
            if (!TrySave()) return;
            Build();
            Restart();
        }

        // ---- running parts ----

        void StopAll()
        {
            if (capture != null) capture.Dispose();
            if (link != null) link.Dispose();
            if (server != null) server.Dispose();
            capture = null; link = null; server = null; bound = null;
        }

        void Restart()
        {
            StopAll();
            startError = "";
            if (config.Role == "host") StartHost();
            else if (config.Role == "client" && config.Code != "")
            {
                IPAddress ip;
                if (!IPAddress.TryParse(config.Host, out ip)) return;
                link = new ClientLink(new IPEndPoint(ip, Proto.Port), Proto.KeyFromCode(config.Code));
                capture = new Capture(link, new ForegroundWatch(config.Target).InFront);
                capture.Notice += delegate(string s) { try { BeginInvoke((Action)delegate { toast.Say(s); }); } catch (InvalidOperationException) { } };
            }
            Tick();
        }

        void StartHost()
        {
            if (config.Code == "") { config.Code = Proto.NewCode(); TrySave(); }
            IPAddress ip = TailscaleAddress();
            if (ip == null) { startError = "找不到 Tailscale，請確認它已開啟並連線。"; return; }
            try
            {
                // Bound to the Tailscale address only: not reachable from the LAN or the internet.
                server = new HostServer(new IPEndPoint(ip, Proto.Port), Proto.KeyFromCode(config.Code), new SystemInjector(), Native.CursorHidden);
                bound = ip;
                startError = "";
                Build();
            }
            catch (SocketException e) { startError = "無法開始接收：" + e.Message; }
        }

        static IPAddress TailscaleAddress()
        {
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                if ((n.Name + n.Description).IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) < 0) continue;
                foreach (UnicastIPAddressInformation a in n.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && a.Address.GetAddressBytes()[0] == 100) return a.Address;
            }
            return null;
        }

        void Tick()
        {
            // Tailscale may start after us, or change address.
            if (config.Role == "host" && ++ticks % 20 == 0)
            {
                IPAddress ip = TailscaleAddress();
                if (server == null || (ip != null && !ip.Equals(bound))) { if (server != null) StopAll(); StartHost(); }
            }
            string s; Color c;
            if (config.Role == "host")
            {
                if (server == null) { s = startError; c = Color.IndianRed; }
                else if (!server.Connected) { s = "等待筆電連線…"; c = Color.Gray; }
                else if (server.GameMode) { s = "筆電已連線。遊戲鎖住了游標，由 FpsMouse 控制。"; c = Color.SeaGreen; }
                else { s = "筆電已連線。目前是一般模式，由 DeskIn 控制。"; c = Color.SteelBlue; }
            }
            else if (config.Role == "client")
            {
                if (link == null) { s = "還沒配對。"; c = Color.Gray; }
                else if (!link.Connected) { s = "連不到主機。請確認兩台的 Tailscale 都開著，主機的 FpsMouse 也在執行。"; c = Color.IndianRed; }
                else if (capture.Capturing) { s = "遊戲模式中。延遲 " + link.Ping + " ms"; c = Color.SeaGreen; }
                else { s = "已連上主機，延遲 " + link.Ping + " ms。模式：" + ModeName(capture.Mode); c = Color.SteelBlue; }
            }
            else { s = ""; c = Color.Gray; }
            if (status != null && status.Text != s) { status.Text = s; status.ForeColor = c; }
            string tip = "FpsMouse\n" + s;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 62) + "…" : tip;
            tray.Icon = Dot(c);
        }

        static string ModeName(Mode m) { return m == Mode.Auto ? "自動" : m == Mode.On ? "強制開啟" : "關閉"; }

        Icon Dot(Color c)
        {
            Icon i;
            if (icons.TryGetValue(c, out i)) return i;
            using (Bitmap b = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(b))
                using (SolidBrush fill = new SolidBrush(c))
                using (Pen p = new Pen(Color.White, 3f))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.FillEllipse(fill, 7, 1, 18, 30); // a mouse
                    g.DrawLine(p, 16, 5, 16, 12);
                }
                i = Icon.FromHandle(b.GetHicon());
            }
            icons[c] = i;
            return i;
        }

        // ---- tray menu ----

        void BuildMenu()
        {
            ToolStripItemCollection m = tray.ContextMenuStrip.Items;
            m.Clear();
            m.Add("開啟視窗", null, delegate { Reveal(); });
            if (capture != null)
            {
                m.Add(new ToolStripSeparator());
                foreach (Mode x in new Mode[] { Mode.Auto, Mode.On, Mode.Off })
                {
                    Mode mode = x;
                    ToolStripMenuItem i = new ToolStripMenuItem("遊戲滑鼠：" + ModeName(mode));
                    i.Checked = capture.Mode == mode;
                    i.Click += delegate { capture.Mode = mode; };
                    m.Add(i);
                }
            }
            m.Add(new ToolStripSeparator());
            ToolStripMenuItem auto = new ToolStripMenuItem("開機時自動執行");
            auto.Checked = AutoStart;
            auto.Click += delegate { AutoStart = !AutoStart; };
            m.Add(auto);
            if (config.Role == "host" && !IsAdmin) m.Add("以系統管理員身分重新啟動", null, delegate { Elevate(); });
            if (config.Role != "") m.Add("重新選擇主機／筆電", null, delegate { config.Role = ""; config.Code = ""; config.Host = ""; if (TrySave()) { StopAll(); Build(); Reveal(); } });
            m.Add("結束", null, delegate { Quit(); });
        }

        static bool AutoStart
        {
            get
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && string.Equals(k.GetValue("FpsMouse") as string, "\"" + Application.ExecutablePath + "\"", StringComparison.OrdinalIgnoreCase);
            }
            set
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                    if (value) k.SetValue("FpsMouse", "\"" + Application.ExecutablePath + "\""); else k.DeleteValue("FpsMouse", false);
            }
        }

        static bool IsAdmin
        {
            get { using (WindowsIdentity i = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(i).IsInRole(WindowsBuiltInRole.Administrator); }
        }

        void Elevate()
        {
            ProcessStartInfo p = new ProcessStartInfo(Application.ExecutablePath);
            p.Verb = "runas"; p.UseShellExecute = true;
            try { Process.Start(p); } catch (System.ComponentModel.Win32Exception) { return; } // declined
            Quit();
        }
    }

    // A short message near the top of the screen that never takes focus.
    sealed class Toast : Form
    {
        readonly Label label = new Label();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();

        public Toast()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(32, 32, 36);
            AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
            label.AutoSize = true; label.ForeColor = Color.White;
            label.Padding = new Padding(18, 10, 18, 10);
            label.Font = new Font("Microsoft JhengHei UI", 12f);
            Controls.Add(label);
            timer.Interval = 1500;
            timer.Tick += delegate { timer.Stop(); Hide(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x80 | 0x20 | 0x8; // no activate, tool window, click-through, topmost
                return p;
            }
        }

        public void Say(string s)
        {
            label.Text = s;
            Rectangle r = Screen.FromPoint(Cursor.Position).Bounds;
            Size z = label.PreferredSize;
            Location = new Point(r.Left + (r.Width - z.Width) / 2, r.Top + 60);
            Show();
            timer.Stop(); timer.Start();
        }
    }
}
