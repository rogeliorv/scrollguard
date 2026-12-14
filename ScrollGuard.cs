// ScrollGuard: makes an Apple Magic Mouse on Windows scroll like macOS. Apple's driver only sends
// coarse wheel steps, so this filters strays (grabbing, clicking), locks each gesture to one axis and
// replays it as smooth high-resolution scrolling with speed-based acceleration and momentum.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

// The scrolling model. Pure: fed timestamped input (ms), emits wheel units from Tick. No Win32, so
// the self-test and --replay drive it with synthetic or recorded time.
class Engine
{
    public double MovePx = 4, MoveMs = 120;           // pointer travel that means "moving the mouse"
    public double HoldMs = 150, StillMs = 300;         // lone-step hold (a click may follow); stillness to release it
    public double ClickMs = 200, EndMs = 250;          // ignore new gestures after a click; gesture end gap
    public double RescueStillMs = 60, RescuePx = 8, RescueMaxMs = 300;
    public double TrackTau = 50;                       // ms, how closely output follows the finger
    public double GainRef = 3000, GainExp = 0.6, GainMin = 0.7, GainMax = 2.0, FirstSpeed = 1500;
    public double GlideFrom = 4000, GlideFull = 8000, GlideK = 0.15, GlideTau = 350, GlideMax = 2400, GlideStop = 12;
    public double SwipeUnits = 480, SwipeMs = 400;
    public bool Swipe = true, Smooth = true;
    public bool SwipeHere = true;                      // host: a browser is under the pointer
    public int Dropped;                                // steps thrown away as strays (for --log)

    public readonly List<int[]> Out = new List<int[]>(); // {axis 0=V 1=H, units}
    public int Navigate;                                 // set to -1/+1 by a swipe; the host clears it

    struct Ev { public double t; public bool h; public int d; public Ev(double t, bool h, int d) { this.t = t; this.h = h; this.d = d; } }
    readonly List<double[]> moves = new List<double[]>(); // {t, x, y}
    readonly List<Ev> pend = new List<Ev>(), hist = new List<Ev>();
    double lastButton = -1e9, pendStart, lastStep = -1e9, gestureStart, swipeSum, lastTick = double.NaN;
    bool pendMoved, active, axisH, swiped;
    readonly double[] P = new double[2], vm = new double[2], carry = new double[2];

    public bool Active { get { return active; } }
    public bool Busy { get { return pend.Count > 0 || active || P[0] != 0 || P[1] != 0 || vm[0] != 0 || vm[1] != 0; } }
    public double PendingDeadline { get { return pend.Count == 0 ? double.PositiveInfinity : pendStart + (pendMoved ? RescueMaxMs : HoldMs); } }

    double Travel(double from, double to)
    {
        // Measured from where the pointer was when the window opened, so one jump into it counts.
        double[] first = null; double max = 0;
        foreach (var m in moves)
        {
            if (m[0] > to) break;
            if (m[0] < from) { first = m; continue; }
            if (first == null) { first = m; continue; }
            max = Math.Max(max, Math.Abs(m[1] - first[1]) + Math.Abs(m[2] - first[2]));
        }
        return max;
    }
    bool Moving(double t) { return Travel(t - MoveMs, t) >= MovePx; }

    public void Move(double t, int x, int y)
    {
        moves.Add(new[] { t, x, y });
        if (moves.Count > 64 && t - moves[1][0] > 600)
        {
            int keep = moves.FindLastIndex(m => t - m[0] > 600); // the newest old sample stays as a baseline
            moves.RemoveRange(0, keep);
        }
        if (Moving(t) && (!active || t - lastStep > 60)) { StopMomentum(); P[0] = P[1] = 0; active = false; } // grabbing stops a glide
    }

    public void Button(double t)
    {
        lastButton = t;
        Dropped += pend.Count;
        pend.Clear();
        active = false;
        StopMomentum(); P[0] = P[1] = 0;
    }

    // Returns true when the original step should reach the app unchanged (Ctrl held: zoom, not scroll).
    public bool Step(double t, bool h, int d, bool ctrl)
    {
        if (ctrl) { pend.Clear(); active = false; StopAll(); return true; }
        if (active && t - lastStep > EndMs) active = false;
        if (active)
        {
            if (h == axisH) Feed(t, d); // axis lock: off-axis steps are ignored until the gesture ends
            return false;
        }
        if (t - lastButton < ClickMs) { Dropped += pend.Count + 1; pend.Clear(); return false; }
        StopMomentum(); // a new touch catches a glide
        if (pend.Count == 0) { pendStart = t; pendMoved = false; }
        if (Moving(t)) pendMoved = true;
        pend.Add(new Ev(t, h, d));
        TryStart(t, false);
        return false;
    }

