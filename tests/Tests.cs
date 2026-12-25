using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace FpsMouse
{
    // Usage: Tests.exe         logic only, does not touch the mouse
    //        Tests.exe --live  also takes over the real mouse for a few seconds
    static class Tests
    {
        // Behaves like DeskIn feeding a game that locks the cursor: only position changes are
        // sent, a click repeats the position, and the game turns by the distance from the middle.
        sealed class FakeGame : IPointer
        {
            public const int Cx = 960, Cy = 600;
            public int X, Y, Clicks, Wheel_, Events, ClickDrift; public bool Down; int px = Cx, py = Cy;
            public int Error; // up to this many pixels off, like the real thing
            readonly Random rnd = new Random(3);
            public Native.Point MoveTo(int x, int y)
            {
                if (Error > 0) { x += rnd.Next(-Error, 1); y += rnd.Next(-Error, 1); }
                Native.Point p; p.X = x; p.Y = y;
                if (x == px && y == py) return p;
                px = x; py = y; Events++; X += x - Cx; Y += y - Cy;
                return p;
            }
            public void Button(int i, bool down) { if (down) Clicks++; Down = down; ClickDrift += Math.Abs(px - Cx) + Math.Abs(py - Cy); X += px - Cx; Y += py - Cy; }
            public void Wheel(int d, bool h) { Wheel_ += d; }
        }

        static int failed;
        static void Check(string name, bool ok, string detail) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + (detail == "" ? "" : "  [" + detail + "]")); if (!ok) failed++; }

        static void Drain(Steer s) { for (int i = 0; i < 40; i++) s.Step(); }

        [STAThread]
        static int Main(string[] args)
        {
            Native.SetProcessDPIAware(); Native.timeBeginPeriod(1);
            FakeGame g = new FakeGame(); Steer s = new Steer(g, false);
            s.Place(FakeGame.Cx, FakeGame.Cy, 800, 450, 1);
            s.Move(50, 50); s.Step(); Check("nothing happens while off", g.Events == 0, "");
            s.Start(); Drain(s);
            Random r = new Random(5); int x = 0, y = 0, clicks = 0;
            for (int i = 0; i < 5000; i++)
            {
                int dx = r.Next(-30, 31), dy = r.Next(-30, 31); x += dx; y += dy; s.Move(dx, dy);
                if (i % 50 == 0) { s.Button(0, true); s.Button(0, false); clicks++; }
                if (r.Next(3) == 0) s.Step();
            }
            Drain(s);
            Check("random movement with clicks arrives exactly", g.X == x && g.Y == y, "sent " + x + "," + y + " got " + g.X + "," + g.Y);
            Check("clicks arrive and never move the view", g.Clicks == clicks && !g.Down && g.ClickDrift == 0, clicks + " clicks");
            g.X = g.Y = 0; for (int i = 0; i < 300; i++) { s.Move(1, 0); s.Step(); } Drain(s);
            Check("slow steady movement is not lost", g.X == 300 && g.Y == 0, "got " + g.X);
            g.X = 0; s.Move(5000, 0); Drain(s); Check("a very fast flick is spread out, not lost", g.X == 5000, "got " + g.X);
            int e = g.Events; g.X = g.Y = 0; Drain(s); Check("a resting mouse sends nothing", g.Events == e && g.X == 0, "");
            s.Place(FakeGame.Cx, FakeGame.Cy, 800, 450, 0.75); g.X = 0; for (int i = 0; i < 400; i++) { s.Move(1, 0); s.Step(); } Drain(s);
            Check("scaled picture keeps the fractions", Math.Abs(g.X - 300) <= 1, "got " + g.X + " of 300");
            s.Place(FakeGame.Cx, FakeGame.Cy, 800, 450, 1); s.Start(); Drain(s); g.X = g.Y = 0; g.Error = 1; x = 0;
            for (int i = 0; i < 1000; i++) { int d = i % 100 < 60 ? 9 : -7; x += d; s.Move(d, 0); s.Step(); }
            Drain(s); e = g.Events; Drain(s);
            Check("one-pixel placement errors do not add up", Math.Abs(g.X - x) <= 60 && Math.Abs(g.Y) <= 60 && g.Events == e, "expected " + x + ",0 got " + g.X + "," + g.Y);
            if (Array.IndexOf(args, "--live") >= 0) Live();
            Console.WriteLine(failed == 0 ? "ALL PASSED" : failed + " FAILED");
            return failed == 0 ? 0 : 1;
        }

        // A stand-in for DeskIn's window: records the positions and clicks a real program sees.
        sealed class FakeDeskIn : Form
        {
            public int X_, Y_, Moves, Clicks; public bool ClickOff; public Point Mid; Point last;
            public FakeDeskIn()
            {
                FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; TopMost = true; ShowInTaskbar = false;
                Bounds = new Rectangle(200, 150, 960, 600); BackColor = Color.DimGray; Mid = last = new Point(480, 300);
            }
            protected override void OnMouseMove(MouseEventArgs e) { if (e.Location == last) return; last = e.Location; Moves++; X_ += e.X - Mid.X; Y_ += e.Y - Mid.Y; }
            protected override void OnMouseDown(MouseEventArgs e) { Clicks++; if (Math.Abs(e.X - Mid.X) > 1 || Math.Abs(e.Y - Mid.Y) > 1) ClickOff = true; }
            public void Reset() { X_ = Y_ = Moves = Clicks = 0; }
        }
        sealed class FixedWindow : DeskInWindow
        {
            public volatile bool Front = true;
            public FixedWindow(Rectangle r) : base("") { Area.Left = r.Left; Area.Top = r.Top; Area.Right = r.Right; Area.Bottom = r.Bottom; }
            public override bool InFront() { return Front; }
        }

        static void Synthetic(int dx, int dy, uint flags)
        {
            Native.Input[] i = new Native.Input[1]; i[0].Mouse.Dx = dx; i[0].Mouse.Dy = dy; i[0].Mouse.Flags = flags;
            Native.SendInput(1, i, Marshal.SizeOf(typeof(Native.Input)));
        }

        // Notes what Steer asked for, so a loss can be placed before or after it.
        sealed class Tap : IPointer
        {
            readonly IPointer to = new SystemPointer(); readonly Point mid; public int X, Y, N; Point last;
            public Tap(Point mid) { this.mid = last = mid; }
            public Native.Point MoveTo(int x, int y)
            {
                Native.Point q = to.MoveTo(x, y); Point p = new Point(q.X, q.Y);
                if (p != last) { last = p; N++; X += p.X - mid.X; Y += p.Y - mid.Y; }
                return q;
            }
            public void Button(int i, bool d) { to.Button(i, d); }
            public void Wheel(int d, bool h) { to.Wheel(d, h); }
        }

        static void Live()
        {
            Native.Point home; Native.GetCursorPos(out home);
            FakeDeskIn w = null; ManualResetEvent ready = new ManualResetEvent(false);
            Thread ui = new Thread(delegate() { w = new FakeDeskIn(); w.Shown += delegate { ready.Set(); }; Application.Run(w); });
            ui.IsBackground = true; ui.SetApartmentState(ApartmentState.STA); ui.Start(); ready.WaitOne(); Thread.Sleep(150);
            Tap tap = new Tap(new Point(680, 450));
            using (Steer s = new Steer(tap, true))
            {
                FixedWindow f = new FixedWindow(new Rectangle(200, 150, 960, 600));
                using (Capture cap = new Capture(s, f, new Config()))
                {
                    cap.On = true; Thread.Sleep(400); w.Reset(); tap.X = tap.Y = tap.N = 0;
                    Check("live: switches on", cap.Capturing, "");
                    int x = 0, y = 0; Stopwatch t = Stopwatch.StartNew();
                    for (int i = 0; i < 1200; i++)
                    {
                        int dx = i % 200 < 120 ? 6 : -4, dy = i % 90 < 40 ? 3 : -2; x += dx; y += dy;
                        Synthetic(dx, dy, 0x2001); if (i % 150 == 149) { Synthetic(0, 0, 2); Synthetic(0, 0, 4); }
                        Thread.Sleep(1);
                    }
                    long ms = t.ElapsedMilliseconds; Thread.Sleep(300);
                    int ex = x / 2, ey = y / 2; // this window is half as wide as a 1920 screen
                    Check("live: movement is turned into positions", Math.Abs(tap.X - ex) <= 3 && Math.Abs(tap.Y - ey) <= 3, "expected " + ex + "," + ey + " got " + tap.X + "," + tap.Y);
                    Check("live: the window sees those positions", Math.Abs(w.X_ - ex) <= 25 && Math.Abs(w.Y_ - ey) <= 25, "got " + w.X_ + "," + w.Y_ + "; " + w.Moves + " of " + tap.N + " positions in " + ms + " ms");
                    Check("live: clicks land in the middle", w.Clicks == 8 && !w.ClickOff, w.Clicks + " of 8");
                    f.Front = false; Thread.Sleep(150);
                    Check("live: lets go when DeskIn is not in front", !cap.Capturing, "");
                    Native.Point a, b; Native.GetCursorPos(out a); Synthetic(20, 0, 0x2001); Thread.Sleep(60); Native.GetCursorPos(out b);
                    Check("live: normal mouse works again", b.X != a.X, "");
                }
            }
            w.Invoke((Action)delegate { w.Close(); });
            Native.SetCursorPos(home.X, home.Y);
        }
    }
}
