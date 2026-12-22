using System.Diagnostics;
using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Graphics;
using AwAUI.UI;

// Minimal repro for https://github.com/AwAUI/AwAUI/issues/165
return AwAppBuilder.Create()
    .ConfigureHost(host => host.FrameCompleted += h => Stats.OnFrame(h.LastFrame))
    .Run<IsolationPage>(args, window =>
    {
        window.Title = "AwAUI Starvation Isolation";
        window.Size = new Size(1280, 820);
    });

static class Stats
{
    public static volatile int Frames;
    public static double MaxGapMs, SumTotMs;
    public static long LastTs;
    public static void Reset() { Frames = 0; MaxGapMs = 0; SumTotMs = 0; LastTs = Stopwatch.GetTimestamp(); }
    public static void OnFrame(HostFrameStatistics s)
    {
        long now = Stopwatch.GetTimestamp();
        if (Frames > 0)
        {
            double gap = Stopwatch.GetElapsedTime(LastTs, now).TotalMilliseconds;
            if (gap > MaxGapMs) MaxGapMs = gap;
        }
        LastTs = now;
        Frames++;
        SumTotMs += s.TotalMs;
    }
}

sealed class IsolationPage : Component
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowW(string? lpClassName, string lpWindowName);
    [DllImport("user32.dll")]
    static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    const uint WM_NULL = 0x0000;
    const uint WM_MOUSEMOVE = 0x0200;

    static readonly TimeSpan s_step = TimeSpan.FromMilliseconds(8);
    readonly Ref<Element> _surfaceRef = new();
    readonly Point[] _centers = new Point[16384];
    volatile int _tick, _draws, _enters, _moves;
    IDisposable? _timer;

    protected override void OnMount()
    {
        _timer = Root?.Clock?.Schedule(s_step, OnTick);
        _ = Task.Run(RunPhases);
    }

    protected override void OnUnmount() => _timer?.Dispose();

    async Task RunPhases()
    {
        await Task.Delay(500);
        var hwnd = FindWindowW(null, "AwAUI Starvation Isolation");
        if (hwnd == IntPtr.Zero) Environment.Exit(2);

        (string Name, uint Msg, int Hz)[] phases =
        [
            ("Idle", 0, 0),
            ("WM_NULL 500Hz", WM_NULL, 500),
            ("WM_NULL 1000Hz", WM_NULL, 1000),
            ("WM_MOUSEMOVE 500Hz", WM_MOUSEMOVE, 500),
            ("WM_MOUSEMOVE 1000Hz", WM_MOUSEMOVE, 1000),
            ("Idle recovery", 0, 0),
        ];

        int x = 300;
        foreach (var (name, msg, hz) in phases)
        {
            await Task.Delay(200);
            Stats.Reset();
            _tick = _draws = _enters = _moves = 0;
            var sw = Stopwatch.StartNew();
            long next = Stopwatch.GetTimestamp();
            long step = hz > 0 ? Stopwatch.Frequency / hz : 0;
            int sent = 0;
            while (sw.ElapsedMilliseconds < 1500)
            {
                if (hz > 0)
                {
                    long now = Stopwatch.GetTimestamp();
                    if (now >= next)
                    {
                        x = 300 + ((x - 300 + 5) % 600);
                        PostMessageW(hwnd, msg, IntPtr.Zero, msg == WM_MOUSEMOVE ? (IntPtr)((400 << 16) | x) : IntPtr.Zero);
                        sent++;
                        next = now + step;
                    }
                    else Thread.SpinWait(150);
                }
                else await Task.Delay(15);
            }
            double sec = sw.Elapsed.TotalSeconds;
            int f = Stats.Frames;
            Console.WriteLine($"[{name,-20}] Sent={sent / sec,5:F0}/s | FPS={f / sec,5:F1} Draw={_draws / sec,5:F1} Tick={_tick / sec,4:F1} | Enter={_enters} Move={_moves} | tot={(f > 0 ? Stats.SumTotMs / f : 0),4:F2}ms | maxGap={Stats.MaxGapMs,5:F1}ms");
        }
        Environment.Exit(0);
    }

    void OnTick()
    {
        _tick++;
        if (_surfaceRef.Current is DrawingSurfaceElement el && el.IsAttached)
        {
            for (int i = 0; i < _centers.Length; i++)
                _centers[i] = new Point(40 + ((i * 73 + _tick * 3) % 1200), 40 + ((i * 131 + _tick) % 740));
            el.InvalidatePaint();
        }
        _timer = Root?.Clock?.Schedule(s_step, OnTick);
    }

    protected override Node Build() => new Div
    {
        Style = "display: flex; flex-direction: column; width: 100%; height: 100%; background: #0b1120;",
        OnPointerEnter = _ => _enters++,
        OnPointerMove = _ => _moves++,
        Children =
        [
            new DrawingSurface
            {
                Ref = _surfaceRef,
                Style = "flex: 1; min-height: 0; width: 100%; height: 100%;",
                Draw = ctx =>
                {
                    ctx.DrawingContext.FillRect(ctx.ContentBox, Color.FromRgb(11, 17, 32));
                    ctx.DrawingContext.FillCircles(_centers, 2.5f, Color.FromRgb(56, 189, 248));
                    _draws++;
                },
            },
        ],
    };
}
