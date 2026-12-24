using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace FpsMouse
{
    // Wire format: "FPM1" | type | body | first 16 bytes of HMAC-SHA256.
    // Input packets carry running totals instead of deltas, so a lost or reordered
    // UDP packet never loses movement or clicks: the next packet makes up for it.
    static class Proto
    {
        public const int Port = 47800;
        public const byte Hello = 1, Welcome = 2, Input = 3, State = 4;
        public const int NonceLen = 16, MacLen = 16, HeadLen = 5, Buttons = 5;
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("FPM1");
        static readonly Stopwatch Clock = Stopwatch.StartNew();

        public static uint Now { get { return (uint)Clock.ElapsedMilliseconds; } }

        public static byte[] Seal(byte type, byte[] body, byte[] key)
        {
            byte[] p = new byte[HeadLen + body.Length + MacLen];
            Buffer.BlockCopy(Magic, 0, p, 0, 4);
            p[4] = type;
            Buffer.BlockCopy(body, 0, p, HeadLen, body.Length);
            Buffer.BlockCopy(Mac(key, p, p.Length - MacLen), 0, p, p.Length - MacLen, MacLen);
            return p;
        }

        public static byte TypeOf(byte[] p)
        {
            if (p.Length < HeadLen + MacLen) return 0;
            for (int i = 0; i < 4; i++) if (p[i] != Magic[i]) return 0;
            return p[4];
        }

        // Returns the body, or null when the packet is not authentic.
        public static byte[] Open(byte[] p, byte[] key, int bodyLen)
        {
            if (key == null || p.Length != HeadLen + bodyLen + MacLen) return null;
            byte[] mac = Mac(key, p, p.Length - MacLen);
            int diff = 0;
            for (int i = 0; i < MacLen; i++) diff |= mac[i] ^ p[p.Length - MacLen + i];
            if (diff != 0) return null;
            byte[] body = new byte[bodyLen];
            Buffer.BlockCopy(p, HeadLen, body, 0, bodyLen);
            return body;
        }

        static byte[] Mac(byte[] key, byte[] data, int len)
        {
            using (HMACSHA256 h = new HMACSHA256(key)) return h.ComputeHash(data, 0, len);
        }

        public static byte[] SessionKey(byte[] psk, byte[] clientNonce, byte[] hostNonce)
        {
            using (HMACSHA256 h = new HMACSHA256(psk)) return h.ComputeHash(Join(clientNonce, hostNonce));
        }

        public static byte[] Join(byte[] a, byte[] b)
        {
            byte[] r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        public static byte[] Random(int n)
        {
            byte[] b = new byte[n];
            using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return b;
        }

        public static bool Same(byte[] a, int aOff, byte[] b)
        {
            for (int i = 0; i < b.Length; i++) if (a[aOff + i] != b[i]) return false;
            return true;
        }

        public static byte[] KeyFromCode(string code)
        {
            using (SHA256 s = SHA256.Create())
                return s.ComputeHash(Encoding.ASCII.GetBytes("FpsMouse:" + code.Replace("-", "").Trim().ToUpperInvariant()));
        }

        public static string NewCode()
        {
            const string abc = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"; // 32 symbols, 5 bits each
            byte[] r = Random(20);
            StringBuilder s = new StringBuilder();
            for (int i = 0; i < 20; i++)
            {
                if (i > 0 && i % 5 == 0) s.Append('-');
                s.Append(abc[r[i] & 31]);
            }
            return s.ToString();
        }

        public static UdpClient Socket(IPEndPoint bind)
        {
            UdpClient u = new UdpClient(bind);
            // Without this, an ICMP "port unreachable" makes the next Receive throw.
            u.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null);
            u.Client.ReceiveTimeout = 200;
            return u;
        }
    }

    sealed class InputTotals
    {
        public const int Len = 30;
        public uint Seq, Ticks;
        public int X, Y, Wheel, HWheel;
        public bool Active;
        public byte[] Flips = new byte[Proto.Buttons]; // press + release count per button

        public byte[] Pack()
        {
            byte[] b = new byte[Len];
            BitConverter.GetBytes(Seq).CopyTo(b, 0);
            BitConverter.GetBytes(Ticks).CopyTo(b, 4);
            BitConverter.GetBytes(X).CopyTo(b, 8);
            BitConverter.GetBytes(Y).CopyTo(b, 12);
            BitConverter.GetBytes(Wheel).CopyTo(b, 16);
            BitConverter.GetBytes(HWheel).CopyTo(b, 20);
            b[24] = (byte)(Active ? 1 : 0);
            Flips.CopyTo(b, 25);
            return b;
        }

        public static InputTotals Unpack(byte[] b)
        {
            InputTotals t = new InputTotals();
            t.Seq = BitConverter.ToUInt32(b, 0);
            t.Ticks = BitConverter.ToUInt32(b, 4);
            t.X = BitConverter.ToInt32(b, 8);
            t.Y = BitConverter.ToInt32(b, 12);
            t.Wheel = BitConverter.ToInt32(b, 16);
            t.HWheel = BitConverter.ToInt32(b, 20);
            t.Active = b[24] != 0;
            Buffer.BlockCopy(b, 25, t.Flips, 0, Proto.Buttons);
            return t;
        }
    }

    interface IInjector
    {
        void Move(int dx, int dy);
        void Button(int index, bool down);
        void Wheel(int delta, bool horizontal);
    }

    // Runs on the PC being controlled.
    sealed class HostServer : IDisposable
    {
        sealed class Session { public byte[] Key; public InputTotals Last = new InputTotals(); }

        const int StateLen = 9;
        readonly byte[] psk;
        readonly IInjector injector;
        readonly Func<bool> cursorHidden;
        readonly UdpClient udp;
        readonly object gate = new object();
        readonly bool[] down = new bool[Proto.Buttons];
        Session current, pending;
        IPEndPoint peer;
        uint lastSeen, stateSeq;
        bool hidden;
        volatile bool stop;

        public HostServer(IPEndPoint bind, byte[] psk, IInjector injector, Func<bool> cursorHidden)
        {
            this.psk = psk; this.injector = injector; this.cursorHidden = cursorHidden;
            udp = Proto.Socket(bind);
            Start(ReceiveLoop, ThreadPriority.Highest);
            Start(WatchLoop, ThreadPriority.AboveNormal);
        }

        static void Start(ThreadStart f, ThreadPriority p)
        {
            Thread t = new Thread(f); t.IsBackground = true; t.Priority = p; t.Start();
        }

        public bool Connected { get { lock (gate) return current != null; } }
        public bool GameMode { get { return hidden; } }
        public string Peer { get { lock (gate) return peer == null ? "" : peer.Address.ToString(); } }

        void ReceiveLoop()
        {
            while (!stop)
            {
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                byte[] p;
                try { p = udp.Receive(ref from); }
                catch (SocketException) { if (!stop) Thread.Sleep(1); continue; }
                catch (ObjectDisposedException) { return; }
                byte type = Proto.TypeOf(p);
                lock (gate)
                {
                    if (type == Proto.Hello) OnHello(p, from);
                    else if (type == Proto.Input) OnInput(p, from);
                }
            }
        }

        void OnHello(byte[] p, IPEndPoint from)
        {
            byte[] clientNonce = Proto.Open(p, psk, Proto.NonceLen);
            if (clientNonce == null) return;
            byte[] hostNonce = Proto.Random(Proto.NonceLen);
            // Only becomes current once the client proves it derived the key, so a
            // replayed Hello cannot knock out a live session.
            pending = new Session();
            pending.Key = Proto.SessionKey(psk, clientNonce, hostNonce);
            Send(Proto.Seal(Proto.Welcome, Proto.Join(clientNonce, hostNonce), psk), from);
        }

        void OnInput(byte[] p, IPEndPoint from)
        {
            byte[] body = null;
            if (current != null) body = Proto.Open(p, current.Key, InputTotals.Len);
            if (body == null && pending != null)
            {
                body = Proto.Open(p, pending.Key, InputTotals.Len);
                if (body != null) { ReleaseAll(); current = pending; pending = null; stateSeq = 0; }
            }
            if (body == null) return;
            InputTotals t = InputTotals.Unpack(body), last = current.Last;
            if (t.Seq <= last.Seq) return; // duplicate, reordered or replayed
            peer = from;
            lastSeen = Proto.Now;
            int dx = t.X - last.X, dy = t.Y - last.Y;
            if (dx != 0 || dy != 0) injector.Move(dx, dy);
            for (int i = 0; i < Proto.Buttons; i++)
            {
                int n = (byte)(t.Flips[i] - last.Flips[i]);
                for (; n > 0; n--) { down[i] = !down[i]; injector.Button(i, down[i]); }
            }
            if (t.Wheel != last.Wheel) injector.Wheel(t.Wheel - last.Wheel, false);
            if (t.HWheel != last.HWheel) injector.Wheel(t.HWheel - last.HWheel, true);
            current.Last = t;
        }

        void WatchLoop()
        {
            uint changedAt = Proto.Now, sentAt = 0;
            bool raw = false;
            while (!stop)
            {
                Thread.Sleep(10);
                uint now = Proto.Now;
                bool h = cursorHidden();
                if (h != raw) { raw = h; changedAt = now; }
                bool flipped = false;
                // Hiding is debounced longer: programs often blink the cursor off briefly.
                if (raw != hidden && now - changedAt >= (raw ? 120u : 40u)) { hidden = raw; flipped = true; }
                lock (gate)
                {
                    if (current == null) continue;
                    if (now - lastSeen > 1000 && now > lastSeen) { ReleaseAll(); current = null; continue; }
                    if (!flipped && now - sentAt < 150) continue;
                    sentAt = now;
                    int copies = flipped ? 2 : 1;
                    while (copies-- > 0) SendState(now);
                }
            }
        }

        void SendState(uint now)
        {
            byte[] b = new byte[StateLen];
            BitConverter.GetBytes(++stateSeq).CopyTo(b, 0);
            // Echo the client's clock minus our holding time, so it can work out the round trip.
            BitConverter.GetBytes(current.Last.Ticks + (now - lastSeen)).CopyTo(b, 4);
            b[8] = (byte)(hidden ? 1 : 0);
            Send(Proto.Seal(Proto.State, b, current.Key), peer);
        }

        void Send(byte[] p, IPEndPoint to)
        {
            try { udp.Send(p, p.Length, to); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        void ReleaseAll()
        {
            for (int i = 0; i < down.Length; i++)
                if (down[i]) { down[i] = false; injector.Button(i, false); }
        }

        public void Dispose()
        {
            stop = true;
            lock (gate) ReleaseAll();
            udp.Close();
        }
    }

    // Runs on the laptop.
    sealed class ClientLink : IDisposable
    {
        const int StateLen = 9;
        readonly byte[] psk;
        readonly IPEndPoint host;
        readonly UdpClient udp;
        readonly object gate = new object();
        readonly AutoResetEvent dirty = new AutoResetEvent(false);
        readonly bool[] down = new bool[Proto.Buttons];
        InputTotals totals = new InputTotals();
        byte[] key, nonce;
        uint lastState, stateSeq;
        bool hostHidden, active;
        int ping = -1;
        volatile bool stop;

        public ClientLink(IPEndPoint host, byte[] psk)
        {
            this.host = host; this.psk = psk;
            udp = Proto.Socket(new IPEndPoint(IPAddress.Any, 0));
            Thread r = new Thread(ReceiveLoop); r.IsBackground = true; r.Priority = ThreadPriority.AboveNormal; r.Start();
            Thread s = new Thread(SendLoop); s.IsBackground = true; s.Priority = ThreadPriority.Highest; s.Start();
        }

        public bool Connected { get { lock (gate) return key != null; } }
        public bool HostHidden { get { lock (gate) return key != null && hostHidden; } }
        public int Ping { get { lock (gate) return key == null ? -1 : ping; } }

        public void Move(int dx, int dy)
        {
            lock (gate) { if (!active) return; totals.X += dx; totals.Y += dy; }
            dirty.Set();
        }

        public void Button(int i, bool isDown)
        {
            lock (gate) { if (!active || down[i] == isDown) return; down[i] = isDown; totals.Flips[i]++; }
            dirty.Set();
        }

        public void Wheel(int delta, bool horizontal)
        {
            lock (gate) { if (!active) return; if (horizontal) totals.HWheel += delta; else totals.Wheel += delta; }
            dirty.Set();
        }

        public bool Active
        {
            get { lock (gate) return active; }
            set
            {
                lock (gate)
                {
                    if (active == value) return;
                    for (int i = 0; i < down.Length; i++)
                        if (down[i]) { down[i] = false; totals.Flips[i]++; }
                    active = value;
                    totals.Active = value;
                }
                dirty.Set();
            }
        }

        void SendLoop()
        {
            uint sentAt = 0, helloAt = 0;
            while (!stop)
            {
                bool changed = dirty.WaitOne(50);
                uint now = Proto.Now;
                byte[] p = null;
                lock (gate)
                {
                    if (key != null && now > lastState && now - lastState > 1500) { key = null; hostHidden = false; }
                    if (key == null)
                    {
                        if (now - helloAt >= 1000 || helloAt == 0)
                        {
                            helloAt = now;
                            nonce = Proto.Random(Proto.NonceLen);
                            p = Proto.Seal(Proto.Hello, nonce, psk);
                        }
                    }
                    else if (changed || now - sentAt >= (active ? 50u : 200u))
                    {
                        sentAt = now;
                        totals.Seq++;
                        totals.Ticks = now;
                        p = Proto.Seal(Proto.Input, totals.Pack(), key);
                    }
                }
                if (p != null)
                {
                    try { udp.Send(p, p.Length, host); }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { return; }
                }
                if (changed) Thread.Sleep(2); // caps the rate at a few hundred packets per second
            }
        }

        void ReceiveLoop()
        {
            while (!stop)
            {
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                byte[] p;
                try { p = udp.Receive(ref from); }
                catch (SocketException) { if (!stop) Thread.Sleep(1); continue; }
                catch (ObjectDisposedException) { return; }
                byte type = Proto.TypeOf(p);
                lock (gate)
                {
                    if (type == Proto.Welcome && key == null && nonce != null)
                    {
                        byte[] b = Proto.Open(p, psk, Proto.NonceLen * 2);
                        if (b == null || !Proto.Same(b, 0, nonce)) continue;
                        byte[] hostNonce = new byte[Proto.NonceLen];
                        Buffer.BlockCopy(b, Proto.NonceLen, hostNonce, 0, Proto.NonceLen);
                        key = Proto.SessionKey(psk, nonce, hostNonce);
                        nonce = null;
                        totals = new InputTotals();
                        totals.Active = active;
                        Array.Clear(down, 0, down.Length);
                        stateSeq = 0; ping = -1; hostHidden = false;
                        lastState = Proto.Now;
                        dirty.Set();
                    }
                    else if (type == Proto.State)
                    {
                        byte[] b = Proto.Open(p, key, StateLen);
                        if (b == null) continue;
                        uint seq = BitConverter.ToUInt32(b, 0);
                        if (seq <= stateSeq) continue;
                        stateSeq = seq;
                        lastState = Proto.Now;
                        ping = Math.Max(0, (int)(lastState - BitConverter.ToUInt32(b, 4)));
                        hostHidden = b[8] != 0;
                    }
                }
            }
        }

        public void Dispose()
        {
            Active = false;
            Thread.Sleep(20); // let the button releases go out
            stop = true;
            dirty.Set();
            udp.Close();
        }
    }
}
