using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace FpsMouse
{
    enum Mode { Auto, On, Off }

    // Laptop side: while a game on the PC holds the cursor, keeps mouse events away from
    // DeskIn and sends the raw movement over our own link instead.
    // Everything here runs on one dedicated thread so the UI can never delay the mouse.
    sealed class Capture : NativeWindow, IDisposable
    {
        const int WhKeyboard = 13, WhMouse = 14, WmInput = 0xFF;
        const uint HeaderSize = 24;

        readonly ClientLink link;
        readonly Func<bool> targetInFront;
        readonly Native.HookProc mouseProc, keyProc;
        readonly byte[] raw = new byte[128];
        ApplicationContext context;
        IntPtr mouseHook, keyHook;
        bool capturing, ctrl, alt, eatG;
        int rawCount, hookCount;
        uint targetSince, hookedAt;
        volatile int mode = (int)Mode.Auto;

        public event Action<string> Notice; // raised on the capture thread

        public Capture(ClientLink link, Func<bool> targetInFront)
        {
            this.link = link;
            this.targetInFront = targetInFront;
            mouseProc = OnMouse; keyProc = OnKey;
            ManualResetEvent ready = new ManualResetEvent(false);
            Thread t = new Thread(delegate()
            {
                CreateHandle(new CreateParams());
                context = new ApplicationContext();
                System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
                timer.Interval = 15;
                timer.Tick += delegate { Evaluate(); };
                timer.Start();
                ready.Set();
                Application.Run(context);
                timer.Dispose();
                Stop();
                Unhook(ref keyHook);
                DestroyHandle();
            });
            t.IsBackground = true;
            t.Priority = ThreadPriority.Highest;
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            ready.WaitOne();
        }

        public Mode Mode { get { return (Mode)mode; } set { mode = (int)value; } }
        public bool Capturing { get { return capturing; } }

        void Evaluate()
        {
            uint now = Proto.Now;
            if (Native.SecureDesktop())
            {
                // Ctrl+Alt+Del doubles as a guaranteed way out.
                if (capturing) { Stop(); Mode = Mode.Off; Say("已關閉遊戲滑鼠"); }
                targetSince = 0; ctrl = alt = false;
                return;
            }
            bool target = targetInFront();
            if (!target) { targetSince = 0; ctrl = alt = false; Unhook(ref keyHook); }
            else if (targetSince == 0) { targetSince = now; hookedAt = 0; }

            // The newest hook is called first. DeskIn may add its own when it gains focus,
            // so ours are renewed shortly afterwards and then every few seconds.
            if (target && now - targetSince > 300 && (hookedAt == 0 || now - hookedAt > 3000))
            {
                hookedAt = now;
                Renew(ref keyHook, WhKeyboard, keyProc);
                if (capturing) Renew(ref mouseHook, WhMouse, mouseProc);
            }

            bool want = target && link.Connected && (Mode == Mode.On || (Mode == Mode.Auto && link.HostHidden));
            if (want && !capturing && !AnyButtonDown()) Start();
            else if (!want && capturing) Stop();
        }

        static bool AnyButtonDown()
        {
            foreach (int vk in new int[] { 1, 2, 4, 5, 6 })
                if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0) return true;
            return false;
        }

        void Start()
        {
            rawCount = hookCount = 0;
            RegisterRaw(0x100, Handle); // RIDEV_INPUTSINK: deliver even though DeskIn has focus
            Renew(ref mouseHook, WhMouse, mouseProc);
            if (mouseHook == IntPtr.Zero) { RegisterRaw(1, IntPtr.Zero); return; }
            link.Active = true;
            capturing = true;
        }

        void Stop()
        {
            if (!capturing) return;
            capturing = false;
            Unhook(ref mouseHook);
            RegisterRaw(1, IntPtr.Zero); // RIDEV_REMOVE
            link.Active = false;
        }

        static void RegisterRaw(uint flags, IntPtr window)
        {
            Native.RawDevice[] d = new Native.RawDevice[1];
            d[0].Page = 1; d[0].Usage = 2; d[0].Flags = flags; d[0].Window = window;
            Native.RegisterRawInputDevices(d, 1, (uint)Marshal.SizeOf(typeof(Native.RawDevice)));
        }

        static void Renew(ref IntPtr hook, int id, Native.HookProc proc)
        {
            IntPtr fresh = Native.SetWindowsHookEx(id, proc, Native.GetModuleHandle(null), 0);
            if (fresh == IntPtr.Zero) return;
            Unhook(ref hook);
            hook = fresh;
        }

        static void Unhook(ref IntPtr hook)
        {
            if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmInput && capturing)
            {
                uint size = (uint)raw.Length;
                uint got = Native.GetRawInputData(m.LParam, 0x10000003, raw, ref size, HeaderSize);
                // Header, then RAWMOUSE: flags at +0, extra info at +20, movement at +12 and +16.
                if (got != uint.MaxValue && got >= 48 && BitConverter.ToUInt32(raw, 0) == 0
                    && (BitConverter.ToUInt16(raw, 24) & 1) == 0
                    && BitConverter.ToUInt32(raw, 44) != (uint)(int)Native.Signature)
                {
                    int dx = BitConverter.ToInt32(raw, 36), dy = BitConverter.ToInt32(raw, 40);
                    if (dx != 0 || dy != 0) { rawCount++; link.Move(dx, dy); }
                }
            }
            base.WndProc(ref m);
        }

        IntPtr OnMouse(int code, IntPtr w, IntPtr l)
        {
            if (code < 0 || !capturing) return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
            Native.MouseHook m = (Native.MouseHook)Marshal.PtrToStructure(l, typeof(Native.MouseHook));
            if (m.Extra == Native.Signature) return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
            int hi = (short)(m.Data >> 16);
            switch ((int)w)
            {
                case 0x200:
                    // Some touchpads and virtual mice produce no relative raw input; then the
                    // distance the cursor would have moved is the next best thing.
                    if (rawCount == 0 && ++hookCount > 8)
                    {
                        Native.Point p;
                        Native.GetCursorPos(out p);
                        link.Move(m.Pt.X - p.X, m.Pt.Y - p.Y);
                    }
                    break;
                case 0x201: link.Button(0, true); break;
                case 0x202: link.Button(0, false); break;
                case 0x204: link.Button(1, true); break;
                case 0x205: link.Button(1, false); break;
                case 0x207: link.Button(2, true); break;
                case 0x208: link.Button(2, false); break;
                case 0x20B: link.Button(hi == 2 ? 4 : 3, true); break;
                case 0x20C: link.Button(hi == 2 ? 4 : 3, false); break;
                case 0x20A: link.Wheel(hi, false); break;
                case 0x20E: link.Wheel(hi, true); break;
            }
            return (IntPtr)1; // swallowed: DeskIn never sees it
        }

        IntPtr OnKey(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                // Only Ctrl, Alt and G are looked at, and nothing is stored or sent.
                Native.KeyHook k = (Native.KeyHook)Marshal.PtrToStructure(l, typeof(Native.KeyHook));
                bool isDown = (int)w == 0x100 || (int)w == 0x104;
                if (k.Vk == 0xA2 || k.Vk == 0xA3 || k.Vk == 0x11) ctrl = isDown;
                else if (k.Vk == 0xA4 || k.Vk == 0xA5 || k.Vk == 0x12) alt = isDown;
                else if (k.Vk == 'G')
                {
                    if (isDown && ctrl && alt) { if (!eatG) { eatG = true; Toggle(); } return (IntPtr)1; }
                    if (!isDown && eatG) { eatG = false; return (IntPtr)1; }
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        }

        void Toggle()
        {
            if (capturing) { Mode = Mode.Off; Stop(); Say("遊戲滑鼠：關閉"); }
            else if (Mode == Mode.Off) { Mode = Mode.Auto; Say("遊戲滑鼠：自動"); }
            else if (Mode == Mode.Auto) { Mode = Mode.On; Say(link.Connected ? "遊戲滑鼠：強制開啟" : "強制開啟，但還沒連上主機"); }
            else { Mode = Mode.Off; Say("遊戲滑鼠：關閉"); }
        }

        void Say(string s) { Action<string> n = Notice; if (n != null) n(s); }

        public void Dispose() { if (context != null) context.ExitThread(); }
    }

    // True while the named program is in front and the cursor is over its window.
    sealed class ForegroundWatch
    {
        readonly string process;
        int lastPid; bool lastMatch;
        public ForegroundWatch(string process) { this.process = process; }

        public bool InFront()
        {
            IntPtr w = Native.GetForegroundWindow();
            if (w == IntPtr.Zero) return false;
            int pid;
            Native.GetWindowThreadProcessId(w, out pid);
            if (pid != lastPid)
            {
                lastPid = pid;
                try { using (Process p = Process.GetProcessById(pid)) lastMatch = p.ProcessName.Equals(process, StringComparison.OrdinalIgnoreCase); }
                catch (Exception) { lastMatch = false; }
            }
            if (!lastMatch) return false;
            Native.Rect r; Native.Point c;
            return Native.GetWindowRect(w, out r) && Native.GetCursorPos(out c)
                && c.X >= r.Left && c.X < r.Right && c.Y >= r.Top && c.Y < r.Bottom;
        }
    }
}
