using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace FpsMouse
{
    // What Steer does to the laptop's own mouse; replaced by a recorder in the tests.
    interface IPointer
    {
        Native.Point MoveTo(int x, int y); // returns where the cursor really ended up
        void Button(int index, bool down);
        void Wheel(int delta, bool horizontal);
    }

    // DeskIn only transmits where the cursor is. A game that locks the cursor reads that as
    // "distance from the middle of the screen" and then puts the cursor back in the middle.
    // So each movement is shown to DeskIn as: middle of the picture + movement.
    sealed class Steer : IDisposable
    {
        struct Event { public int Kind, A; public bool B; } // Kind 0 = button, 1 = wheel

        public const int TickMs = 12; // slower than DeskIn's own rate, so it never skips a position
        readonly IPointer pointer;
        readonly object gate = new object();
        readonly Queue<Event> events = new Queue<Event>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread thread;
        bool active; volatile bool quit;
        int cx, cy, limitX = 400, limitY = 300, offX, offY, idle;
        double accX, accY, scale = 1;
        int owedX, owedY; // rounding errors, paid back with the next real movement
        public int Sent; // positions shown to DeskIn, for the log

        public Steer(IPointer pointer, bool ownThread)
        {
            this.pointer = pointer;
            if (!ownThread) return;
            thread = new Thread(delegate()
            {
                // Environment.TickCount only advances every 16 ms, too coarse for this.
                Stopwatch clock = Stopwatch.StartNew();
                long next = 0;
                while (!quit)
                {
                    int wait = (int)(next - clock.ElapsedMilliseconds);
                    if (wait > 0) { if (wake.WaitOne(wait)) FlushEvents(); continue; }
                    next = clock.ElapsedMilliseconds + TickMs;
                    Step();
                }
            });
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.Highest;
            thread.Start();
        }

        // centre and limits are laptop pixels; scale is laptop pixels per mouse count.
        public void Place(int x, int y, int maxX, int maxY, double scale)
        {
            lock (gate) { cx = x; cy = y; limitX = Math.Max(1, maxX); limitY = Math.Max(1, maxY); this.scale = scale; }
        }

        public void Start() { lock (gate) { accX = accY = 0; offX = offY = 0; idle = owedX = owedY = 0; active = true; pointer.MoveTo(cx, cy); } }
        public void Stop() { FlushEvents(); lock (gate) { if (active) pointer.MoveTo(cx, cy); active = false; } }

        public void Move(int dx, int dy) { lock (gate) if (active) { accX += dx * scale + owedX; accY += dy * scale + owedY; owedX = owedY = 0; } }
        public void Button(int i, bool down) { Queue(0, i, down); }
        public void Wheel(int delta, bool horizontal) { Queue(1, delta, horizontal); }

        void Queue(int kind, int a, bool b)
        {
            Event e; e.Kind = kind; e.A = a; e.B = b;
            lock (gate) events.Enqueue(e);
            wake.Set();
        }

        // Clicks carry a position too, so they are made exactly in the middle: no movement.
        public void FlushEvents()
        {
            lock (gate)
            {
                if (events.Count == 0) return;
                if (active) Show(0, 0);
                while (events.Count > 0)
                {
                    Event e = events.Dequeue();
                    if (e.Kind == 0) pointer.Button(e.A, e.B); else pointer.Wheel(e.A, e.B);
                }
            }
        }

        public void Step()
        {
            FlushEvents();
            lock (gate)
            {
                if (!active) return;
                int x = Clamp((int)accX, limitX), y = Clamp((int)accY, limitY);
                if (x == 0 && y == 0) { if (++idle >= 3) Show(0, 0); return; }
                idle = 0;
                // The same position twice in a row produces no event, so pass through the middle.
                if (x == offX && y == offY) { Show(0, 0); return; }
                Show(x, y);
                accX -= x; accY -= y;
            }
        }

        void Show(int x, int y)
        {
            if (x == offX && y == offY) return;
            offX = x; offY = y; Sent++;
            Native.Point p = pointer.MoveTo(cx + x, cy + y);
            owedX += cx + x - p.X; owedY += cy + y - p.Y;
        }

        static int Clamp(int v, int max) { return v > max ? max : v < -max ? -max : v; }

        public void Dispose() { quit = true; wake.Set(); if (thread != null) thread.Join(500); }
    }
}
