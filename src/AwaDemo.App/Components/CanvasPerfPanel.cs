using System;
using System.Diagnostics;
using System.Globalization;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Shadcn;
using AwAUI.UI;
using Button = AwAUI.Shadcn.Button;

namespace AwaDemo.App.Components;

public enum CanvasBenchMode
{
    Scatter,
    Bars,
    HeatmapTiled,
    HeatmapFull,
}

/// <summary>
/// High-frequency DrawingSurface stress panel:
/// - Scatter: batched FillCircles (up to 32,768 moving points in 1 draw call)
/// - Bars: batched FillRects (2,048 animated subpixel bars in 1 draw call)
/// - Heatmap: 24,576 cells (192x128), toggle between DrawTile + localized InvalidatePaint(Rect) and full redraw
/// Zero per-frame VDOM rebuilds: telemetry uses Text.BindFormatted + contain: layout size.
/// </summary>
public sealed partial class CanvasPerfPanel : Component
{
    const int SurfaceWidth = 1152;
    const int SurfaceHeight = 512;
    const int HeatmapCols = 144;
    const int HeatmapRows = 64;
    const int CellPitch = 8;
    const int TileSizePx = 128;

    static readonly TimeSpan s_frameStep = TimeSpan.FromMilliseconds(8);
    static readonly Color s_scatterInk = Color.FromRgb(56, 189, 248);
    static readonly Color s_barInk = Color.FromRgb(16, 185, 129);
    static readonly Color s_bgInk = Color.FromRgb(11, 17, 32);
    static readonly Color[] s_heatColors = CreateHeatPalette();

    readonly Ref<Element> _surfaceRef = new();
    readonly State<CanvasBenchMode> _mode = new(CanvasBenchMode.Scatter);
    readonly State<int> _pointCount = new(16384);
    readonly State<bool> _running = new(true);

    // High-frequency telemetry states bound ONLY via Text.BindFormatted (never read inside Build()).
    readonly State<double> _fps = new(0);
    readonly State<double> _lastMs = new(0);
    readonly State<double> _avgMs = new(0);
    readonly State<int> _frameCounter = new(0);
    readonly State<int> _paintCalls = new(0);
    readonly State<int> _buildReadout = new(0);

    Point[] _centers = new Point[32768];
    readonly Rect[] _bars = new Rect[2048];
    readonly double[] _ringMs = new double[60];
    int _ringIdx;
    int _ringCount;
    double _ringSum;
    int _tick;
    int _paintCount;
    int _buildCount;
    long _lastFpsTimestamp;
    int _fpsFrames;
    Action? _tickAction;
    IDisposable? _timer;
    bool _mounted;

    public int BuildCount => _buildCount;
    public int FrameCount => _frameCounter.Peek();
    public bool IsAnimating => _timer is not null;

    static Color[] CreateHeatPalette()
    {
        var palette = new Color[256];
        for (int i = 0; i < palette.Length; i++)
        {
            float t = i / 255f;
            byte r = (byte)(15 + t * 235);
            byte g = (byte)(40 + MathF.Sin(t * MathF.PI) * 185);
            byte b = (byte)(180 - t * 140);
            palette[i] = Color.FromRgb(r, g, b);
        }
        return palette;
    }

    protected override void OnMount()
    {
        _mounted = true;
        _lastFpsTimestamp = Stopwatch.GetTimestamp();
        SeedGeometry(0);
        if (_running.Peek())
            StartLoop();
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        StopLoop();
        _tickAction = null;
    }

