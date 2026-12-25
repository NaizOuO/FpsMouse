using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace FpsMouse
{
    // While switched on and DeskIn is in front, keeps the real mouse away from DeskIn and
    // hands the raw movement to Steer. Runs on its own thread so the UI can never delay it.
    sealed class Capture : NativeWindow, IDisposable
    {
        const int WhKeyboard = 13, WhMouse = 14, WmInput = 0xFF, ToggleKey = 0x77; // F8
        const uint HeaderSize = 24;

        readonly Steer steer;
        readonly DeskInWindow target;
        readonly Config config;
        readonly Native.HookProc mouseProc, keyProc;
        readonly byte[] raw = new byte[128];
        ApplicationContext context;
        IntPtr mouseHook, keyHook;
        bool ctrl, alt;
        volatile bool capturing, on;
        int eaten, rawCount, hookCount, targetSince, hookedAt;
        string cursor = "";

        public event Action<string> Notice; // raised on the capture thread
        public event Action Nudged;

        public Capture(Steer steer, DeskInWindow target, Config config)
        {
            this.steer = steer; this.target = target; this.config = config;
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

        public bool On { get { return on; } set { on = value; } }
        public bool Capturing { get { return capturing; } }

        void Evaluate()
        {
            int now = Environment.TickCount;
            if (Native.SecureDesktop())
            {
                // Ctrl+Alt+Del doubles as a guaranteed way out.
                if (on) { on = false; Stop(); Say("遊戲滑鼠：關"); }
                targetSince = 0; ctrl = alt = false;
                return;
            }
            bool front = target.InFront();
            if (!front) { targetSince = 0; ctrl = alt = false; Unhook(ref keyHook); }
            else
            {
                if (targetSince == 0) { targetSince = now | 1; hookedAt = 0; }
                string c = Native.CursorState();
                if (c != cursor) { cursor = c; Log.Write("cursor " + c + (capturing ? " (game mouse on)" : "")); }
            }

            // The newest hook is called first. DeskIn may add its own when it gains focus,
            // so ours are renewed shortly afterwards and then every few seconds.
            if (front && now - targetSince > 300 && (hookedAt == 0 || now - hookedAt > 3000))
            {
                hookedAt = now | 1;
                Renew(ref keyHook, WhKeyboard, keyProc);
                if (capturing) Renew(ref mouseHook, WhMouse, mouseProc);
            }

            bool want = front && on;
            if (want) Place();
            if (want && !capturing && !AnyButtonDown()) Start();
            else if (!want && capturing) Stop();
        }

        // DeskIn fits the picture inside its window, so both share the same middle.
        void Place()
        {
            Native.Rect r = target.Area;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            double shown = Math.Min(w, h * (double)config.RemoteW / config.RemoteH);
            double picH = shown * config.RemoteH / config.RemoteW;
            steer.Place(r.Left + w / 2 + config.NudgeX, r.Top + h / 2 + config.NudgeY,
                (int)(shown * 0.45), (int)(picH * 0.45), shown / config.RemoteW * config.Speed);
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
            steer.Sent = 0;
            steer.Start();
            capturing = true;
            Native.Rect r = target.Area;
            Log.Write("on: picture area " + (r.Right - r.Left) + "x" + (r.Bottom - r.Top) + " at " + r.Left + "," + r.Top + ", cursor " + Native.CursorState());
        }

        void Stop()
        {
            if (!capturing) return;
            capturing = false;
            Unhook(ref mouseHook);
            RegisterRaw(1, IntPtr.Zero); // RIDEV_REMOVE
            steer.Stop();
            Log.Write("off: " + rawCount + " mouse events in, " + steer.Sent + " positions out" + (rawCount == 0 ? ", hook fallback " + hookCount : ""));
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
                    if (dx != 0 || dy != 0) { rawCount++; steer.Move(dx, dy); }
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
                        steer.Move(m.Pt.X - p.X, m.Pt.Y - p.Y);
                    }
                    break;
                case 0x201: steer.Button(0, true); break;
                case 0x202: steer.Button(0, false); break;
                case 0x204: steer.Button(1, true); break;
                case 0x205: steer.Button(1, false); break;
                case 0x207: steer.Button(2, true); break;
                case 0x208: steer.Button(2, false); break;
                case 0x20B: steer.Button(hi == 2 ? 4 : 3, true); break;
                case 0x20C: steer.Button(hi == 2 ? 4 : 3, false); break;
                case 0x20A: steer.Wheel(hi, false); break;
                case 0x20E: steer.Wheel(hi, true); break;
            }
            return (IntPtr)1; // swallowed: Steer repeats it for DeskIn
        }

        IntPtr OnKey(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                // Only F8, Ctrl, Alt and the arrows are looked at, and nothing is stored or sent.
                Native.KeyHook k = (Native.KeyHook)Marshal.PtrToStructure(l, typeof(Native.KeyHook));
                bool isDown = (int)w == 0x100 || (int)w == 0x104;
                int vk = (int)k.Vk;
                if (vk == 0xA2 || vk == 0xA3 || vk == 0x11) ctrl = isDown;
                else if (vk == 0xA4 || vk == 0xA5 || vk == 0x12) alt = isDown;
                else if (!isDown && eaten == vk) { eaten = 0; return (IntPtr)1; }
                else if (isDown && vk == ToggleKey)
                {
                    if (eaten != vk) { eaten = vk; on = !on; Say(on ? "遊戲滑鼠：開" : "遊戲滑鼠：關"); }
                    return (IntPtr)1;
                }
                else if (isDown && capturing && ctrl && alt && vk >= 0x25 && vk <= 0x28)
                {
                    eaten = vk;
                    if (vk == 0x25) config.NudgeX--; else if (vk == 0x27) config.NudgeX++;
                    else if (vk == 0x26) config.NudgeY--; else config.NudgeY++;
                    Say("中心微調 " + config.NudgeX + ", " + config.NudgeY);
                    Action n = Nudged; if (n != null) n();
                    return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        }

        void Say(string s) { Action<string> n = Notice; if (n != null) n(s); }

        public void Dispose() { if (context != null) context.ExitThread(); }
    }

    // True while the named program is in front and the cursor is over its window.
    class DeskInWindow
    {
        readonly string process;
        int lastPid; bool lastMatch;
        public DeskInWindow(string process) { this.process = process; }
        public Native.Rect Area; // client area in screen pixels

        public virtual bool InFront()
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
            Native.Rect r; Native.Point o = new Native.Point(), c;
            if (!Native.GetClientRect(w, out r) || !Native.ClientToScreen(w, ref o) || !Native.GetCursorPos(out c)) return false;
            r.Left += o.X; r.Right += o.X; r.Top += o.Y; r.Bottom += o.Y;
            Area = r;
            return c.X >= r.Left && c.X < r.Right && c.Y >= r.Top && c.Y < r.Bottom;
        }
    }
}