    void TryStart(double t, bool timeout)
    {
        int nv = 0, nh = 0;
        foreach (var e in pend) if (e.h) nh++; else nv++;
        bool h = nh > nv;
        int pos = 0, neg = 0;
        foreach (var e in pend) if (e.h == h) { if (e.d > 0) pos++; else neg++; }
        int n = Math.Max(pos, neg), other = h ? nv : nh;
        int sign = pos >= neg ? 1 : -1;
        bool ok;
        if (pendMoved) ok = n >= 3 && other * 3 <= n && Travel(t - RescueStillMs, t) < RescuePx;
        else if (timeout) ok = pend.Count == 1 && Travel(pendStart - StillMs, t) < MovePx;
        else ok = n >= 2 && other * 3 <= n && (other == 0 || n >= 3);
        if (!ok) return;
        var steps = pend.FindAll(e => e.h == h && Math.Sign(e.d) == sign);
        pend.Clear();
        active = true; axisH = h; gestureStart = steps[0].t; hist.Clear(); swipeSum = 0; swiped = false;
        foreach (var e in steps) Feed(e.t, e.d);
    }

    double Speed()
    {
        int n = hist.Count;
        if (n < 2) return FirstSpeed;
        int k = Math.Min(4, n);
        double span = Math.Max(16, hist[n - 1].t - hist[n - k].t), dist = 0;
        for (int i = n - k + 1; i < n; i++) dist += Math.Abs(hist[i].d);
        return dist / span * 1000;
    }

    public double Gain(double s) { return Math.Max(GainMin, Math.Min(GainMax, Math.Pow(s / GainRef, GainExp))); }

    void Feed(double t, int d)
    {
        int a = axisH ? 1 : 0;
        if (hist.Count > 0 && Math.Sign(d) != Math.Sign(hist[hist.Count - 1].d)) { hist.Clear(); P[a] = 0; vm[a] = 0; carry[a] = 0; }
        hist.Add(new Ev(t, axisH, d));
        if (hist.Count > 4) hist.RemoveAt(0);
        lastStep = Math.Max(lastStep, t);
        if (axisH && Swipe && SwipeHere && !swiped)
        {
            swipeSum += d;
            if (Math.Abs(swipeSum) >= SwipeUnits && t - gestureStart <= SwipeMs)
            {
                swiped = true; Navigate = Math.Sign(swipeSum); P[a] = 0; vm[a] = 0; carry[a] = 0;
            }
        }
        if (swiped) return; // the page navigates instead of scrolling, as on a Mac
        if (!Smooth) { Out.Add(new[] { a, d }); return; }
        double s = Speed(), g = Gain(s);
        P[a] += d * g;
        // Momentum grows continuously with speed and is re-anchored by every step, so it takes over
        // from the last step without a lift timer (no stall-then-surge) and fades with GlideTau.
        double m = Math.Max(0, Math.Min(1, (s - GlideFrom) / (GlideFull - GlideFrom)));
        double v = Math.Sign(d) * m * GlideK * s * g / 1000.0;
        if (Math.Abs(v) * GlideTau > GlideMax) v = Math.Sign(d) * GlideMax / GlideTau;
        vm[a] = v;
    }

    void StopMomentum() { vm[0] = vm[1] = 0; }
    void StopAll() { for (int a = 0; a < 2; a++) { P[a] = 0; vm[a] = 0; carry[a] = 0; } }

    public void Tick(double t)
    {
        double dt = double.IsNaN(lastTick) ? 0 : t - lastTick;
        lastTick = t;
        if (pend.Count > 0 && t >= PendingDeadline)
        {
            if (!pendMoved) TryStart(t, true);
            Dropped += pend.Count;
            pend.Clear();
        }
        if (active && t - lastStep > EndMs) active = false;
        if (dt <= 0) return;
        if (dt > 50) dt = 8; // first tick after an idle wait: don't emit everything queued at once
        for (int a = 0; a < 2; a++)
        {
            double emit = P[a] * (1 - Math.Exp(-dt / TrackTau));
            P[a] -= emit;
            if (Math.Abs(P[a]) < 1) { emit += P[a]; P[a] = 0; }
            if (vm[a] != 0)
            {
                double v0 = vm[a];
                vm[a] *= Math.Exp(-dt / GlideTau);
                emit += (v0 - vm[a]) * GlideTau;
                if (Math.Abs(vm[a]) * GlideTau < GlideStop) { emit += vm[a] * GlideTau; vm[a] = 0; } // no pixel crawl at the end
            }
            carry[a] += emit;
            int n = (int)carry[a];
            if (n != 0) { Out.Add(new[] { a, n }); carry[a] -= n; }
            if (P[a] == 0 && vm[a] == 0) carry[a] = 0;
        }
    }
}