    protected override Node Build()
    {
        _buildCount++;
        _buildReadout.Value = _buildCount;
        var mode = _mode.Value;
        int count = _pointCount.Value;
        bool running = _running.Value;

        var surface = new DrawingSurface
        {
            Ref = _surfaceRef,
            Style = "width: 100%; height: 100%;",
            Draw = DrawFull,
        };

        if (mode == CanvasBenchMode.HeatmapTiled)
        {
            surface.DrawTile = DrawTileRegion;
            surface.TileSize = TileSizePx;
        }

        var fpsText = Text.BindFormatted(() => _fps.Value, "F1");
        fpsText.Class = "perf-metric-val";
        var lastText = Text.BindFormatted(() => _lastMs.Value, "F2");
        lastText.Class = "perf-metric-val";
        var avgText = Text.BindFormatted(() => _avgMs.Value, "F2");
        avgText.Class = "perf-metric-val";
        var drawsText = Text.BindFormatted(() => _paintCalls.Value, "N0");
        drawsText.Class = "perf-metric-val";
        var frameText = Text.BindFormatted(() => _frameCounter.Value, "N0");
        frameText.Class = "perf-metric-val";
        var buildsText = Text.BindFormatted(() => _buildReadout.Value, "N0");
        buildsText.Class = "perf-metric-val";

        return new Div
        {
            Class = "flex h-full flex-col gap-4 min-h-0",
            Children =
            [
                new Div
                {
                    Class = "flex flex-wrap items-center justify-between gap-3",
                    Children =
                    [
                        new Div
                        {
                            Class = "flex flex-wrap items-center gap-2",
                            Children =
                            [
                                MakeModeButton("Scatter (FillCircles)", CanvasBenchMode.Scatter, mode),
                                MakeModeButton("Bars (FillRects)", CanvasBenchMode.Bars, mode),
                                MakeModeButton("Heatmap Tiled", CanvasBenchMode.HeatmapTiled, mode),
                                MakeModeButton("Heatmap Full", CanvasBenchMode.HeatmapFull, mode),
                            ],
                        },
                        new Div
                        {
                            Class = "flex items-center gap-2",
                            Children =
                            [
                                MakeCountButton(4096, count, mode == CanvasBenchMode.Scatter),
                                MakeCountButton(16384, count, mode == CanvasBenchMode.Scatter),
                                MakeCountButton(32768, count, mode == CanvasBenchMode.Scatter),
                                new Button
                                {
                                    Variant = running ? ButtonVariant.Secondary : ButtonVariant.Default,
                                    Size = ButtonSize.Sm,
                                    OnClick = _ => ToggleRunning(),
                                    Children = [new Text(running ? "Pause" : "Resume")],
                                },
                            ],
                        },
                    ],
                },
                new Div
                {
                    Class = "flex flex-wrap items-center gap-3",
                    Children =
                    [
                        MakeStatCard("Live FPS", fpsText, "FPS"),
                        MakeStatCard("Geom Update", lastText, "ms"),
                        MakeStatCard("60f Avg", avgText, "ms"),
                        MakeStatCard("Draw Callbacks", drawsText, "/s"),
                        MakeStatCard("Frame", frameText, "frm"),
                        MakeStatCard("VDOM Builds", buildsText, "x"),
                    ],
                },
                new Div
                {
                    Class = "perf-canvas-shell",
                    Children = [surface],
                },
                new Text(DescribeMode(mode, count))
                {
                    Class = "text-xs text-muted-foreground",
                },
            ],
        };
    }

    static string DescribeMode(CanvasBenchMode mode, int count) => mode switch
    {
        CanvasBenchMode.Scatter => $"Rendering {count:N0} moving circles per frame in ONE batched DrawingContext.FillCircles call. VDOM Builds stay constant while animating.",
        CanvasBenchMode.Bars => "Rendering 2,048 animated subpixel bars per frame in ONE batched DrawingContext.FillRects call. Zero per-frame VDOM rebuilds.",
        CanvasBenchMode.HeatmapTiled => $"Rendering {HeatmapCols * HeatmapRows:N0} cells ({HeatmapCols}x{HeatmapRows}) with DrawTile({TileSizePx}px) + InvalidatePaint(Rect): only 1 dirty tile re-records per frame.",
        CanvasBenchMode.HeatmapFull => $"Rendering {HeatmapCols * HeatmapRows:N0} cells ({HeatmapCols}x{HeatmapRows}) with full-surface re-record every frame (compare against Heatmap Tiled).",
        _ => string.Empty,
    };

