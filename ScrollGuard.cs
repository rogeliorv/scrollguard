// ScrollGuard: drops the stray scroll a Magic Mouse sends when you grab and move it,
// replays real scrolling as small animated steps with Mac-like acceleration and glide,
// and turns a horizontal flick in a browser into Back/Forward.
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
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    static int moveMs = 250, movePx = 4, gestureMs = 300, startSteps = 2, startMs = 200;
    static bool testMode, log, smooth = true, swipe = true, swipeReverse;
    static double accel = 0.5;
    static int swipeUnits = 480;
    static StreamWriter trace;
    static readonly string[] browsers = { "msedge", "chrome", "firefox", "brave", "opera", "vivaldi", "arc" };
    static double smoothTau = 0.07, glideTau = 0.32, glideGain = 0.35, glideMinRate = 2400;
    const int releaseMs = 45, rateWindowMs = 150;
    const double stopUnits = 12; // the tail below this is sent at once instead of crawling a pixel at a time
    static string logPath = Path.Combine(Path.GetTempPath(), "ScrollGuard.log");
    static readonly Queue<long[]> moves = new Queue<long[]>(); // {time, x, y}
    static long lastPassedScroll = long.MinValue / 2;
    static readonly List<long[]> held = new List<long[]>(); // {time, horizontal, delta}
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
        if (testMode && (d.flags & 1) == 0) return CallNextHookEx(IntPtr.Zero, code, w, l); // self-test ignores real hardware
        long now = clock.ElapsedMilliseconds; // d.time wraps after 49.7 days of uptime
        int msg = w.ToInt32();
        if (msg != WM_MOUSEWHEEL && msg != WM_MOUSEHWHEEL) Trace(now, msg == WM_MOUSEMOVE ? "M\t" + d.pt.x + "\t" + d.pt.y : "B\t" + msg.ToString("X"));
        if (msg == WM_MOUSEMOVE)
        {
            moves.Enqueue(new long[] { now, d.pt.x, d.pt.y });
            if (smooth && ShouldDrop(now)) StopGlides(); // grabbing the mouse stops a glide
        }
        else if (msg == 0x201 || msg == 0x204 || msg == 0x207) { if (smooth) StopGlides(); }
        else if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL)
        {
            short delta = (short)(d.mouseData >> 16);
            bool drop = ShouldDrop(now);
            Trace(now, (msg == WM_MOUSEWHEEL ? "V" : "H") + "\t" + delta + (drop ? "\tdropped" : ""));
            if (drop)
            {
                if (smooth) StopGlides();
                if (log) File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " dropped scroll\r\n");
                return (IntPtr)1;
            }
            bool h = msg == WM_MOUSEHWHEEL;
            if (now - lastPassedScroll > gestureMs)
            {
                // A new gesture is held back until it looks deliberate; a grab's lone or mixed steps never start one.
                held.RemoveAll(e => now - e[0] > startMs);
                held.Add(new long[] { now, h ? 1 : 0, delta });
                if (smooth) StopGlides(); // a touch catches a running glide, as on a Mac
                if (!GestureStarted()) return (IntPtr)1;
                int nh = held.FindAll(e => e[1] == 1).Count;
                long axis = nh * 2 > held.Count ? 1 : 0;
                foreach (var e in held) if (e[1] == axis) Pass(e[1] == 1, (int)e[2], now, d.pt, true, now - e[0]);
                held.Clear();
                return (IntPtr)1;
            }
            if (Pass(h, delta, now, d.pt, false, 0)) return (IntPtr)1;
        }
        return CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    static long lastTrace;
    static void Trace(long now, string line)
    {
        if (trace == null) return;
        if (now - lastTrace > 1000) trace.Flush(); // a pause in input: flush without slowing busy moments
        lastTrace = now;
        trace.WriteLine(now + "\t" + line);
    }

    internal static bool GestureStarted()
    {
        int nv = 0, nh = 0, pv = 0, ph = 0;
        foreach (var e in held) { if (e[1] == 1) { nh++; if (e[2] > 0) ph++; } else { nv++; if (e[2] > 0) pv++; } }
        int n = Math.Max(nv, nh), other = Math.Min(nv, nh), pos = nv >= nh ? pv : ph;
        return n >= startSteps && (pos == 0 || pos == n) && other * 3 < n;
    }

    // Returns true when the event was consumed (replayed by us) rather than passed on.
    static bool Pass(bool h, int delta, long now, POINT pt, bool replay, long ageMs)
    {
        lastPassedScroll = now;
        TrackSwipe(h, delta, now, pt);
        if (smooth) Push(axes[h ? 1 : 0], delta, ageMs);
        else if (replay) Send(new MOUSEINPUT { mouseData = delta, flags = h ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL, extra = tag });
        return smooth || replay;
    }

    // Each input step becomes an exponentially decaying velocity whose integral is the step,
    // boosted when steps come fast (macOS scroll acceleration): 1x below 8 steps/s, up to 1 + 2*accel.
    static void Push(Axis a, int delta, long ageMs)
    {
        lock (gate)
        {
            long ms = clock.ElapsedMilliseconds;
            while (a.recent.Count > 0 && ms - a.recent.Peek()[0] > rateWindowMs) a.recent.Dequeue();
            double prior = 0; foreach (var r in a.recent) if (r[1] * delta > 0) prior += r[1];
            double stepsPerSec = Math.Abs(prior) / 120.0 / (rateWindowMs / 1000.0);
            double gain = 1 + accel * Math.Min(2, Math.Max(0, (stepsPerSec - 8) / 8));
            if (a.vel * delta < 0) { a.vel = 0; a.carry = 0; }
            a.tau = smoothTau;
            a.glided = false;
            a.vel += delta * gain / smoothTau;
            a.lastInput = ms;
            a.recent.Enqueue(new long[] { ms - ageMs, delta }); // held steps keep their real time, or the rate looks inflated
        }
        wake.Set();
    }

    static long swipeStart, swipeLast = long.MinValue / 2;
    static double swipeH, swipeV;
    static bool swipeFired;
    static Action<bool, POINT> navigate = NavigateBrowser;

    // One Back/Forward per gesture: a quick, mostly horizontal swipe of swipeUnits within 400 ms.
    static void TrackSwipe(bool horizontal, int delta, long now, POINT pt)
    {
        if (now - swipeLast > 300) { swipeH = 0; swipeV = 0; swipeFired = false; swipeStart = now; }
        swipeLast = now;
        if (horizontal) swipeH += delta; else swipeV += delta;
        if (swipe && !swipeFired && Math.Abs(swipeH) >= swipeUnits && Math.Abs(swipeV) * 3 < Math.Abs(swipeH) && now - swipeStart <= 400)
        {
            swipeFired = true;
            bool back = (swipeH < 0) != swipeReverse;
            ThreadPool.QueueUserWorkItem(_ => navigate(back, pt));
        }
    }

    static void NavigateBrowser(bool back, POINT pt)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || GetAncestor(WindowFromPoint(pt), 2) != fg) return;
        uint pid; GetWindowThreadProcessId(fg, out pid);
        string name;
        try { name = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant(); } catch { return; }
        if (Array.IndexOf(browsers, name) < 0) return;
        byte vk = (byte)(back ? 0xA6 : 0xA7); // VK_BROWSER_BACK / VK_BROWSER_FORWARD
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
    }

    static void StopGlides()
    {
        lock (gate) foreach (var a in axes) if (a.glided && a.vel != 0) { a.vel = 0; a.carry = 0; }
    }

    static void Animate()
    {
        timeBeginPeriod(1);
        long prev = clock.ElapsedTicks;
        var pending = new List<MOUSEINPUT>();
        while (true)
        {
            bool busy = false;
            pending.Clear();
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
                        // Finger lifted: only a fast flick glides on (macOS momentum); a slow scroll just finishes its step.
                        double sum = 0; foreach (var r in a.recent) sum += r[1];
                        double rate = sum / (rateWindowMs / 1000.0);
                        if (Math.Abs(rate) >= glideMinRate && rate * a.vel > 0) { a.vel = a.vel * a.tau / glideTau + rate * glideGain; a.tau = glideTau; }
                        a.glided = true;
                    }
                    double decay = Math.Exp(-dt / a.tau);
                    a.carry += a.vel * a.tau * (1 - decay);
                    a.vel *= decay;
                    int n = (int)a.carry;
                    if (Math.Abs(a.vel * a.tau) < stopUnits && a.glided) { n = (int)Math.Round(a.carry + a.vel * a.tau); a.vel = 0; }
                    if (n != 0) { pending.Add(new MOUSEINPUT { mouseData = n, flags = a.flag, extra = tag }); a.carry -= n; }
                    if (a.vel == 0) a.carry = 0; else busy = true;
                }
            }
            // Sent outside the lock: SendInput runs our own hook, which takes the same lock.
            foreach (var mi in pending) Send(mi);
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
            else if (args[i] == "--accel") accel = double.Parse(args[++i], inv);
            else if (args[i] == "--no-swipe") swipe = false;
            else if (args[i] == "--swipe-reverse") swipeReverse = true;
            else if (args[i] == "--swipe-units") swipeUnits = int.Parse(args[++i]);
            else if (args[i] == "--start-steps") startSteps = int.Parse(args[++i]);
            else if (args[i] == "--start-ms") startMs = int.Parse(args[++i]);
            else if (args[i] == "--trace") trace = new StreamWriter(Path.Combine(Path.GetTempPath(), "ScrollGuard-trace.log"), true, System.Text.Encoding.ASCII, 1 << 16);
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
    static long lastEventMs;
    static int SelfTest()
    {
        int events = 0, total = 0;
        // The observer also swallows the test's own input, so it never reaches the user's windows.
        HookProc observer = (c, w, l) =>
        {
            if (c < 0) return CallNextHookEx(IntPtr.Zero, c, w, l);
            var d = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
            bool ours = d.extra == tag, foreign = (d.extra.ToInt64() & TagMask) == TagBase, injected = (d.flags & 1) != 0;
            if (!injected || (foreign && !ours)) return CallNextHookEx(IntPtr.Zero, c, w, l);
            if (w.ToInt32() == WM_MOUSEWHEEL) { lastEventMs = clock.ElapsedMilliseconds; Interlocked.Increment(ref events); Interlocked.Add(ref total, (short)(d.mouseData >> 16)); }
            return (IntPtr)1;
        };
        testMode = true;
        int navBack = 0, navFwd = 0;
        navigate = (back, pt) => { if (back) Interlocked.Increment(ref navBack); else Interlocked.Increment(ref navFwd); };
        StartGuard();
        uint obsTid = 0, grdTid = 0;
        var t1 = new Thread(() => { obsTid = GetCurrentThreadId(); RunHook(observer); }) { IsBackground = true }; t1.Start();
        Thread.Sleep(300);
        var t2 = new Thread(() => { grdTid = GetCurrentThreadId(); RunHook(guardProc); }) { IsBackground = true }; t2.Start();
        Thread.Sleep(300);

        int fails = 0, flickTotal = 0;
        Action<string, bool> report = (name, ok) => { Console.WriteLine((ok ? "PASS " : "FAIL ") + name + "  [events " + events + ", total " + total + "]"); if (!ok) fails++; };
        Action reset = () => { Thread.Sleep(smooth ? 2500 : 600); events = 0; total = 0; };

        double accelSaved = accel; accel = 0; // exact totals below; acceleration has its own test
        reset(); Wheel(); Thread.Sleep(20); Wheel(); Thread.Sleep(smooth ? 2000 : 200);
        report("scroll while mouse is still gets through" + (smooth ? ", smoothly, at full distance" : ""),
               total == -240 && (!smooth || events >= 5));

        if (smooth)
        {
            reset(); Wheel(); Thread.Sleep(20); Wheel(); long lifted = clock.ElapsedMilliseconds; Thread.Sleep(1500);
            report("a slow scroll stops within 0.3 s of the last step  [stopped after " + (lastEventMs - lifted) + " ms]", total == -240 && lastEventMs - lifted < 300);
        }

        reset(); Wheel(); Thread.Sleep(smooth ? 1500 : 300);
        report("a lone scroll step (touching the mouse) is dropped", total == 0);

        reset(); Wheel(); Wheel(-120, true); Thread.Sleep(20); Wheel(120, true); Thread.Sleep(smooth ? 1500 : 300);
        report("mixed vertical and horizontal steps (grabbing) are dropped", total == 0);

        reset(); Move(10, 0); Thread.Sleep(20); Move(10, 0); Thread.Sleep(20); Wheel(); Thread.Sleep(20); Wheel(); Thread.Sleep(smooth ? 1500 : 200);
        report("scroll right after moving the mouse (grab) is dropped", total == 0);

        reset(); Wheel(); Thread.Sleep(20); Wheel(); Thread.Sleep(150); Move(3, 0); Thread.Sleep(20); Move(3, 0); Thread.Sleep(20); Wheel(); Thread.Sleep(smooth ? 2000 : 200);
        report("scroll that continues a gesture despite a nudge gets through", total == -360);

        reset(); Move(1, 0); Thread.Sleep(20); Move(1, 0); Thread.Sleep(20); Wheel(); Thread.Sleep(20); Wheel(); Thread.Sleep(smooth ? 2000 : 200);
        report("scroll after a 2 px jiggle gets through", total == -240);

        if (smooth)
        {
            reset(); for (int i = 0; i < 8; i++) { Wheel(); Thread.Sleep(12); } Thread.Sleep(2500);
            flickTotal = total;
            report("fast flick keeps gliding past its input (-960)", total < -960 * 1.2);

            reset(); for (int i = 0; i < 8; i++) { Wheel(); Thread.Sleep(12); } Thread.Sleep(400); Move(10, 0); Thread.Sleep(20); Move(10, 0); Thread.Sleep(2500);
            report("moving the mouse stops a glide", total > flickTotal * 0.9);
            accel = accelSaved;
            reset(); for (int i = 0; i < 8; i++) { Wheel(); Thread.Sleep(12); } Thread.Sleep(2500);
            report("fast scrolling is accelerated", total < flickTotal * 1.3);
        }
        reset(); for (int i = 0; i < 5; i++) { Wheel(-120, true); Thread.Sleep(15); } Thread.Sleep(400);
        Console.WriteLine((navBack == 1 && navFwd == 0 ? "PASS " : "FAIL ") + "quick horizontal swipe goes Back once  [back " + navBack + ", forward " + navFwd + "]");
        if (!(navBack == 1 && navFwd == 0)) fails++;
        reset(); navBack = 0; for (int i = 0; i < 3; i++) { Wheel(-120, true); Thread.Sleep(15); } Thread.Sleep(400);
        Console.WriteLine((navBack == 0 ? "PASS " : "FAIL ") + "a short horizontal scroll does not navigate  [back " + navBack + "]");
        if (navBack != 0) fails++;
        Thread.Sleep(smooth ? 2500 : 600);
        PostThreadMessage(obsTid, 0x12, IntPtr.Zero, IntPtr.Zero); PostThreadMessage(grdTid, 0x12, IntPtr.Zero, IntPtr.Zero);
        Console.WriteLine(fails == 0 ? "ALL PASS" : fails + " FAILED");
        return fails;
    }

    static void Send(MOUSEINPUT mi) { var a = new[] { new INPUT { type = 0, mi = mi } }; SendInput(1, a, Marshal.SizeOf(typeof(INPUT))); }
    // Absolute positions: the self-test swallows its moves, so the real cursor never follows a relative one.
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    static POINT testPos; static bool testPosSet;
    static void Move(int dx, int dy)
    {
        if (!testPosSet) { GetCursorPos(out testPos); testPosSet = true; }
        testPos.x += dx; testPos.y += dy;
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        Send(new MOUSEINPUT { dx = (testPos.x * 65535 + w / 2) / (w - 1), dy = (testPos.y * 65535 + h / 2) / (h - 1), flags = 0x8001 });
    }
    static void Wheel(int delta = -120, bool horizontal = false) { Send(new MOUSEINPUT { mouseData = delta, flags = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL }); }
}
