// ScrollGuard: drops the stray scroll a Magic Mouse sends when you grab and move it.
// A scroll is dropped if the pointer moved recently, unless a scroll gesture is already under way.
// Usage: ScrollGuard.exe [--move-ms 250] [--move-px 4] [--gesture-ms 300] [--log] | --selftest
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

static class ScrollGuard
{
    const int WH_MOUSE_LL = 14, WM_MOUSEMOVE = 0x200, WM_MOUSEWHEEL = 0x20A, WM_MOUSEHWHEEL = 0x20E;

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

    static int moveMs = 250, movePx = 4, gestureMs = 300;
    static bool log;
    static string logPath = Path.Combine(Path.GetTempPath(), "ScrollGuard.log");
    static readonly Queue<long[]> moves = new Queue<long[]>(); // {time, x, y}
    static long lastPassedScroll = long.MinValue / 2;
    static HookProc guardProc;

    // Pure decision so the self-test can check it without real input.
    internal static bool ShouldDrop(long now)
    {
        if (now - lastPassedScroll <= gestureMs) return false;
        while (moves.Count > 0 && now - moves.Peek()[0] > moveMs) moves.Dequeue();
        if (moves.Count < 2) return false;
        long[] first = null, last = null;
        foreach (var m in moves) { if (first == null) first = m; last = m; }
        return Math.Abs(last[1] - first[1]) + Math.Abs(last[2] - first[2]) >= movePx;
    }

    static IntPtr Guard(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            var d = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
            long now = (uint)d.time;
            int msg = w.ToInt32();
            if (msg == WM_MOUSEMOVE) moves.Enqueue(new long[] { now, d.pt.x, d.pt.y });
            else if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL)
            {
                if (ShouldDrop(now))
                {
                    if (log) File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " dropped scroll\r\n");
                    return (IntPtr)1;
                }
                lastPassedScroll = now;
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    static void RunHook(HookProc fn)
    {
        if (SetWindowsHookEx(WH_MOUSE_LL, fn, GetModuleHandle(null), 0) == IntPtr.Zero)
            throw new Exception("SetWindowsHookEx failed: " + Marshal.GetLastWin32Error());
        MSG m;
        while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { }
    }

    static int Main(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--move-ms") moveMs = int.Parse(args[++i]);
            else if (args[i] == "--move-px") movePx = int.Parse(args[++i]);
            else if (args[i] == "--gesture-ms") gestureMs = int.Parse(args[++i]);
            else if (args[i] == "--log") log = true;
            else if (args[i] == "--selftest") return SelfTest();
        }
        bool created;
        using (new Mutex(true, @"Local\ScrollGuard", out created))
        {
            if (!created) return 0; // already running
            guardProc = Guard;
            RunHook(guardProc);
        }
        return 0;
    }

    // Observer hook is installed first, guard second, so the guard sees events first and
    // the observer counts only scrolls the guard let through. Then real input is injected.
    static int SelfTest()
    {
        int seen = 0;
        HookProc observer = (c, w, l) => { if (c >= 0 && w.ToInt32() == WM_MOUSEWHEEL) Interlocked.Increment(ref seen); return CallNextHookEx(IntPtr.Zero, c, w, l); };
        guardProc = Guard;
        uint obsTid = 0, grdTid = 0;
        var t1 = new Thread(() => { obsTid = GetCurrentThreadId(); RunHook(observer); }) { IsBackground = true }; t1.Start();
        Thread.Sleep(300);
        var t2 = new Thread(() => { grdTid = GetCurrentThreadId(); RunHook(guardProc); }) { IsBackground = true }; t2.Start();
        Thread.Sleep(300);

        int fails = 0;
        Func<string, bool, bool> check = (name, expectPass) =>
        {
            int before = seen; Wheel(); Thread.Sleep(150);
            bool passed = seen > before;
            Console.WriteLine((passed == expectPass ? "PASS " : "FAIL ") + name + (passed ? " (scroll got through)" : " (scroll dropped)"));
            if (passed != expectPass) fails++;
            return passed;
        };
        Thread.Sleep(600);
        check("scroll while mouse is still", true);
        Thread.Sleep(600);
        Move(10, 0); Thread.Sleep(20); Move(10, 0); Thread.Sleep(20);
        check("scroll right after moving the mouse (grab)", false);
        Thread.Sleep(600);
        Wheel(); Thread.Sleep(50); Move(3, 0); Thread.Sleep(20); Move(3, 0); Thread.Sleep(20);
        check("scroll that continues a gesture despite a nudge", true);
        Thread.Sleep(600);
        Move(1, 0); Thread.Sleep(20); Move(1, 0); Thread.Sleep(20);
        check("scroll after a 2 px jiggle", true);
        Move(-26, 0);
        PostThreadMessage(obsTid, 0x12, IntPtr.Zero, IntPtr.Zero); PostThreadMessage(grdTid, 0x12, IntPtr.Zero, IntPtr.Zero);
        Console.WriteLine(fails == 0 ? "ALL PASS" : fails + " FAILED");
        return fails;
    }

    static void Send(MOUSEINPUT mi) { var a = new[] { new INPUT { type = 0, mi = mi } }; SendInput(1, a, Marshal.SizeOf(typeof(INPUT))); }
    static void Move(int dx, int dy) { Send(new MOUSEINPUT { dx = dx, dy = dy, flags = 0x1 }); }
    static void Wheel() { Send(new MOUSEINPUT { mouseData = -120, flags = 0x800 }); }
}
