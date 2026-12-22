using System;
using System.Diagnostics;
using AwAUI.Shadcn;
using AwAUI.UI;
using Button = AwAUI.Shadcn.Button;

namespace AwaDemo.App.Components;

/// <summary>
/// Demonstrates AwAUI's zero-rebuild fast path:
/// - 24 animated lanes updated directly via Element.SetVisualOverride(in VisualProps)
///   (zero VDOM rebuild, zero style cascade, zero layout pass).
/// - High-frequency numeric telemetry via Text.BindFormatted + contain: layout size.
/// - Burst Reactive.Batch test pushing 10,000 fine-grained state updates while BuildCount stays frozen.
/// </summary>
public sealed partial class ReactivePerfPanel : Component
{
    const int LaneCount = 24;
    static readonly TimeSpan s_frameStep = TimeSpan.FromMilliseconds(8);

    readonly Ref<Element>[] _laneRefs = new Ref<Element>[LaneCount];
    readonly State<int> _tick = new(0);
    readonly State<int> _burstTotal = new(0);
    readonly State<double> _lastBurstMs = new(0);
    readonly State<int> _buildReadout = new(0);
    readonly State<bool> _animating = new(true);

    int _frameTick;
    int _buildCount;
    Action? _tickAction;
    IDisposable? _timer;
    bool _mounted;

    public int BuildCount => _buildCount;
    public int TickCount => _frameTick;
    public int BurstTotal => _burstTotal.Peek();
    public bool IsAnimating => _timer is not null;

    public ReactivePerfPanel()
    {
        for (int i = 0; i < LaneCount; i++)
            _laneRefs[i] = new Ref<Element>();
    }

    protected override void OnMount()
    {
        _mounted = true;
        if (_animating.Peek())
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
        bool animating = _animating.Value;

        var tickText = Text.BindFormatted(() => _tick.Value, "N0");
        tickText.Class = "perf-metric-val-wide";
        var buildText = Text.BindFormatted(() => _buildReadout.Value, "N0");
        buildText.Class = "perf-metric-val";
        var burstText = Text.BindFormatted(() => _burstTotal.Value, "N0");
        burstText.Class = "perf-metric-val-wide";
        var burstMsText = Text.BindFormatted(() => _lastBurstMs.Value, "F3");
        burstMsText.Class = "perf-metric-val-wide";

        var lanes = new Node[LaneCount];
        for (int i = 0; i < LaneCount; i++)
        {
            string colorClass = (i & 3) switch
            {
                0 => "perf-motion-bar",
                1 => "perf-motion-bar perf-motion-bar-emerald",
                2 => "perf-motion-bar perf-motion-bar-violet",
                _ => "perf-motion-bar perf-motion-bar-amber",
            };

            lanes[i] = new Div
            {
                Class = "flex items-center gap-3",
                Children =
                [
                    new Text($"L{i + 1:00}") { Class = "w-8 text-xs text-muted-foreground" },
                    new Div
                    {
                        Class = "perf-motion-track flex-1",
                        Children =
                        [
                            new Div
                            {
                                Ref = _laneRefs[i],
                                Class = colorClass,
                            },
                        ],
                    },
                ],
            };
        }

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
                            Class = "flex flex-wrap items-center gap-3",
                            Children =
                            [
                                MakeKpi("60Hz Visual Ticks", tickText, "ticks"),
                                MakeKpi("VDOM Builds", buildText, "x"),
                                MakeKpi("Burst Counter", burstText, "ops"),
                                MakeKpi("10K Writes Elapsed", burstMsText, "ms"),
                            ],
                        },
                        new Div
                        {
                            Class = "flex items-center gap-2",
                            Children =
                            [
                                new Button
                                {
                                    Variant = ButtonVariant.Default,
                                    Size = ButtonSize.Sm,
                                    OnClick = _ => RunBurstUpdates(10_000),
                                    Children = [new Text("+10,000 Batch Updates")],
                                },
                                new Button
                                {
                                    Variant = animating ? ButtonVariant.Secondary : ButtonVariant.Outline,
                                    Size = ButtonSize.Sm,
                                    OnClick = _ => ToggleAnimation(),
                                    Children = [new Text(animating ? "Pause Motion" : "Resume Motion")],
                                },
                            ],
                        },
                    ],
                },
                new Card
                {
                    Class = "flex flex-1 flex-col min-h-0",
                    Children =
                    [
                        new CardHeader
                        {
                            Children =
                            [
                                new CardTitle { Children = [new Text("24 Compositor Motion Lanes (SetVisualOverride Fast Path)")] },
                                new CardDescription { Children = [new Text("Each frame updates ScaleX & Opacity directly on the VisualSlotTable without calling Build(), CSS cascade, or Layout.")] },
                            ],
                        },
                        new CardContent
                        {
                            Class = "flex flex-1 flex-col gap-1.5 overflow-y-auto min-h-0",
                            Children = [.. lanes],
                        },
                    ],
                },
            ],
        };
    }

    static Div MakeKpi(string label, Node valueNode, string unit) => new()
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

    public void RunBurstUpdates(int iterations)
    {
        long start = Stopwatch.GetTimestamp();
        int current = _burstTotal.Peek();
        Reactive.Batch(() =>
        {
            for (int i = 0; i < iterations; i++)
            {
                current++;
                _burstTotal.Value = current;
            }
        });
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        _lastBurstMs.Value = ms;
    }

    void ToggleAnimation()
    {
        bool next = !_animating.Peek();
        _animating.Value = next;
        if (next)
            StartLoop();
        else
            StopLoop();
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
        if (!_mounted || !_animating.Peek()) return;

        _frameTick++;
        float phase = _frameTick * 0.085f;
        for (int i = 0; i < LaneCount; i++)
        {
            if (_laneRefs[i].Current is { IsAttached: true } el)
            {
                float wave = 0.5f + 0.5f * MathF.Sin(phase + i * 0.37f);
                var props = new VisualProps
                {
                    ScaleX = 0.12f + wave * 0.88f,
                    ScaleY = 1f,
                    Opacity = 0.45f + wave * 0.55f,
                };
                el.SetVisualOverride(in props);
            }
        }

        // Direct text-node update (no Build() triggered).
        _tick.Value = _frameTick;

        if (Root?.Clock is { } clock)
            _timer = clock.Schedule(s_frameStep, _tickAction!);
    }
}
