using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace FpsMouse
{
    // Usage: Tests.exe         network tests only, does not touch the mouse
    //        Tests.exe --live  also takes over the real mouse for about two seconds
    static class Tests
    {
        sealed class Recorder : IInjector
        {
            public int X, Y, W, H; public int[] Edges = new int[5]; public bool[] Down = new bool[5]; public bool BadEdge;
            public void Move(int dx, int dy) { X += dx; Y += dy; }
            public void Button(int i, bool down) { if (Down[i] == down) BadEdge = true; Down[i] = down; Edges[i]++; }
            public void Wheel(int d, bool h) { if (h) H += d; else W += d; }
        }

        // Sits between the two ends and drops, duplicates and reorders packets.
        sealed class BadNetwork
        {
            public readonly List<byte[]> ToHost = new List<byte[]>();
            public bool Cut; public int Dropped;
            readonly UdpClient a, b; readonly IPEndPoint host; IPEndPoint client; readonly double loss;
            public BadNetwork(int port, int hostPort, double loss)
            {
                this.loss = loss; host = new IPEndPoint(IPAddress.Loopback, hostPort);
                a = Proto.Socket(new IPEndPoint(IPAddress.Loopback, port)); b = Proto.Socket(new IPEndPoint(IPAddress.Loopback, 0));
                Pump(a, true, 1); Pump(b, false, 2);
            }
            void Pump(UdpClient from, bool up, int seed)
            {
                Random r = new Random(seed); byte[] held = null;
                Thread t = new Thread(delegate()
                {
                    while (true)
                    {
                        IPEndPoint ep = new IPEndPoint(IPAddress.Any, 0); byte[] p;
                        try { p = from.Receive(ref ep); } catch (SocketException) { continue; }
                        if (up) { client = ep; lock (ToHost) ToHost.Add(p); }
                        if (Cut || r.NextDouble() < loss) { Dropped++; continue; }
                        if (loss > 0 && held == null && r.NextDouble() < 0.1) { held = p; continue; }
                        Forward(p, up);
                        if (loss > 0 && r.NextDouble() < 0.1) Forward(p, up);
                        if (held != null) { Forward(held, up); held = null; }
                    }
                });
                t.IsBackground = true; t.Start();
            }
            void Forward(byte[] p, bool up) { if (up) b.Send(p, p.Length, host); else a.Send(p, p.Length, client); }
            public void Replay() { byte[][] all; lock (ToHost) all = ToHost.ToArray(); foreach (byte[] p in all) b.Send(p, p.Length, host); }
        }

        static int failed;
        static void Check(string name, bool ok, string detail) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + (detail == "" ? "" : "  [" + detail + "]")); if (!ok) failed++; }
        static bool Wait(Func<bool> f, int ms) { for (int i = 0; i < ms / 10; i++) { if (f()) return true; Thread.Sleep(10); } return f(); }
        static IPEndPoint Local(int port) { return new IPEndPoint(IPAddress.Loopback, port); }

        static int Main(string[] args)
        {
            Native.SetProcessDPIAware(); Native.timeBeginPeriod(1);
            byte[] key = Proto.KeyFromCode("ABCDE-FGHJK-MNPQR-STVWX");
            Check("code ignores case and dashes", BitConverter.ToString(key) == BitConverter.ToString(Proto.KeyFromCode("abcdefghjkmnpqrstvwx")), "");

            Recorder rec = new Recorder(); bool hidden = false;
            HostServer host = new HostServer(Local(47911), key, rec, delegate { return hidden; });
            BadNetwork net = new BadNetwork(47912, 47911, 0.2);
            ClientLink link = new ClientLink(Local(47912), key);
            Check("connects despite 20% packet loss", Wait(delegate { return link.Connected && host.Connected; }, 15000), "");

            link.Move(500, 500); Thread.Sleep(100);
            Check("nothing is sent while inactive", rec.X == 0 && rec.Y == 0, "");

            link.Active = true;
            Random r = new Random(7); int x = 0, y = 0, w = 0, clicks = 0;
            for (int i = 0; i < 2000; i++)
            {
                int dx = r.Next(-40, 41), dy = r.Next(-40, 41); x += dx; y += dy; link.Move(dx, dy);
                if (i % 40 == 0) { link.Button(0, true); link.Button(0, false); clicks++; }
                if (i % 100 == 0) { link.Wheel(-120, false); w -= 120; }
                Thread.Sleep(1);
            }
            Wait(delegate { return rec.X == x && rec.Y == y && rec.Edges[0] == clicks * 2 && rec.W == w; }, 3000);
            Check("no movement lost on a bad network", rec.X == x && rec.Y == y, "sent " + x + "," + y + " got " + rec.X + "," + rec.Y + ", packets dropped " + net.Dropped);
            Check("no click lost or stuck", rec.Edges[0] == clicks * 2 && !rec.Down[0] && !rec.BadEdge, clicks + " clicks, " + rec.Edges[0] + " edges");
            Check("wheel matches", rec.W == w, "");

            hidden = true;
            Check("game mode reaches the laptop", Wait(delegate { return link.HostHidden; }, 3000), "ping " + link.Ping + " ms");
            hidden = false;
            Check("normal mode reaches the laptop", Wait(delegate { return !link.HostHidden; }, 3000), "");

            Thread.Sleep(200); int bx = rec.X, be = rec.Edges[0];
            net.Replay(); Thread.Sleep(400);
            Check("replayed packets are ignored", rec.X == bx && rec.Edges[0] == be, "");

            link.Button(1, true); Wait(delegate { return rec.Down[1]; }, 2000); bool held = rec.Down[1];
            net.Cut = true;
            Check("held button is released when the link drops", held && Wait(delegate { return !rec.Down[1]; }, 3000), "");
            Check("laptop notices the drop", Wait(delegate { return !link.Connected; }, 4000), "");
            net.Cut = false;
            Check("reconnects by itself", Wait(delegate { return link.Connected && host.Connected; }, 15000), "");
            link.Dispose(); Thread.Sleep(1300);

            ClientLink bad = new ClientLink(Local(47911), Proto.KeyFromCode("00000-00000-00000-00000"));
            Check("wrong pairing code is refused", !Wait(delegate { return bad.Connected || host.Connected; }, 2500), "");
            bad.Dispose(); host.Dispose();

            if (Array.IndexOf(args, "--live") >= 0) Live(key);
            Console.WriteLine(failed == 0 ? "ALL PASSED" : failed + " FAILED");
            return failed == 0 ? 0 : 1;
        }

        static void Synthetic(int dx, int dy)
        {
            Native.Input[] i = new Native.Input[1]; i[0].Mouse.Dx = dx; i[0].Mouse.Dy = dy; i[0].Mouse.Flags = 0x2001;
            Native.SendInput(1, i, Marshal.SizeOf(typeof(Native.Input)));
        }

        static void Live(byte[] key)
        {
            Native.Point home, p; Native.GetCursorPos(out home);
            Recorder rec = new Recorder();
            using (HostServer host = new HostServer(Local(47913), key, rec, delegate { return true; }))
            using (ClientLink link = new ClientLink(Local(47913), key))
            using (Capture cap = new Capture(link, delegate { return true; }))
            {
                bool on = Wait(delegate { return cap.Capturing; }, 3000);
                Check("live: capture starts by itself when the game hides the cursor", on, "");
                Native.Point a; Native.GetCursorPos(out a); int x0 = rec.X, y0 = rec.Y;
                for (int i = 0; i < 300; i++) { Synthetic(i % 2 == 0 ? 5 : 3, i % 2 == 0 ? -2 : 1); Thread.Sleep(1); }
                Thread.Sleep(150); Native.GetCursorPos(out p);
                Check("live: every movement captured", rec.X - x0 == 1200 && rec.Y - y0 == -150, "sent 1200,-150 got " + (rec.X - x0) + "," + (rec.Y - y0));
                Check("live: DeskIn would see no movement", p.X == a.X && p.Y == a.Y, "");
                cap.Mode = Mode.Off;
                Check("live: releases on request", Wait(delegate { return !cap.Capturing; }, 1000), "");
            }
            using (HostServer host = new HostServer(Local(47914), key, new SystemInjector(), delegate { return true; }))
            using (ClientLink link = new ClientLink(Local(47914), key))
            {
                Wait(delegate { return link.Connected; }, 3000); link.Active = true;
                Native.Point a, b; Native.GetCursorPos(out a);
                int sx = a.X > 600 ? -1 : 1, sy = a.Y > 400 ? -1 : 1;
                link.Move(60 * sx, 40 * sy); Thread.Sleep(150); Native.GetCursorPos(out b);
                Check("live: host really moves the mouse", (b.X - a.X) * sx > 0 && (b.Y - a.Y) * sy > 0, "moved " + (b.X - a.X) + "," + (b.Y - a.Y));
                link.Move(-60 * sx, -40 * sy); Thread.Sleep(150);
            }
            System.Windows.Forms.Cursor.Position = new System.Drawing.Point(home.X, home.Y);
        }
    }
}
