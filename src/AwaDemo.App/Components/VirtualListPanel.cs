using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using AwAUI;
using AwAUI.Controls;
using AwAUI.Shadcn;
using AwAUI.UI;
using ShadcnButton = AwAUI.Shadcn.Button;
using ShadcnInput = AwAUI.Shadcn.Input;

namespace AwaDemo.App.Components;

/// <summary>
/// 100,000-row virtualized list backed by AwAUI.Controls.ItemsRepeater.
/// Follows AwAUI's fast-path rules:
/// - Fixed ItemHeight (36px)
/// - Cached static readonly ItemKey & ItemTemplate delegates
/// - Clean StyleSharing-friendly rows (no inline style, id, opacity, or transform per row)
/// - Explicit constrained viewport (flex: 1; min-height: 0)
/// </summary>
public sealed partial class VirtualListPanel : Component
{
    public const int TotalRowCount = 100_000;
    const double RowHeight = 36;

    public sealed record LogEntry(int Id, string Service, string Level, string Message, double LatencyMs);

    static readonly string[] s_services =
    [
        "api-gateway", "auth-service", "render-d3d11", "css-engine",
        "layout-flex", "font-shaper", "state-graph", "telemetry-sink",
    ];
    static readonly string[] s_levels = ["INFO", "INFO", "INFO", "WARN", "ERROR"];
    static readonly string[] s_messages =
    [
        "DisplayList recorded and dispatched cleanly",
        "Tile cache hit avoided full-surface re-record",
        "StyleSharing matched 64 sibling rows in O(1)",
        "VisualSlotTable updated transform without relayout",
        "GPU mask atlas utilization reached 62% threshold",
        "Text.BindFormatted updated numeric readout with 0 B alloc",
    ];

    static readonly Func<object?, object> s_itemKey = static item => ((LogEntry)item!).Id;
    static readonly Func<object?, Node> s_itemTemplate = static item =>
    {
        var row = (LogEntry)item!;
        string levelClass = row.Level switch
        {
            "ERROR" => "perf-list-level-err",
            "WARN" => "perf-list-level-warn",
            _ => "perf-list-level-info",
        };

        return new Div
        {
            Class = "perf-list-row",
            Children =
            [
                new Text($"#{row.Id:000000}") { Class = "perf-list-id" },
                new Text(row.Service) { Class = "perf-list-service" },
                new Text(row.Level) { Class = levelClass },
                new Text(row.Message) { Class = "perf-list-msg" },
                new Text($"{row.LatencyMs:F2} ms") { Class = "perf-list-latency" },
            ],
        };
    };

    readonly LogEntry[] _allRows;
    readonly ScrollController _scroll = new();
    readonly State<string> _query = new(string.Empty);
    readonly State<IList> _filtered;
    readonly State<double> _filterMs = new(0);
    readonly double _generationMs;

    public int TotalCount => _allRows.Length;
    public int FilteredCount => _filtered.Peek().Count;
    public double GenerationMs => _generationMs;

    public VirtualListPanel()
    {
        long start = Stopwatch.GetTimestamp();
        _allRows = GenerateRows(TotalRowCount);
        _generationMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        _filtered = new State<IList>(_allRows);
    }

    public static LogEntry[] GenerateRows(int count)
    {
        var rows = new LogEntry[count];
        for (int i = 0; i < count; i++)
        {
            string svc = s_services[i % s_services.Length];
            string lvl = s_levels[(i * 7) % s_levels.Length];
            string msg = s_messages[(i * 13) % s_messages.Length];
            double ms = 0.08 + ((i * 29) % 1200) * 0.01;
            rows[i] = new LogEntry(i + 1, svc, lvl, msg, ms);
        }
        return rows;
    }

    public void ApplyFilter(string? raw)
    {
        string text = (raw ?? string.Empty).Trim();
        long start = Stopwatch.GetTimestamp();
        IList next;
        if (text.Length == 0)
        {
            next = _allRows;
        }
        else
        {
            var matches = new List<LogEntry>(Math.Min(16384, _allRows.Length / 4));
            foreach (var row in _allRows)
            {
                if (row.Service.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || row.Level.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || row.Message.Contains(text, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(row);
                }
            }
            next = matches;
        }
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Reactive.Batch(() =>
        {
            _query.Value = raw ?? string.Empty;
            _filtered.Value = next;
            _filterMs.Value = ms;
        });
        _scroll.JumpTo(Point.Zero);
    }

    protected override Node Build()
    {
        var items = _filtered.Value;
        string query = _query.Value;
        double filterMs = _filterMs.Value;

        return new Div
        {
            Class = "flex h-full flex-col gap-3 min-h-0",
            Children =
            [
                new Div
                {
                    Class = "flex flex-wrap items-center justify-between gap-2",
                    Children =
                    [
                        new ShadcnInput
                        {
                            Value = query,
                            ValueChanged = ApplyFilter,
                            Placeholder = "Filter 100,000 rows (e.g. ERROR, d3d11, css-engine)...",
                            Class = "flex-1 min-w-64",
                        },
                        new Div
                        {
                            Class = "flex items-center gap-2",
                            Children =
                            [
                                new Badge
                                {
                                    Variant = BadgeVariant.Secondary,
                                    Children = [new Text($"{items.Count:N0} / {_allRows.Length:N0} rows")],
                                },
                                new Badge
                                {
                                    Variant = BadgeVariant.Outline,
                                    Children = [new Text($"Gen {_generationMs:F1} ms")],
                                },
                                new Badge
                                {
                                    Variant = BadgeVariant.Outline,
                                    Children = [new Text($"Filter {filterMs:F2} ms")],
                                },
                                new ShadcnButton
                                {
                                    Variant = ButtonVariant.Outline,
                                    Size = ButtonSize.Sm,
                                    OnClick = _ => _scroll.JumpTo(Point.Zero),
                                    Children = [new Text("Top")],
                                },
                                new ShadcnButton
                                {
                                    Variant = ButtonVariant.Outline,
                                    Size = ButtonSize.Sm,
                                    OnClick = _ => _scroll.JumpTo(new Point(0, (float)(RowHeight * Math.Max(0, items.Count / 2)))),
                                    Children = [new Text("Mid")],
                                },
                                new ShadcnButton
                                {
                                    Variant = ButtonVariant.Outline,
                                    Size = ButtonSize.Sm,
                                    OnClick = _ => _scroll.JumpTo(new Point(0, (float)(RowHeight * Math.Max(0, items.Count - 10)))),
                                    Children = [new Text("Bottom")],
                                },
                            ],
                        },
                    ],
                },
                new ItemsRepeater
                {
                    Class = "perf-list-viewport",
                    ItemsSource = items,
                    ItemHeight = RowHeight,
                    ItemKey = s_itemKey,
                    ItemTemplate = s_itemTemplate,
                    ScrollController = _scroll,
                },
                new Text("Only visible rows + small overscan are mounted in the element tree. Scroll wheel or use Top / Mid / Bottom jumps to test 100K-row throughput.")
                {
                    Class = "text-xs text-muted-foreground",
                },
            ],
        };
    }
}