    static Div MakeStatCard(string label, Node valueNode, string unit) => new()
    {
        Class = "flex flex-col gap-0.5 rounded-lg border border-border bg-card px-3 py-2",
        Children =
        [
            new Text(label) { Class = "text-xs text-muted-foreground" },
            new Div
            {
                Class = "flex items-baseline gap-1",
                Children =
                [
                    valueNode,
                    new Text(unit) { Class = "text-xs text-muted-foreground" },
                ],
            },
        ],
    };

    Button MakeModeButton(string label, CanvasBenchMode target, CanvasBenchMode current) => new()
    {
        Variant = current == target ? ButtonVariant.Default : ButtonVariant.Outline,
        Size = ButtonSize.Sm,
        OnClick = _ => SwitchMode(target),
        Children = [new Text(label)],
    };

    Button MakeCountButton(int target, int current, bool visible) => new()
    {
        Variant = current == target ? ButtonVariant.Secondary : ButtonVariant.Ghost,
        Size = ButtonSize.Sm,
        Disabled = !visible,
        OnClick = _ => SetPointCount(target),
        Children = [new Text($"{target / 1024}K pts")],
    };

    void SwitchMode(CanvasBenchMode mode)
    {
        if (_mode.Peek() == mode) return;
        ResetStats();
        _mode.Value = mode;
        SeedGeometry(_tick);
    }

    void SetPointCount(int count)
    {
        if (_pointCount.Peek() == count) return;
        ResetStats();
        _pointCount.Value = count;
        SeedGeometry(_tick);
    }

    void ToggleRunning()
    {
        bool next = !_running.Peek();
        _running.Value = next;
        if (next)
            StartLoop();
        else
            StopLoop();
    }

    void ResetStats()
    {
        Array.Clear(_ringMs);
        _ringIdx = 0;
        _ringCount = 0;
        _ringSum = 0;
        _paintCount = 0;
        _fpsFrames = 0;
        _lastFpsTimestamp = Stopwatch.GetTimestamp();
    }

    void StartLoop()
    {
        if (_timer is not null || Root?.Clock is not { } clock) return;
        _tickAction ??= OnTick;
        _timer = clock.Schedule(s_frameStep, _tickAction);
    }

    void StopLoop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    void OnTick()
    {
        _timer = null;
        if (!_mounted || !_running.Peek()) return;

        long start = Stopwatch.GetTimestamp();
        _tick++;
        var mode = _mode.Peek();

        if (_surfaceRef.Current is DrawingSurfaceElement el && el.IsAttached)
        {
            var box = el.LastContentBox;
            int w = Math.Max(320, (int)(box.Width > 0 ? box.Width : SurfaceWidth));
            int h = Math.Max(200, (int)(box.Height > 0 ? box.Height : SurfaceHeight));

            if (mode == CanvasBenchMode.Scatter)
            {
                UpdateScatter(w, h, _pointCount.Peek(), _tick);
                el.InvalidatePaint();
            }
            else if (mode == CanvasBenchMode.Bars)
            {
                UpdateBars(w, h, _tick);
                el.InvalidatePaint();
            }
            else if (mode == CanvasBenchMode.HeatmapTiled)
            {
                int tileX = ((_tick * 3) % Math.Max(1, w / TileSizePx)) * TileSizePx;
                int tileY = ((_tick / Math.Max(1, w / TileSizePx)) % Math.Max(1, h / TileSizePx)) * TileSizePx;
                el.InvalidatePaint(new Rect(tileX, tileY, TileSizePx, TileSizePx));
            }
            else
            {
                el.InvalidatePaint();
            }
        }

        double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        RecordFrame(elapsedMs);

        // Schedule next frame on UI clock (no State<T> mutation in Build path).
        if (Root?.Clock is { } clock)
            _timer = clock.Schedule(s_frameStep, _tickAction!);
    }