static class ScrollGuard
{
    const int WH_MOUSE_LL = 14, WM_MOUSEMOVE = 0x200, WM_MOUSEWHEEL = 0x20A, WM_MOUSEHWHEEL = 0x20E, WM_APP = 0x8000;
    const int MOUSEEVENTF_WHEEL = 0x800, MOUSEEVENTF_HWHEEL = 0x1000;

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public int mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr h; public uint m; public IntPtr w, l; public int t; public POINT p; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy, mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public int type; public MOUSEINPUT mi; }
    delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint tid);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint a, uint b);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint tid, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    // Injected output carries this tag so our hook lets it through; the low 16 bits are the process id.
    const long TagMask = 0x7FFF0000, TagBase = 0x5C600000;
    static readonly IntPtr tag = (IntPtr)(TagBase | (Process.GetCurrentProcess().Id & 0xFFFF));
    static readonly string[] browsers = { "msedge", "chrome", "firefox", "brave", "opera", "vivaldi", "arc" };
    static readonly HashSet<string> coarseApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    static readonly Engine engine = new Engine();
    static readonly object gate = new object();
    static readonly AutoResetEvent wake = new AutoResetEvent(false);
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static bool testMode, swipeReverse, log, traceOn, unitOnly;
    static readonly BlockingCollection<string> io = new BlockingCollection<string>();
    static string logPath = Path.Combine(Path.GetTempPath(), "ScrollGuard.log");
    static string tracePath = Path.Combine(Path.GetTempPath(), "ScrollGuard-trace.log");
    static HookProc guardProc;
    static IntPtr hook;
    static uint hookTid;
    static int lastHookTick;
    static long passUntil = -1; // after SendInput is refused (elevated window), let real steps through
    static POINT lastPt;

    static IntPtr Guard(int code, IntPtr w, IntPtr l)
    {
        lastHookTick = Environment.TickCount;
        if (code < 0) return CallNextHookEx(IntPtr.Zero, code, w, l);
        var d = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
        if ((d.extra.ToInt64() & TagMask) == TagBase) return CallNextHookEx(IntPtr.Zero, code, w, l);
        if (testMode && (d.flags & 1) == 0) return CallNextHookEx(IntPtr.Zero, code, w, l); // self-test ignores real hardware
        long now = clock.ElapsedMilliseconds;
        int msg = w.ToInt32();
        bool swallow = false;
        if (msg == WM_MOUSEMOVE)
        {
            lastPt = d.pt;
            if (traceOn) io.Add("T\t" + now + "\tM\t" + d.pt.x + "\t" + d.pt.y);
            lock (gate) engine.Move(now, d.pt.x, d.pt.y);
        }
        else if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL)
        {
            short delta = (short)(d.mouseData >> 16);
            bool h = msg == WM_MOUSEHWHEEL, ctrl = GetAsyncKeyState(0x11) < 0;
            if (traceOn) io.Add("T\t" + now + "\t" + (h ? "H" : "V") + "\t" + delta + (ctrl ? "\tctrl" : ""));
            if (now < passUntil) return CallNextHookEx(IntPtr.Zero, code, w, l);
            lock (gate) swallow = !engine.Step(now, h, delta, ctrl);
            wake.Set();
        }
        else if (msg >= 0x201 && msg <= 0x20D)
        {
            if (traceOn) io.Add("T\t" + now + "\tB\t" + msg.ToString("X"));
            if (msg == 0x201 || msg == 0x204 || msg == 0x207 || msg == 0x20B) lock (gate) engine.Button(now);
        }
        return swallow ? (IntPtr)1 : CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    static void Animate()
    {
        timeBeginPeriod(1);
        var send = new List<int[]>();
        while (true)
        {
            bool here = BrowserUnderPointer();
            int nav; bool busy, dropped;
            lock (gate)
            {
                engine.SwipeHere = here;
                long now = clock.ElapsedMilliseconds;
                engine.Tick(now);
                send.Clear(); send.AddRange(engine.Out); engine.Out.Clear();
                nav = engine.Navigate; engine.Navigate = 0;
                dropped = engine.Dropped > 0; if (dropped && log) io.Add("L\t" + DateTime.Now.ToString("HH:mm:ss.fff") + " dropped " + engine.Dropped + " scroll step(s)"); engine.Dropped = 0;
                busy = engine.Busy;
            }
            // Sent outside the lock: SendInput runs our own hook, which takes the same lock.
            foreach (var o in send) Emit(o[0] == 1, o[1]);
            if (nav != 0) { bool back = (nav < 0) != swipeReverse; POINT p = lastPt; ThreadPool.QueueUserWorkItem(_ => NavigateBrowser(back, p)); }
            if (log && nav != 0) io.Add("L\t" + DateTime.Now.ToString("HH:mm:ss.fff") + " swipe " + (nav < 0 ? "left" : "right"));
            if (busy) Thread.Sleep(8); // ~120 Hz output; a pending hold also resolves on this beat
            else wake.WaitOne();
        }
    }

    static IntPtr browserHwnd; static bool browserHit;
    static bool BrowserUnderPointer()
    {
        POINT p; GetCursorPos(out p);
        IntPtr hw = GetAncestor(WindowFromPoint(p), 2);
        if (hw != browserHwnd) { browserHwnd = hw; browserHit = Array.IndexOf(browsers, ProcessName(hw)) >= 0; }
        return browserHit;
    }
    static string ProcessName(IntPtr hw)
    {
        uint pid; GetWindowThreadProcessId(hw, out pid);
        try { using (var pr = Process.GetProcessById((int)pid)) return pr.ProcessName.ToLowerInvariant(); } catch { return ""; }
    }

    static readonly int[] coarseAcc = new int[2];
    static IntPtr coarseHwnd; static bool coarseHit;
    static void Emit(bool h, int units)
    {
        if (coarseApps.Count > 0)
        {
            POINT p; GetCursorPos(out p);
            IntPtr hw = GetAncestor(WindowFromPoint(p), 2);
            if (hw != coarseHwnd) { coarseHwnd = hw; coarseHit = coarseApps.Contains(ProcessName(hw)); coarseAcc[0] = coarseAcc[1] = 0; }
            if (coarseHit)
            {
                int a = h ? 1 : 0;
                if (coarseAcc[a] * units < 0) coarseAcc[a] = 0;
                coarseAcc[a] += units;
                if (Math.Abs(coarseAcc[a]) < 60) return;
                units = (int)Math.Round(coarseAcc[a] / 120.0, MidpointRounding.AwayFromZero) * 120; coarseAcc[a] -= units;
            }
        }
        if (Send(new MOUSEINPUT { mouseData = units, flags = h ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL, extra = tag }) == 0)
            passUntil = clock.ElapsedMilliseconds + 2000;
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

    // Trace and log writes happen here, never on the hook thread (a slow hook gets removed by Windows).
    static void Writer()
    {
        StreamWriter trace = null;
        while (true)
        {
            try
            {
                if (traceOn && trace == null) trace = new StreamWriter(tracePath, true, System.Text.Encoding.ASCII, 1 << 16);
                string s;
                if (!io.TryTake(out s, 1000)) { if (trace != null) trace.Flush(); continue; }
                if (s[0] == 'T') { if (trace != null) trace.WriteLine(s.Substring(2)); }
                else File.AppendAllText(logPath, s.Substring(2) + "\r\n");
            }
            catch (Exception) { trace = null; Thread.Sleep(1000); } // a locked file must not kill the process
        }
    }

    // Windows silently unhooks a low-level hook that once ran too long. If the pointer moved but the hook
    // saw nothing, install it again (on the hook thread, via a posted message).
    static void Watchdog()
    {
        POINT last; GetCursorPos(out last); int seen = lastHookTick;
        while (true)
        {
            Thread.Sleep(2000);
            POINT p; GetCursorPos(out p);
            bool moved = p.x != last.x || p.y != last.y;
            if (moved && lastHookTick == seen) PostThreadMessage(hookTid, WM_APP, IntPtr.Zero, IntPtr.Zero);
            last = p; seen = lastHookTick;
        }
    }

    static void RunHook(HookProc fn, bool rehookable, ManualResetEvent ready = null)
    {
        IntPtr h = SetWindowsHookEx(WH_MOUSE_LL, fn, GetModuleHandle(null), 0);
        if (h == IntPtr.Zero) throw new Exception("SetWindowsHookEx failed: " + Marshal.GetLastWin32Error());
        if (ready != null) ready.Set();
        if (rehookable) { hook = h; hookTid = GetCurrentThreadId(); }
        MSG m;
        while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0)
        {
            if (rehookable && m.m == WM_APP)
            {
                UnhookWindowsHookEx(hook);
                hook = SetWindowsHookEx(WH_MOUSE_LL, fn, GetModuleHandle(null), 0);
                lastHookTick = Environment.TickCount;
                if (log) io.Add("L\t" + DateTime.Now.ToString("HH:mm:ss.fff") + " hook reinstalled");
            }
        }
    }

    static void StartThreads(bool watchdog)
    {
        new Thread(Animate) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
        new Thread(Writer) { IsBackground = true }.Start();
        if (watchdog) new Thread(Watchdog) { IsBackground = true }.Start();
        guardProc = Guard;
    }

    static int Main(string[] args)
    {
        var inv = CultureInfo.InvariantCulture;
        string replay = null; bool selftest = false;
        var e = engine;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                Func<double> num = () => double.Parse(args[++i], inv);
                if (a == "--move-ms") e.MoveMs = num();
                else if (a == "--move-px") e.MovePx = num();
                else if (a == "--hold-ms") e.HoldMs = num();
                else if (a == "--click-ms") e.ClickMs = num();
                else if (a == "--end-ms") e.EndMs = num();
                else if (a == "--track-ms") e.TrackTau = num();
                else if (a == "--gain-min") e.GainMin = num();
                else if (a == "--gain-max") e.GainMax = num();
                else if (a == "--gain-exp") e.GainExp = num();
                else if (a == "--gain-ref") e.GainRef = num();
                else if (a == "--glide") e.GlideK = num();
                else if (a == "--glide-ms") e.GlideTau = num();
                else if (a == "--glide-from") e.GlideFrom = num();
                else if (a == "--glide-full") e.GlideFull = num();
                else if (a == "--no-smooth") e.Smooth = false;
                else if (a == "--no-swipe") e.Swipe = false;
                else if (a == "--swipe-reverse") swipeReverse = true;
                else if (a == "--swipe-units") e.SwipeUnits = num();
                else if (a == "--coarse-apps") foreach (var n in args[++i].Split(',')) coarseApps.Add(n.Trim().Replace(".exe", "").ToLowerInvariant());
                else if (a == "--trace") traceOn = true;
                else if (a == "--log") log = true;
                else if (a == "--selftest") selftest = true;
                else if (a == "--unit") { selftest = true; unitOnly = true; }
                else if (a == "--replay") replay = args[++i];
                else throw new ArgumentException("unknown option " + a);
            }
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 2; }
        if (replay != null) return Replay(replay);
        if (selftest) return SelfTest();
        bool created;
        using (new Mutex(true, @"Local\ScrollGuard", out created))
        {
            if (!created) return 0; // already running
            StartThreads(true);
            RunHook(guardProc, true);
        }
        return 0;
    }

    // Feeds a recorded --trace file through a fresh Engine with simulated time; nothing is injected.
    // Prints one line per input gesture (steps split on 300 ms gaps) for offline analysis.
    static int Replay(string path)
    {
        var inv = CultureInfo.InvariantCulture;
        var ev = new List<string[]>();
        foreach (var line in File.ReadLines(path)) { var f = line.Split('\t'); if (f.Length >= 3) ev.Add(f); }
        var e = engine;
        var outs = new List<double[]>(); // {t, axis, units}
        double t = double.Parse(ev[0][0], inv);
        e.Tick(t);
        Action<double> advance = (to) =>
        {
            while (t + 8 <= to && (e.Busy || t + 8 >= e.PendingDeadline))
            {
                t += 8; e.Tick(t);
                foreach (var o in e.Out) outs.Add(new double[] { t, o[0], o[1] }); e.Out.Clear(); e.Navigate = 0;
            }
            if (t < to) { t = to; e.Tick(t); foreach (var o in e.Out) outs.Add(new double[] { t, o[0], o[1] }); e.Out.Clear(); }
        };
        var steps = new List<double[]>(); // {t, h, d, ctrl}
        var buttons = new List<double>();
        var moves = new List<double[]>();
        double offset = 0, prevRaw = double.Parse(ev[0][0], inv);
        foreach (var f in ev)
        {
            double raw = double.Parse(f[0], inv);
            if (raw < prevRaw) offset += prevRaw - raw + 10000; // a new run restarted the clock
            prevRaw = raw;
            double et = raw + offset;
            advance(et);
            if (f[1] == "M") { moves.Add(new[] { et, double.Parse(f[2], inv), double.Parse(f[3], inv) }); e.Move(et, int.Parse(f[2]), int.Parse(f[3])); }
            else if (f[1] == "B") { buttons.Add(et); string m = f[2]; if (m == "201" || m == "204" || m == "207" || m == "20B") e.Button(et); }
            else if (f[1] == "V" || f[1] == "H")
            {
                bool ctrl = f.Length > 3 && f[3] == "ctrl";
                steps.Add(new[] { et, f[1] == "H" ? 1 : 0, double.Parse(f[2], inv), ctrl ? 1 : 0 });
                e.Step(et, f[1] == "H", int.Parse(f[2]), ctrl);
                foreach (var o in e.Out) outs.Add(new double[] { t, o[0], o[1] }); e.Out.Clear();
            }
        }
        advance(t + 5000);
        Console.WriteLine("t0\tnV\tnH\tinDom\tbtn150\ttravPre\ttravDur\tdurMs\tout\toutV\toutH\tfirstOutMs\tstopAfterMs");
        int gi = 0;
        while (gi < steps.Count)
        {
            int gj = gi;
            while (gj + 1 < steps.Count && steps[gj + 1][0] - steps[gj][0] <= 300) gj++;
            double t0 = steps[gi][0], t1 = steps[gj][0], next = gj + 1 < steps.Count ? steps[gj + 1][0] : double.MaxValue;
            int nv = 0, nh = 0; double sv = 0, sh = 0;
            for (int k = gi; k <= gj; k++) { if (steps[k][1] == 1) { nh++; sh += Math.Abs(steps[k][2]); } else { nv++; sv += Math.Abs(steps[k][2]); } }
            bool btn = buttons.Exists(b => b >= t0 - 150 && b <= t1 + 150);
            Func<double, double, double> trav = (a, b) =>
            {
                double[] first = null; double mx = 0;
                foreach (var m in moves) { if (m[0] < a || m[0] > b) continue; if (first == null) { first = m; continue; } mx = Math.Max(mx, Math.Abs(m[1] - first[1]) + Math.Abs(m[2] - first[2])); }
                return mx;
            };
            double ov = 0, oh = 0, firstOut = -1, lastOut = -1;
            foreach (var o in outs)
            {
                if (o[0] < t0 || o[0] >= next) continue;
                if (o[1] == 1) oh += Math.Abs(o[2]); else ov += Math.Abs(o[2]);
                if (firstOut < 0) firstOut = o[0] - t0;
                lastOut = o[0] - t1;
            }
            Console.WriteLine(string.Join("\t", new[] { t0.ToString(inv), nv.ToString(), nh.ToString(), Math.Max(sv, sh).ToString(inv), btn ? "1" : "0",
                trav(t0 - 120, t0).ToString(inv), trav(t0, t1).ToString(inv), (t1 - t0).ToString(inv), (ov + oh).ToString(inv), ov.ToString(inv), oh.ToString(inv),
                firstOut.ToString(inv), lastOut.ToString(inv) }));
            gi = gj + 1;
        }
        return 0;
    }

    static int fails;
    static void Check(string name, bool ok, string detail)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (detail == null ? "" : "  [" + detail + "]"));
        if (!ok) fails++;
    }

    // Runs a synthetic input script through a fresh Engine. Script items: {t, kind, a, b}
    // kind 0 = wheel (a: 1 horizontal, b: delta), 1 = move to (a, b), 2 = click.
    class Sim
    {
        public Engine E = new Engine();
        public List<double[]> Out = new List<double[]>(); // {t, axis, units}
        public int Nav;
        double t;
        public Sim() { E.Tick(0); }
        public void Run(double to)
        {
            while (t + 4 <= to) { t += 4; E.Tick(t); Collect(); }
            if (t < to) { t = to; E.Tick(t); Collect(); }
        }
        void Collect() { foreach (var o in E.Out) Out.Add(new double[] { t, o[0], o[1] }); E.Out.Clear(); if (E.Navigate != 0) Nav += E.Navigate; E.Navigate = 0; }
        public void Wheel(double at, int d, bool h = false) { Run(at); E.Step(at, h, d, false); Collect(); }
        public void Move(double at, int x, int y) { Run(at); E.Move(at, x, y); }
        public void Click(double at) { Run(at); E.Button(at); }
        public double Total(int axis) { double s = 0; foreach (var o in Out) if (o[1] == axis) s += o[2]; return s; }
        public double First() { return Out.Count == 0 ? -1 : Out[0][0]; }
        public double Last() { return Out.Count == 0 ? -1 : Out[Out.Count - 1][0]; }
    }

    static int SelfTest()
    {
        var inv = CultureInfo.InvariantCulture;
        Sim s;
        // still pointer for the stillness checks
        Func<Sim> still = () => { var x = new Sim(); x.Move(0, 500, 500); x.Move(1, 500, 500); return x; };

        s = still(); s.Wheel(1000, -120); s.Wheel(1022, -120); s.Run(3000);
        Check("two quick steps start at once and scroll", s.First() >= 1000 && s.First() - 1022 <= 12 && s.Total(0) < -150,
            "first output " + (s.First() - 1000) + " ms after first step, total " + s.Total(0));

        s = still(); s.Wheel(1000, -120); s.Run(3000);
        Check("a lone step with a still pointer is released after the hold", s.Total(0) < -60 && s.First() >= 1000 + 150 && s.First() <= 1000 + 160,
            "total " + s.Total(0) + ", first output at +" + (s.First() - 1000) + " ms");

        s = still(); s.Move(990, 520, 500); s.Wheel(1000, -120); s.Run(3000);
        Check("a lone step right after moving the mouse is dropped", s.Total(0) == 0, "total " + s.Total(0));

        s = still(); for (int i = 0; i < 6; i++) s.Move(1000 + i * 20, 500 + i * 6, 500); s.Wheel(1030, -120); s.Wheel(1050, -120); s.Wheel(1070, -120); s.Wheel(1090, -120); s.Run(3000);
        Check("a grab burst (steps while the mouse moves) is dropped", s.Total(0) == 0 && s.Total(1) == 0, "total " + s.Total(0));

        s = still(); s.Move(1000, 540, 500); s.Move(1010, 560, 500); s.Wheel(1020, -120); s.Wheel(1100, -120); s.Wheel(1120, -120); s.Wheel(1140, -120); s.Run(3000);
        Check("move, stop, then scroll: rescued once the pointer is still", s.Total(0) < -300, "total " + s.Total(0));

        s = still(); s.Click(1000); s.Wheel(1100, -120); s.Wheel(1120, -120); s.Run(2000); double clickDrop = s.Total(0);
        s.Wheel(2300, -120); s.Wheel(2320, -120); s.Run(4000);
        Check("steps within 200 ms of a click are dropped, later ones pass", clickDrop == 0 && s.Total(0) < -150, "near click " + clickDrop + ", after " + s.Total(0));

        s = still(); for (int i = 0; i < 6; i++) s.Wheel(1000 + i * 30, -120); s.Wheel(1050, 120, true); s.Wheel(1110, -120, true); s.Run(3000);
        Check("axis lock: sideways steps inside a vertical scroll are ignored", s.Total(1) == 0 && s.Total(0) < -500, "V " + s.Total(0) + ", H " + s.Total(1));

        s = still(); s.Wheel(1000, -120); s.Wheel(1020, -120); s.Wheel(1170, -120); s.Wheel(1190, 120, true); s.Run(3000);
        Check("a 150 ms pause keeps the gesture and its axis lock", s.Total(1) == 0 && s.Total(0) < -250, "V " + s.Total(0) + ", H " + s.Total(1));

        s = still(); for (int i = 0; i < 4; i++) s.Wheel(1000 + i * 100, -120); s.Run(4000);
        double slowIn = 480, slowOut = -s.Total(0);
        Check("a slow scroll stops soon after the last step, with no glide", s.Last() - 1300 <= 250 && slowOut <= slowIn * 1.0,
            "stopped " + (s.Last() - 1300) + " ms after last step, out/in " + (slowOut / slowIn).ToString("0.00", inv));

        // Output/input ratio across steady swipe speeds must rise smoothly (no cliff).
        double prev = 0, worstJump = 0; bool monotonic = true; var ratios = new List<string>();
        for (int sp = 1000; sp <= 16000; sp += 1000)
        {
            s = still(); double gap = 120.0 * 1000 / sp; int n = 8;
            for (int i = 0; i < n; i++) s.Wheel(1000 + i * gap, -120);
            s.Run(8000);
            double r = -s.Total(0) / (n * 120.0);
            if (r < prev - 0.01) monotonic = false;
            if (prev > 0) worstJump = Math.Max(worstJump, r / prev - 1);
            prev = r; ratios.Add(sp / 1000 + "k:" + r.ToString("0.00", inv));
        }
        Check("distance grows smoothly with swipe speed (no momentum cliff)", monotonic && worstJump < 0.35, string.Join(" ", ratios));

        s = still(); for (int i = 0; i < 8; i++) s.Wheel(1000 + i * 12, -120); s.Run(1250); double atCatch = s.Total(0);
        s.Move(1250, 510, 500); s.Move(1254, 520, 500); s.Run(4000);
        Check("grabbing the mouse during a glide stops it", Math.Abs(s.Total(0) - atCatch) < 30, "moved " + (s.Total(0) - atCatch) + " after the grab");

        s = still(); for (int i = 0; i < 8; i++) s.Wheel(1000 + i * 12, -120); s.Run(5000);
        double lastStepT = 1084, peakAfter = 0, prevRate = double.MaxValue; bool dip = false; var buckets = new SortedDictionary<int, double>();
        foreach (var o in s.Out) if (o[0] > lastStepT) { int b = (int)((o[0] - lastStepT) / 16); double v; buckets.TryGetValue(b, out v); buckets[b] = v + Math.Abs(o[2]); }
        foreach (var kv in buckets) { if (kv.Value > prevRate * 1.25 && kv.Value > 20) dip = true; prevRate = kv.Value; peakAfter = Math.Max(peakAfter, kv.Value); }
        Check("a flick glides on smoothly, with no stall then surge", !dip && -s.Total(0) > 960 * 1.3, "total " + s.Total(0));

        s = still(); for (int i = 0; i < 5; i++) s.Wheel(1000 + i * 15, -120, true); s.Run(1500); double hAfterNav = s.Total(1); s.Run(3000);
        Check("a quick sideways swipe navigates once and stops scrolling", s.Nav == -1 && Math.Abs(s.Total(1) - hAfterNav) < 1, "nav " + s.Nav + ", H " + s.Total(1));

        s = still(); for (int i = 0; i < 3; i++) s.Wheel(1000 + i * 40, -120, true); s.Run(3000);
        Check("a short sideways scroll does not navigate", s.Nav == 0 && s.Total(1) < 0, "nav " + s.Nav + ", H " + s.Total(1));

        var ie = new Engine(); ie.Tick(0); ie.Step(1000, false, -120, false); ie.Step(1001, false, -120, false); ie.Tick(1600);
        int firstBurst = 0; foreach (var o in ie.Out) firstBurst += o[1];
        Check("the first tick after an idle wait does not dump the scroll at once", Math.Abs(firstBurst) < 60, "first tick emitted " + firstBurst);

        s = still(); s.Wheel(1000, -120); s.Wheel(1010, 120); s.Run(2000);
        Check("opposite steps held together are not released", s.Total(0) == 0, "total " + s.Total(0));

        s = still(); s.E.SwipeHere = false; for (int i = 0; i < 6; i++) s.Wheel(1000 + i * 15, -120, true); s.Run(3000);
        Check("outside a browser a fast sideways scroll keeps scrolling", s.Nav == 0 && s.Total(1) < -600, "nav " + s.Nav + ", H " + s.Total(1));

        var ce = new Engine(); ce.Tick(0);
        Check("Ctrl+scroll passes through unchanged (zoom)", ce.Step(100, false, -120, true), null);

        s = still(); s.Wheel(1000, -120); s.Wheel(1020, -120); s.Wheel(1040, 120); s.Wheel(1060, 120); s.Run(3000);
        Check("reversing direction mid-gesture follows the finger", s.Out.Exists(o => o[2] > 0), "net " + s.Total(0));

        if (!unitOnly) LiveTest();
        Console.WriteLine(fails == 0 ? "ALL PASS" : fails + " FAILED");
        return fails;
    }

    // Plumbing check through the real hook with injected input. The observer, installed first, swallows
    // everything the test injects, so nothing reaches the user's windows.
    static void LiveTest()
    {
        int events = 0, total = 0;
        HookProc observer = (c, w, l) =>
        {
            if (c < 0) return CallNextHookEx(IntPtr.Zero, c, w, l);
            var d = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
            bool ours = d.extra == tag, foreign = (d.extra.ToInt64() & TagMask) == TagBase, injected = (d.flags & 1) != 0;
            if (!injected || (foreign && !ours)) return CallNextHookEx(IntPtr.Zero, c, w, l);
            if (w.ToInt32() == WM_MOUSEWHEEL) { Interlocked.Increment(ref events); Interlocked.Add(ref total, (short)(d.mouseData >> 16)); }
            return (IntPtr)1;
        };
        testMode = true;
        StartThreads(false);
        uint obsTid = 0, grdTid = 0;
        var r1 = new ManualResetEvent(false); var r2 = new ManualResetEvent(false);
        new Thread(() => { obsTid = GetCurrentThreadId(); RunHook(observer, false, r1); }) { IsBackground = true }.Start();
        r1.WaitOne();
        new Thread(() => { grdTid = GetCurrentThreadId(); RunHook(guardProc, false, r2); }) { IsBackground = true }.Start();
        r2.WaitOne(); Thread.Sleep(100);

        Wheel(-120); Thread.Sleep(20); Wheel(-120); Thread.Sleep(1500);
        Check("live: real steps are swallowed and replayed as smooth output", total < -150 && events >= 5, "events " + events + ", total " + total);
        events = 0; total = 0; Thread.Sleep(500);
        Move(15, 0); Thread.Sleep(15); Move(15, 0); Thread.Sleep(15); Wheel(-120); Thread.Sleep(15); Wheel(-120); Thread.Sleep(1500);
        Check("live: steps while the mouse moves are dropped", total == 0, "total " + total);
        PostThreadMessage(grdTid, 0x12, IntPtr.Zero, IntPtr.Zero); Thread.Sleep(100); PostThreadMessage(obsTid, 0x12, IntPtr.Zero, IntPtr.Zero);
    }

    static uint Send(MOUSEINPUT mi) { var a = new[] { new INPUT { type = 0, mi = mi } }; return SendInput(1, a, Marshal.SizeOf(typeof(INPUT))); }
    // Absolute positions: the self-test swallows its moves, so the real cursor never follows a relative one.
    static POINT testPos; static bool testPosSet;
    static void Move(int dx, int dy)
    {
        if (!testPosSet) { GetCursorPos(out testPos); testPosSet = true; }
        testPos.x += dx; testPos.y += dy;
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        Send(new MOUSEINPUT { dx = (testPos.x * 65535 + w / 2) / (w - 1), dy = (testPos.y * 65535 + h / 2) / (h - 1), flags = 0x8001 });
    }
    static void Wheel(int delta) { Send(new MOUSEINPUT { mouseData = delta, flags = MOUSEEVENTF_WHEEL }); }
}
