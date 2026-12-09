// ScrollGuard: drops the stray scroll a Magic Mouse sends when you grab and move it,
// and replays real scrolling as small animated steps with a Mac-like glide after a flick.
// Usage: ScrollGuard.exe [options, see README] | --selftest
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

static class ScrollGuard
{
    const int WH_MOUSE_LL = 14, WM_MOUSEMOVE = 0x200, WM_MOUSEWHEEL = 0x20A, WM_MOUSEHWHEEL = 0x20E;
    const int MOUSEEVENTF_WHEEL = 0x800, MOUSEEVENTF_HWHEEL = 0x1000;

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public int mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr h; public uint m; public IntPtr w, l; public int t; public POINT p; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy, mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public int type; public MOUSEINPUT mi; }
    delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);

    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint tid);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint a, uint b);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint tid, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

    static int moveMs = 250, movePx = 4, gestureMs = 300;
    static bool log, smooth = true;
    static double smoothTau = 0.07, glideTau = 0.32, glideGain = 0.5, glideMinRate = 2400;
    const int releaseMs = 45, rateWindowMs = 150;
    static string logPath = Path.Combine(Path.GetTempPath(), "ScrollGuard.log");
    static readonly Queue<long[]> moves = new Queue<long[]>(); // {time, x, y}
    static long lastPassedScroll = long.MinValue / 2;
    static HookProc guardProc;

    // Our own injected scrolls carry this tag so the hook lets them through;
    // the low 16 bits are the process id so the self-test can tell its own apart.
    const long TagMask = 0x7FFF0000, TagBase = 0x5C600000;
    static readonly IntPtr tag = (IntPtr)(TagBase | (Process.GetCurrentProcess().Id & 0xFFFF));

    class Axis
    {
        public int flag;
        public double vel, carry, tau;
        public long lastInput;
        public bool glided = true;
        public readonly Queue<long[]> recent = new Queue<long[]>(); // {ms, delta}
    }
    static readonly Axis[] axes = { new Axis { flag = MOUSEEVENTF_WHEEL }, new Axis { flag = MOUSEEVENTF_HWHEEL } };
    static readonly object gate = new object();
    static readonly AutoResetEvent wake = new AutoResetEvent(false);
    static readonly Stopwatch clock = Stopwatch.StartNew();

    static bool IsMoving(long now)
    {
        while (moves.Count > 0 && now - moves.Peek()[0] > moveMs) moves.Dequeue();
        if (moves.Count < 2) return false;
        long[] first = null, last = null;
        foreach (var m in moves) { if (first == null) first = m; last = m; }
        return Math.Abs(last[1] - first[1]) + Math.Abs(last[2] - first[2]) >= movePx;
    }

    internal static bool ShouldDrop(long now)
    {
        return now - lastPassedScroll > gestureMs && IsMoving(now);
    }

    static IntPtr Guard(int code, IntPtr w, IntPtr l)
    {
        if (code < 0) return CallNextHookEx(IntPtr.Zero, code, w, l);
        var d = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
        if ((d.extra.ToInt64() & TagMask) == TagBase) return CallNextHookEx(IntPtr.Zero, code, w, l);
        long now = (uint)d.time;
        int msg = w.ToInt32();
        if (msg == WM_MOUSEMOVE)
        {
            moves.Enqueue(new long[] { now, d.pt.x, d.pt.y });
            if (smooth && ShouldDrop(now)) StopGlides(); // grabbing the mouse stops a glide
        }
        else if (msg == 0x201 || msg == 0x204 || msg == 0x207) { if (smooth) StopGlides(); }
        else if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL)
        {
            if (ShouldDrop(now))
            {
                if (log) File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " dropped scroll\r\n");
                return (IntPtr)1;
            }
            lastPassedScroll = now;
            if (smooth)
            {
                Push(axes[msg == WM_MOUSEWHEEL ? 0 : 1], (short)(d.mouseData >> 16));
                return (IntPtr)1;
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    // Each input step becomes an exponentially decaying velocity whose integral is exactly the step.
    static void Push(Axis a, int delta)
    {
        lock (gate)
        {
            long ms = clock.ElapsedMilliseconds;
            if (a.vel * delta < 0 || a.glided) { a.vel = a.vel * delta < 0 ? 0 : a.vel * a.tau / smoothTau; a.carry = 0; }
            a.tau = smoothTau;
            a.glided = false;
            a.vel += delta / smoothTau;
            a.lastInput = ms;
            a.recent.Enqueue(new long[] { ms, delta });
        }
        wake.Set();
    }

    static void StopGlides()
    {
        lock (gate) foreach (var a in axes) if (a.glided && a.vel != 0) { a.vel = 0; a.carry = 0; }
    }

    static void Animate()
    {
        timeBeginPeriod(1);
        long prev = clock.ElapsedTicks;
        while (true)
        {
            bool busy = false;
            lock (gate)
            {
                long ticks = clock.ElapsedTicks, ms = clock.ElapsedMilliseconds;
                double dt = (ticks - prev) / (double)Stopwatch.Frequency;
                prev = ticks;
                foreach (var a in axes)
                {
                    if (a.vel == 0) continue;
                    while (a.recent.Count > 0 && ms - a.recent.Peek()[0] > rateWindowMs) a.recent.Dequeue();
                    if (!a.glided && ms - a.lastInput > releaseMs)
                    {
                        // Finger lifted: a fast flick keeps gliding, like macOS momentum scrolling.
                        double sum = 0; foreach (var r in a.recent) sum += r[1];
                        double rate = sum / (rateWindowMs / 1000.0);
                        a.vel = a.vel * a.tau / glideTau + (Math.Abs(rate) >= glideMinRate && rate * a.vel > 0 ? rate * glideGain : 0);
                        a.tau = glideTau;
                        a.glided = true;
                    }
                    double decay = Math.Exp(-dt / a.tau);
                    a.carry += a.vel * a.tau * (1 - decay);
                    a.vel *= decay;
                    int n = (int)a.carry;
                    if (Math.Abs(a.vel * a.tau) < 0.5 && a.glided) { n = (int)Math.Round(a.carry + a.vel * a.tau); a.vel = 0; }
                    if (n != 0) { Send(new MOUSEINPUT { mouseData = n, flags = a.flag, extra = tag }); a.carry -= n; }
                    if (a.vel == 0) a.carry = 0; else busy = true;
                }
            }
            if (busy) Thread.Sleep(4); else { wake.WaitOne(); prev = clock.ElapsedTicks; }
        }
    }

    static void RunHook(HookProc fn)
    {
        if (SetWindowsHookEx(WH_MOUSE_LL, fn, GetModuleHandle(null), 0) == IntPtr.Zero)
            throw new Exception("SetWindowsHookEx failed: " + Marshal.GetLastWin32Error());
        MSG m;
        while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { }
    }

    static void StartGuard()
    {
        new Thread(Animate) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
        guardProc = Guard;
    }

    static int Main(string[] args)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        bool selftest = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--move-ms") moveMs = int.Parse(args[++i]);
            else if (args[i] == "--move-px") movePx = int.Parse(args[++i]);
            else if (args[i] == "--gesture-ms") gestureMs = int.Parse(args[++i]);
            else if (args[i] == "--smooth-ms") smoothTau = int.Parse(args[++i]) / 1000.0;
            else if (args[i] == "--glide-ms") glideTau = int.Parse(args[++i]) / 1000.0;
            else if (args[i] == "--glide") glideGain = double.Parse(args[++i], inv);
            else if (args[i] == "--no-smooth") smooth = false;
            else if (args[i] == "--log") log = true;
            else if (args[i] == "--selftest") selftest = true;
        }
        if (selftest) return SelfTest();
        bool created;
        using (new Mutex(true, @"Local\ScrollGuard", out created))
        {
            if (!created) return 0; // already running
            StartGuard();
            RunHook(guardProc);
        }
        return 0;
    }

    // The observer hook is installed first and the guard second, so the guard sees input first
    // and the observer sums only what the guard lets through (or replays). Real input is injected.
    static int SelfTest()
    {
        int events = 0, total = 0;
        HookProc observer = (c, w, l) =>
        {
            if (c >= 0 && w.ToInt32() == WM_MOUSEWHEEL)
            {
                var d = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
                bool ours = d.extra == tag, foreign = (d.extra.ToInt64() & TagMask) == TagBase;
                if (ours || !foreign) { Interlocked.Increment(ref events); Interlocked.Add(ref total, (short)(d.mouseData >> 16)); }
            }
            return CallNextHookEx(IntPtr.Zero, c, w, l);
        };
        StartGuard();
        uint obsTid = 0, grdTid = 0;
        var t1 = new Thread(() => { obsTid = GetCurrentThreadId(); RunHook(observer); }) { IsBackground = true }; t1.Start();
        Thread.Sleep(300);
        var t2 = new Thread(() => { grdTid = GetCurrentThreadId(); RunHook(guardProc); }) { IsBackground = true }; t2.Start();
        Thread.Sleep(300);

        int fails = 0, flickTotal = 0;
        Action<string, bool> report = (name, ok) => { Console.WriteLine((ok ? "PASS " : "FAIL ") + name + "  [events " + events + ", total " + total + "]"); if (!ok) fails++; };
        Action reset = () => { Thread.Sleep(smooth ? 2500 : 600); events = 0; total = 0; };

        reset(); Wheel(); Thread.Sleep(smooth ? 2000 : 200);
        report("scroll while mouse is still gets through" + (smooth ? ", smoothly, at full distance" : ""),
               total == -120 && (!smooth || events >= 5));

        reset(); Move(10, 0); Thread.Sleep(20); Move(10, 0); Thread.Sleep(20); Wheel(); Thread.Sleep(smooth ? 1500 : 200);
        report("scroll right after moving the mouse (grab) is dropped", total == 0);

        reset(); Wheel(); Thread.Sleep(50); Move(3, 0); Thread.Sleep(20); Move(3, 0); Thread.Sleep(20); Wheel(); Thread.Sleep(smooth ? 2000 : 200);
        report("scroll that continues a gesture despite a nudge gets through", total == -240);

        reset(); Move(1, 0); Thread.Sleep(20); Move(1, 0); Thread.Sleep(20); Wheel(); Thread.Sleep(smooth ? 2000 : 200);
        report("scroll after a 2 px jiggle gets through", total == -120);

        if (smooth)
        {
            reset(); for (int i = 0; i < 8; i++) { Wheel(); Thread.Sleep(12); } Thread.Sleep(2500);
            flickTotal = total;
            report("fast flick keeps gliding past its input (-960)", total < -960 * 1.2);

            reset(); for (int i = 0; i < 8; i++) { Wheel(); Thread.Sleep(12); } Thread.Sleep(400); Move(10, 0); Thread.Sleep(20); Move(10, 0); Thread.Sleep(2500);
            report("moving the mouse stops a glide", total > flickTotal * 0.9);
            Move(-20, 0);
        }
        Move(-26, 0);
        PostThreadMessage(obsTid, 0x12, IntPtr.Zero, IntPtr.Zero); PostThreadMessage(grdTid, 0x12, IntPtr.Zero, IntPtr.Zero);
        Console.WriteLine(fails == 0 ? "ALL PASS" : fails + " FAILED");
        return fails;
    }

    static void Send(MOUSEINPUT mi) { var a = new[] { new INPUT { type = 0, mi = mi } }; SendInput(1, a, Marshal.SizeOf(typeof(INPUT))); }
    static void Move(int dx, int dy) { Send(new MOUSEINPUT { dx = dx, dy = dy, flags = 0x1 }); }
    static void Wheel() { Send(new MOUSEINPUT { mouseData = -120, flags = MOUSEEVENTF_WHEEL }); }
}
