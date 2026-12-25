using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("FpsMouse")]
[assembly: AssemblyProduct("FpsMouse")]
[assembly: AssemblyVersion("2.0.0.0")]

namespace FpsMouse
{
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
                if (!first) { MessageBox.Show("FpsMouse 已經在執行，請先在右下角系統匣把它結束。", "FpsMouse"); return; }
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
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Dictionary<Color, Icon> icons = new Dictionary<Color, Icon>();
        readonly Toast toast = new Toast();
        readonly Label status;
        readonly Steer steer;
        readonly Capture capture;
        bool quitting;

        public MainForm(Config config)
        {
            Text = "FpsMouse 2（只裝筆電）";
            Font = new Font("Microsoft JhengHei UI", 10f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            float f; using (Graphics g = CreateGraphics()) f = g.DpiX / 96f;
            ClientSize = new Size((int)(460 * f), (int)(250 * f));
            status = AddLabel("", 20, 40, 14f, Color.Gray, f);
            AddLabel("1. DeskIn 連上主機，切成全螢幕\n2. 進到遊戲、可以轉視角時，按 F8 開啟\n3. 要用游標（背包、選單）時，再按 F8 關閉\n\n視角自己飄：開啟時按 Ctrl+Alt+方向鍵微調\n滑鼠卡住：按 Ctrl+Alt+Del 一定會放開", 72, 150, 10f, Color.Black, f);

            tray.MouseDoubleClick += delegate { Reveal(); };
            tray.ContextMenuStrip = new ContextMenuStrip();
            tray.ContextMenuStrip.Items.Add("x"); // Opening does not fire for an empty menu
            tray.ContextMenuStrip.Opening += delegate { BuildMenu(); };

            Log.Write("start " + Assembly.GetExecutingAssembly().GetName().Version + ", screen " + Screen.PrimaryScreen.Bounds.Width + "x" + Screen.PrimaryScreen.Bounds.Height + ", scaling " + (int)(f * 100) + "%");
            steer = new Steer(new SystemPointer(), true);
            capture = new Capture(steer, new DeskInWindow(config.Target), config);
            capture.Notice += delegate(string s) { try { BeginInvoke((Action)delegate { toast.Say(s); }); } catch (InvalidOperationException) { } };
            capture.Nudged += delegate { try { BeginInvoke((Action)config.Save); } catch (InvalidOperationException) { } };
            timer.Interval = 250;
            timer.Tick += delegate { Tick(); };
            timer.Start();
            Tick();
            tray.Visible = true;
        }

        void Reveal() { Show(); WindowState = FormWindowState.Normal; Activate(); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                toast.Say("FpsMouse 會繼續在系統匣執行");
                return;
            }
            capture.Dispose();
            steer.Dispose();
            tray.Visible = false;
            base.OnFormClosing(e);
        }

        Label AddLabel(string text, int y, int h, float size, Color color, float f)
        {
            Label l = new Label();
            l.Text = text; l.ForeColor = color; l.Font = new Font(Font.FontFamily, size);
            l.SetBounds((int)(24 * f), (int)(y * f), (int)(412 * f), (int)(h * f));
            Controls.Add(l);
            return l;
        }

        void Tick()
        {
            string s = capture.Capturing ? "遊戲滑鼠：開" : capture.On ? "遊戲滑鼠：開（等待 DeskIn 視窗）" : "遊戲滑鼠：關";
            Color c = capture.Capturing ? Color.SeaGreen : capture.On ? Color.SteelBlue : Color.Gray;
            if (status.Text == s && tray.Icon != null) return;
            status.Text = s; status.ForeColor = c;
            tray.Text = "FpsMouse\n" + s;
            tray.Icon = Dot(c);
        }

        void BuildMenu()
        {
            ToolStripItemCollection m = tray.ContextMenuStrip.Items;
            m.Clear();
            m.Add("開啟視窗", null, delegate { Reveal(); });
            ToolStripMenuItem auto = new ToolStripMenuItem("開機時自動執行");
            auto.Checked = AutoStart;
            auto.Click += delegate { AutoStart = !AutoStart; };
            m.Add(auto);
            m.Add("結束", null, delegate { quitting = true; Close(); Application.Exit(); });
        }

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
