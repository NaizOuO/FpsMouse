using System;
using System.Runtime.InteropServices;

namespace FpsMouse
{
    static class Native
    {
        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct MouseHook { public Point Pt; public uint Data, Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] public struct KeyHook { public uint Vk, Scan, Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] public struct MouseInput { public int Dx, Dy; public uint Data, Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] public struct Input { public uint Type; public MouseInput Mouse; }
        [StructLayout(LayoutKind.Sequential)] public struct RawDevice { public ushort Page, Usage; public uint Flags; public IntPtr Window; }
        [StructLayout(LayoutKind.Sequential)] public struct CursorInfo { public int Size; public uint Flags; public IntPtr Cursor; public Point Pt; }

        [DllImport("user32", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32", SetLastError = true)] public static extern uint SendInput(uint n, Input[] inputs, int size);
        [DllImport("user32")] public static extern bool GetCursorPos(out Point p);
        [DllImport("user32")] public static extern bool GetCursorInfo(ref CursorInfo info);
        [DllImport("user32", SetLastError = true)] public static extern bool RegisterRawInputDevices(RawDevice[] d, uint n, uint size);
        [DllImport("user32")] public static extern uint GetRawInputData(IntPtr raw, uint cmd, byte[] data, ref uint size, uint header);
        [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] public static extern uint GetWindowThreadProcessId(IntPtr w, out int pid);
        [DllImport("user32")] public static extern bool GetWindowRect(IntPtr w, out Rect r);
        [DllImport("user32")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32")] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32")] public static extern bool CloseDesktop(IntPtr d);
        [DllImport("user32")] public static extern bool SetProcessDPIAware();
        [DllImport("winmm")] public static extern uint timeBeginPeriod(uint ms);

        // Marks input we generate ourselves so our own hook never captures it again.
        public static readonly IntPtr Signature = (IntPtr)0x46504D31;

        public static bool CursorHidden()
        {
            CursorInfo i = new CursorInfo();
            i.Size = Marshal.SizeOf(typeof(CursorInfo));
            return GetCursorInfo(ref i) && i.Flags == 0; // 1 = showing, 2 = suppressed by touch
        }

        // The lock screen, UAC and Ctrl+Alt+Del live on a desktop we cannot open.
        public static bool SecureDesktop()
        {
            IntPtr d = OpenInputDesktop(0, false, 1);
            if (d == IntPtr.Zero) return true;
            CloseDesktop(d);
            return false;
        }
    }

    sealed class SystemInjector : IInjector
    {
        static readonly uint[] Down = { 0x2, 0x8, 0x20, 0x80, 0x80 };
        static readonly uint[] Up = { 0x4, 0x10, 0x40, 0x100, 0x100 };

        static void Send(int dx, int dy, uint data, uint flags)
        {
            Native.Input[] i = new Native.Input[1];
            i[0].Mouse.Dx = dx; i[0].Mouse.Dy = dy;
            i[0].Mouse.Data = data; i[0].Mouse.Flags = flags;
            i[0].Mouse.Extra = Native.Signature;
            Native.SendInput(1, i, Marshal.SizeOf(typeof(Native.Input)));
        }

        public void Move(int dx, int dy) { Send(dx, dy, 0, 0x1 | 0x2000); } // relative, no coalescing
        public void Button(int i, bool down) { Send(0, 0, i < 3 ? 0u : (uint)(i - 2), down ? Down[i] : Up[i]); }
        public void Wheel(int delta, bool horizontal) { Send(0, 0, unchecked((uint)delta), horizontal ? 0x1000u : 0x800u); }
    }
}