    void RecordFrame(double ms)
    {
        if (_ringCount == _ringMs.Length)
            _ringSum -= _ringMs[_ringIdx];
        else
            _ringCount++;

        _ringMs[_ringIdx] = ms;
        _ringSum += ms;
        _ringIdx = (_ringIdx + 1) % _ringMs.Length;

        _fpsFrames++;
        long now = Stopwatch.GetTimestamp();
        double windowSec = Stopwatch.GetElapsedTime(_lastFpsTimestamp, now).TotalSeconds;
        if (windowSec >= 0.4)
        {
            double fps = _fpsFrames / windowSec;
            double callsPerSec = _paintCount / windowSec;
            _paintCount = 0;
            _fpsFrames = 0;
            _lastFpsTimestamp = now;
            Reactive.Batch(() =>
            {
                _fps.Value = fps;
                _paintCalls.Value = (int)Math.Round(callsPerSec);
            });
        }

        Reactive.Batch(() =>
        {
            _lastMs.Value = ms;
            _avgMs.Value = _ringCount > 0 ? _ringSum / _ringCount : ms;
            _frameCounter.Value = _tick;
        });
    }

    void SeedGeometry(int tick)
    {
        UpdateScatter(SurfaceWidth, SurfaceHeight, _pointCount.Peek(), tick);
        UpdateBars(SurfaceWidth, SurfaceHeight, tick);
    }

    void UpdateScatter(int width, int height, int count, int tick)
    {
        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        float maxRx = Math.Max(40f, halfW - 14f);
        float maxRy = Math.Max(40f, halfH - 14f);
        float phase = tick * 0.018f;

        for (int i = 0; i < count; i++)
        {
            uint h = unchecked((uint)i * 2654435761u);
            float angle = ((h & 0xFFFFu) / 65535f) * MathF.Tau + phase * (0.4f + ((i & 7) * 0.14f));
            float radius = MathF.Sqrt(((h >> 16) & 0xFFFFu) / 65535f);
            float x = halfW + MathF.Cos(angle) * maxRx * radius;
            float y = halfH + MathF.Sin(angle) * maxRy * radius;
            _centers[i] = new Point(x, y);
        }
    }

    void UpdateBars(int width, int height, int tick)
    {
        const int cols = 128;
        const int rows = 16;
        float colW = Math.Max(3f, (float)width / cols);
        float rowH = Math.Max(14f, (float)height / rows);
        float barW = Math.Max(1.5f, colW - 1.5f);
        float maxBarH = Math.Max(6f, rowH - 4f);

        for (int i = 0; i < _bars.Length; i++)
        {
            int c = i & (cols - 1);
            int r = i / cols;
            float h = 2.25f + (i * 13 + tick * 2) % (int)maxBarH;
            _bars[i] = new Rect(c * colW + 0.25f, r * rowH + rowH - 2f - h, barW, h);
        }
    }

    void DrawFull(DrawingSurfacePaintContext ctx)
    {
        _paintCount++;
        var dc = ctx.DrawingContext;
        var box = ctx.ContentBox;
        dc.FillRect(box, s_bgInk);

        var mode = _mode.Peek();
        if (mode == CanvasBenchMode.Scatter)
        {
            int count = _pointCount.Peek();
            dc.FillCircles(_centers.AsSpan(0, count), 2.5f, s_scatterInk);
        }
        else if (mode == CanvasBenchMode.Bars)
        {
            dc.FillRects(_bars, s_barInk);
        }
        else
        {
            DrawHeatmapRegion(dc, box);
        }
    }

    void DrawTileRegion(DrawingSurfacePaintContext ctx, Rect region)
    {
        _paintCount++;
        var dc = ctx.DrawingContext;
        dc.FillRect(region, s_bgInk);
        DrawHeatmapRegion(dc, region);
    }

    void DrawHeatmapRegion(DrawingContext dc, Rect region)
    {
        int startX = Math.Max(0, (int)MathF.Floor(region.Left / CellPitch) * CellPitch);
        int startY = Math.Max(0, (int)MathF.Floor(region.Top / CellPitch) * CellPitch);
        int endX = Math.Min(HeatmapCols * CellPitch, (int)MathF.Ceiling(region.Right));
        int endY = Math.Min(HeatmapRows * CellPitch, (int)MathF.Ceiling(region.Bottom));
        int tick = _tick;

        for (int y = startY; y < endY; y += CellPitch)
        {
            for (int x = startX; x < endX; x += CellPitch)
            {
                int idx = (x * 7 + y * 3 + tick * 2) & 255;
                dc.FillRect(new Rect(x, y, 7, 7), s_heatColors[idx]);
            }
        }
    }
}
