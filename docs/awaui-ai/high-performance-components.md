# Building High-Performance Components

AwAUI's declarative `UI = f(state)` model is fast for discrete user interactions, but driving 60Hz animations, continuous pointer drags, or large scrolling lists carelessly can trigger unnecessary VDOM rebuilds, layout thrashing, and GC churn.

This guide distills the exact patterns used across AwAUI and high-density component libraries to keep interactive components locked at 60–120fps with **zero per-frame VDOM rebuilds** and **zero idle timers**.

## Understand the Frame Cost Hierarchy

Every frame passes through up to four stages. Choose the cheapest stage capable of expressing your update:

| Stage | Trigger | Relative Cost | Ideal For |
|---|---|---|---|
| **1. Paint-only fast path** | `SetStyleOverride` on `transform`, `opacity`, `clip-path`, or `DrawingSurfaceElement.InvalidatePaint()` | Lowest (skips VDOM + layout) | 60Hz springs, drags, FLIP glides, marquees, progress sweeps, chart hover tooltips |
| **2. Style + Layout only** | `SetStyleOverride` on `width` / `height` (no `State<T>` change) | Low (skips VDOM) | Smooth accordion height springs, morphing pill widths |
| **3. Declarative CSS transitions** | Toggling a class or `data-state` attribute once | Low (0 C# timers) | Hover colors, icon rotations, scaleX/scaleY progress fills, overlays |
| **4. VDOM Reconciliation (`Build()`)** | Mutating `State<T>.Value` | Highest (rebuilds subtree) | Discrete UI state changes (open/close, selection, sort commit, form input) |

> **Golden rule**: Use `State<T>.Value` for **structural or semantic state transitions** (e.g., `Idle -> Dragging -> Settled`), and use **imperative `SetStyleOverride` or `DrawingSurfaceElement.InvalidatePaint()`** for every continuous 60Hz frame in between.

## 1. Never Mutate `State<T>.Value` in 60Hz Loops or Pointer-Move Handlers

The most common cause of dropped frames is storing a continuously changing number (`_offsetY`, `_progress`, `_scrollX`, `_tick`) in `State<T>` and updating it inside a 16ms `UIClock.Schedule` callback or `OnPointerMove` handler. Every mutation marks the component dirty and rebuilds its entire subtree — including any arbitrary user `Children` inside a drawer, bottom sheet, or card.

### Anti-pattern: per-frame VDOM rebuild

```csharp
// Avoid: rebuilds the entire component + children 60 times per second
private readonly State<double> _offsetX = new(0);

private void OnPointerMove(PointerEvent e)
{
    _offsetX.Value = e.Position.X - _dragStartX;
}
```

### Recommended: imperative zero-rebuild style overrides

Hold a `Ref<Element>` to the animated node, update plain fields in your drag/timer callback, and push styles directly with `Element.SetStyleOverride` (single property) or `Element.SetStyleOverrides` (batched span with zero heap allocation):

```csharp
using System;
using System.Collections.Generic;
using System.Globalization;
using AwAUI.UI;

public sealed partial class SmoothDraggableCard : Component
{
    private static readonly TimeSpan s_frameStep = TimeSpan.FromMilliseconds(16);

    private readonly Ref<Element> _cardRef = new();
    private readonly KeyValuePair<string, string>[] _styleBuf = new KeyValuePair<string, string>[2];

    private Action? _tickAction;
    private IDisposable? _timer;
    private double _offsetX;
    private double _velocityX;
    private TimeSpan _lastTick;
    private int _buildCount;

    internal int BuildCount => _buildCount;
    internal bool IsAnimating => _timer is not null;

    protected override void OnUnmount()
    {
        StopLoop();
        _tickAction = null;
    }

    protected override Node Build()
    {
        _buildCount++;
        return new Div
        {
            Ref = _cardRef,
            Class = "rounded-xl border bg-card p-4 select-none",
            Style = "transform: translate3d(0px, 0, 0);",
            OnPointerMove = HandleMove,
            OnPointerUp = _ => StartSnapBack(),
        };
    }

    private void HandleMove(PointerEvent e)
    {
        _offsetX = e.Position.X;
        ApplyVisual(_offsetX, opacity: 1.0 - Math.Min(0.35, Math.Abs(_offsetX) / 400.0));
    }

    private void ApplyVisual(double x, double opacity)
    {
        if (_cardRef.Current is not { IsAttached: true } el) return;
        _styleBuf[0] = new KeyValuePair<string, string>(
            "transform",
            FormattableString.Invariant($"translate3d({x:0.##}px, 0, 0)"));
        _styleBuf[1] = new KeyValuePair<string, string>(
            "opacity",
            opacity.ToString("0.###", CultureInfo.InvariantCulture));
        el.SetStyleOverrides(_styleBuf);
    }

    private void StartSnapBack()
    {
        if (Root?.Clock is not { } clock) return;
        StopLoop();
        _lastTick = clock.Now;
        _tickAction ??= OnTick;
        _timer = clock.Schedule(s_frameStep, _tickAction);
    }

    private void OnTick()
    {
        _timer = null;
        if (!IsMounted || Root?.Clock is not { } clock) return;

        double dt = Math.Clamp((clock.Now - _lastTick).TotalSeconds, 0.001, 0.05);
        _lastTick = clock.Now;

        // Critically damped spring step toward 0
        const double omega = 14.0;
        double acc = -omega * omega * _offsetX - 2.0 * omega * _velocityX;
        _velocityX += acc * dt;
        _offsetX += _velocityX * dt;

        if (Math.Abs(_offsetX) < 0.2 && Math.Abs(_velocityX) < 1.0)
        {
            _offsetX = 0;
            _velocityX = 0;
            // Clear overrides so the element returns cleanly to its declared style
            _cardRef.Current?.SetStyleOverride("transform", null);
            _cardRef.Current?.SetStyleOverride("opacity", null);
            return;
        }

        ApplyVisual(_offsetX, opacity: 1.0);
        _timer = clock.Schedule(s_frameStep, _tickAction!);
    }

    private void StopLoop()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
```

Key details in this pattern:

- **`SetStyleOverride(prop, null)`** cleanly removes the override when the animation settles, restoring declared CSS and inline styles.
- **Batched `SetStyleOverrides(ReadOnlySpan<KeyValuePair<string, string>>)`** with a preallocated array avoids intermediate list/array allocations and triggers only one invalidation pass.
- **Cached delegate (`_tickAction ??= OnTick`)** avoids allocating a new closure every 16ms.
- **Real `dt` from `UIClock.Now` clamped to `[0.001, 0.05]`** keeps animation speed deterministic across 60Hz, 120Hz, and headless test clocks without exploding after tab/window sleep.

## 2. Zero-Frame-Flash FLIP Layout Animations

When items reorder (sortable tables, reorderable lists, removable filter chips), mutating the list order moves elements immediately in layout. To glide them smoothly from their old positions to their new positions without a 1-frame visual jump, use the **FLIP (First–Last–Invert–Play)** pattern with `UIRoot.RequestAfterLayout`:

1. **First (before state commit)**: Measure each element's current visual position.
   - Use **`Element.BoundingRect`** for untransformed layout coordinates (relative to the parent container).
   - Use **`Element.GetBoundingClientRect()`** when you need the **live visually transformed** screen bounds (for example, capturing a dragged card or mid-flight row before drop).
2. **Last (commit new order)**: Update your `State<T>` with the new order so the reconciler commits the target layout.
3. **Invert (same frame, before paint)**: Inside `Root.RequestAfterLayout(...)`, measure each element's new `BoundingRect`, compute `delta = first - last`, and immediately call `el.SetStyleOverride("transform", $"translate3d({dx}px, {dy}px, 0)")`. Because `RequestAfterLayout` executes after layout and **before** the frame paints, there is zero 1-frame flash.
4. **Play (zero-rebuild 60Hz loop)**: Step `delta -> 0` with a damped spring via `SetStyleOverride("transform", ...)`, clearing the override (`null`) once settled.

```csharp
private void OnReorderCommitted()
{
    // 1. Capture current visual Y before committing state
    CapturePositions();

    // 2. Commit new order (single VDOM rebuild)
    _items.Value = nextOrder;

    // 3. Invert in the exact same frame before paint
    Root?.RequestAfterLayout(() =>
    {
        if (!IsMounted) return;
        foreach (var (id, prevY) in _capturedY)
        {
            if (!_rowRefs.TryGetValue(id, out var rowRef) || rowRef.Current is not { IsAttached: true } el)
                continue;

            double dy = prevY - el.BoundingRect.Top;
            if (Math.Abs(dy) > 0.5)
            {
                _activeOffsets[id] = dy;
                el.SetStyleOverride("transform", FormattableString.Invariant($"translate3d(0, {dy:0.##}px, 0)"));
            }
        }
        EnsureSpringLoop();
    });
}
```

## 3. Keep Reactive Subscriptions Minimal and Batched

- **Use `State<T>.Peek()` outside `Build()`**: Reading `.Value` inside `Build()` registers a reactive subscription. Inside event handlers, `UseEffect` callbacks, and timer ticks, read `.Peek()` to avoid accidental subscriptions and unnecessary rebuilds.
- **Batch multi-state updates with `Reactive.Batch`**: When a single user action mutates multiple `State<T>` fields (such as resetting query, selection, and sort together), wrap them in `Reactive.Batch(() => { ... })` so the component rebuilds once instead of three times.
- **Always assign stable `Key`s on dynamic collections**: Give every dynamic row, chip, or tab a stable identity (`Key = item.Id`). Never use list indices as keys when items can be inserted, removed, or reordered — stable keys let the reconciler preserve `Element` instances, `Ref<Element>` bindings, focus, and in-flight FLIP transforms.
- **Hoist static allocations**: Store `Cva<...>` maps, `TimeSpan` frame intervals, SVG documents, and constant Tailwind class strings in `static readonly` fields rather than reconstructing them inside `Build()`.

## 4. Prefer Paint-Only CSS Transforms and Scale-Aware Settle Thresholds

Whenever a visual change is a discrete transition between two states (such as a connector bar filling from 0% to 100%, a disclosure chevron rotating `0deg -> 90deg`, or an active pagination pill gliding between buttons):

- **Animate `transform` instead of `width`/`height`/`top`/`left`** whenever possible. For example, animate a progress connector with `transform: scaleX(0)` → `scaleX(1)` and `transform-origin: left` rather than resizing `width` every frame.
- **Let CSS transitions handle discrete states**: CSS transitions run inside AwAUI's native style/animation pipeline with zero C# timers and zero VDOM rebuilds.
- **Stop C# spring timers promptly with scale-aware thresholds**: If you animate a 500px displacement with a fixed rest delta of `0.002px`, an exponential spring will keep ticking for hundreds of extra milliseconds moving by sub-pixel amounts nobody can see. Scale your rest threshold to the initial travel distance:

```csharp
double span = Math.Abs(initialDelta);
double posEps = Math.Max(0.002, span * 0.0005); // 0.002 for 0..1 ratios, 0.25px for 500px slides
double velEps = Math.Max(0.01, span * 0.005);
if (Math.Abs(dx) < posEps && Math.Abs(velocity) < velEps)
{
    SnapToTargetAndStopTimer();
}
```

- **Zero idle timers**: Never leave a 16ms polling timer running when a component is idle, collapsed, paused, or off-screen. Always dispose all `IDisposable` timer handles in `OnUnmount()`.

## 5. Use `DrawingSurface` for High-Frequency Custom Graphics

Keep `AlwaysRepaint = false` and reuse the same callback instance across builds. Changing a delegate reference or `PaintVersion` triggers re-recording. Use `LayoutVersion` or `InvalidateLayout()` when measurement changes.

- **Most of the surface changes:** use `Draw` and call `InvalidatePaint()` after updating your data. [Batch primitives](graphics-animation.md) that share a paint without changing their order.
- **Only an overlay changes:** keep the background in a separate surface or a [retained display list](../rendering.md). Rebuild it when its geometry, scale or style changes.
- **Only a small region changes:** use `DrawTile` and `InvalidatePaint(Rect)`. Ordinary `Draw` still repaints the whole surface for a nonempty dirty rectangle.

### Update one tile in a heatmap

Keep a `Heatmap` instance in your component, mount its `View`, then call `SetCell(35, 50, 220)` on the UI thread. At the specified size, the first paint records 96 tiles. The next paint re-records just the affected tile, visiting 256 cells instead of all 24,576.

```csharp
using System;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

sealed class Heatmap
{
    const int Cell = 8, Columns = 192, Rows = 128;
    readonly byte[,] _values = new byte[Rows, Columns];
    readonly Ref<Element> _surface = new();
    public DrawingSurface View { get; }

    public Heatmap()
    {
        View = new DrawingSurface
        {
            Ref = _surface,
            Style = "width: 1536px; height: 1024px;",
            TileSize = 128,
            DrawTile = PaintTile,
        };
    }

    public void SetCell(int column, int row, byte value)
    {
        if (_values[row, column] == value) return;
        _values[row, column] = value;
        if (_surface.Current is not DrawingSurfaceElement element) return;
        var box = element.LastContentBox;
        element.InvalidatePaint(new Rect(box.X + column * Cell,
            box.Y + row * Cell, Cell, Cell));
    }

    void PaintTile(DrawingSurfacePaintContext ctx, Rect tile)
    {
        var box = ctx.ContentBox;
        int x0 = Math.Max(0, (int)MathF.Floor((tile.Left - box.Left) / Cell));
        int y0 = Math.Max(0, (int)MathF.Floor((tile.Top - box.Top) / Cell));
        int x1 = Math.Min(Columns, (int)MathF.Ceiling((tile.Right - box.Left) / Cell));
        int y1 = Math.Min(Rows, (int)MathF.Ceiling((tile.Bottom - box.Top) / Cell));
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            var rect = new Rect(box.X + x * Cell, box.Y + y * Cell, Cell, Cell);
            ctx.DrawingContext.FillRect(rect, Color.FromRgb(_values[y, x], 80, 140));
        }
    }
}
```

`DrawTile` takes precedence over `Draw`. The tile and dirty rectangles use the same logical coordinates as `ContentBox` and `LastContentBox`. The tile is clipped automatically. Draw every item intersecting it, including strokes and shadows that start outside. When an item moves, invalidate both its old and new painted bounds.

`TileSize` defaults to 256 logical pixels. The engine can increase the step to keep each axis within 64 tiles. Use the supplied rectangle, including at the edges. Calling `InvalidatePaint()` without a rectangle, changing the box, DPI, computed style or drawing version invalidates the whole cache. Use `Draw` for effects that sample across tile boundaries. Tiles cache commands, not pixels: the backend can still replay the entire surface.

### Stay on the GPU Analytic Fast Path (`FrameRecorder` & `MaskAtlas`)

Zero VDOM rebuilds is only half the story for rich `DrawingSurface` controls (especially on WebAssembly / WebGL2 at 2× Retina DPI). AwAUI's GPU `FrameRecorder` renders axis-aligned rectangles, rounded rectangles, rounded strokes, and images analytically in the fragment shader — **as long as the current transform matrix (CTM) is a positive scale + translate** (`IsPositiveScaleTranslate`). Falling off this fast path triggers CPU polygon flattening, CPU coverage rasterization, and `MaskAtlas` texture uploads on every animated frame.

Keep these rules in mind when painting 60Hz scenes:

| Pitfall | Why it drops frames (especially on 2× HiDPI / WASM) | Fast-path alternative |
|---|---|---|
| **Rotating or skewing a whole container** (even by `0.1°`) | Sets off-diagonal CTM entries, forcing *every* child `FillRect`, `FillRoundRect`, `StrokeRoundRect`, `DrawImage`, and `ClipRoundRect` onto CPU path rasterization and thrashing `MaskAtlas`. | Approximate tiny recoil/sway as pure translation (`dc.Translate(dx, dy)`). For continuously spinning parts (fans, screws, dials), pre-bake a periodic sprite strip and slice frames via `dc.DrawImage(strip, srcRect, dstRect)`. |
| **Batching distant rects into one wide `VectorPath`** | If the combined device-pixel bounds exceed `MaskAtlas.PageSize` (`1024px`, easily hit at 2× DPI), every frame allocates a **transient** texture (`IsTransient == true`) that is never cached in `PathMaskCache` — uploading megabytes per frame. | Emit individual `dc.FillRect` calls inside a cached static `DisplayList`. Instanced analytic quads batch into a single GPU draw call with 0 CPU rasterization. |
| **Building one path per filled circle** | Each path adds geometry and a resource reference. | Use `FillCircle` or `FillEllipse` directly. For markers of the same radius and paint use `FillCircles`. Keep `StrokePath` for custom outlines. |
| **`ClipRoundRect` wrapper around unit-space gradients** | Adds a clip push/pop per shape and turns inner elements into nested rounded clips. | Scale the corner radii by `(1f / w, 1f / h)` into `[0..1]×[0..1]` unit space and call `dc.FillRoundRect(unitRR, unitGradient)` directly. |
| **Nested `ClipRoundRect` & fractional `ClipRect` during slides** | A fractional `ClipRect(..., antiAlias: true)` creates a `ClipShape`; nesting a `ClipRoundRect` inside it (or nesting two intersecting `ClipRoundRect`s) triggers full-panel CPU nested-clip mask rasterization every frame as the drawer moves. | Pass `antiAlias: false` to axis-aligned viewport/slot `ClipRect` calls so they stay integer scissor bounds, and scope `ClipRoundRect` tightly around only the layers that actually touch rounded corners. |
| **Per-frame `ClipPath` + `StrokePath` for scrolling charts** | `ClipPath` is uncached, and sub-pixel horizontal scrolling misses `PathMaskCache` every frame, re-flattening and re-stroking Beziers 60 times/sec. | Render slowly changing curves (e.g., 2 Hz telemetry sparklines) into a reusable 2× `Bitmap` (`bmp.GetRow(y)` + `bmp.Invalidate()`) only when samples change, and draw scroll + reveal animations with a single `dc.DrawImage(bmp, srcRect, dstRect)` crop. |
| **`PushLayer(new LayerOptions(opacity))` in 60Hz animations** | Allocates and switches to an offscreen FBO render pass every frame just to fade non-overlapping labels/buttons. | Multiply color alpha directly on the paints/text calls (`color.A * opacity`) whenever group isolation is not visually required. |
| **Off-screen culling via `Element.BoundingRect`** | `BoundingRect` omits scroll-container offsets, so scrolled-out surfaces keep running 60Hz repaints. | Check `element.GetBoundingClientRect()` against `Root.ViewportSize` to pause off-screen animation ticks accurately. |

For full `DrawingSurface` measurement and IME details, see [Custom Controls & Reusable Components](custom-controls.md).

## 6. Virtualize Large Collections & Bound Caches

- **Virtualize anything over ~100 rows**: Use `Virtualizer` or `ItemsRepeater` for long lists, data grids, JSON viewers, and tree tables so element creation, CSS cascade, and layout stay `O(visible rows)` rather than `O(total items)`.
- **Prune `Ref<Element>` dictionaries**: In virtualized components that track per-row refs (such as a FLIP animator), prune unmounted keys when the cache grows past `visibleCount * 2 + 64` so scrolling through 100,000 rows never leaks memory.
- **Tag exiting animated rows distinctly**: When keeping collapsing rows mounted briefly while their height springs to `0px`, mark them `aria-hidden="true"`, `pointer-events-none`, and give them a distinct `data-slot` (e.g., `my-row-exiting`) so keyboard navigation, hit-testing, and accessibility queries only see live rows.

## 7. Respect Reduced Motion & Lock In Performance with Tests

High-performance components should verify both **correctness** and **zero-rebuild guarantees** in CI using headless tests:

1. **Respect reduced-motion preferences**: Check `IReducedMotionPreference` (or your theme's motion level). Under reduced or disabled motion, skip spring loops, jump straight to the target value, and avoid scheduling timers.
2. **Assert zero per-frame VDOM rebuilds**: Expose an `internal int BuildCount` and `internal bool IsAnimating` on animated components, then assert in headless tests that advancing the virtual clock across mid-flight frames produces `0` additional builds and settles with `IsAnimating == false`:

```csharp
// Start animation (1 structural rebuild)
host.Click(toggleButton);
int buildsAtStart = component.BuildCount;
Assert.True(component.IsAnimating);

// Advance mid-flight across several 60Hz ticks -> 0 VDOM rebuilds
host.AdvanceClock(112);
Assert.Equal(buildsAtStart, component.BuildCount);

// Advance past settle duration -> timer stopped, zero idle work
host.AdvanceClock(900);
Assert.False(component.IsAnimating);
Assert.Equal(buildsAtStart, component.BuildCount);
```

3. **Assert GPU fast-path budgets in headless CI tests**: For `DrawingSurface` animations, drive `GpuRenderBackend` with a lightweight headless `GpuDevice` at `scale: 2.0` (Retina 2×) and assert `GpuRenderTarget.LastFrameStats` directly across animated frames:

```csharp
// Open an animated drawer / trigger a 60Hz canvas transition at 2x DPI
target.Render(host.Pipeline.Frame, new RenderOptions(Color.White));
var stats = target.LastFrameStats!;

Assert.Equal(0, stats.Layers);                 // No accidental per-frame offscreen FBO passes
Assert.True(stats.PathMasksRasterized <= 6);   // Stay on GPU analytic quads, not CPU path fallback
Assert.Equal(0, gpu.Statistics.AtlasEvictions);// No MaskAtlas thrashing across the animation
```

4. **Profile interactively with F12 DevTools**: Press `F12` in any desktop app to inspect dirty-subtree rebuilds, layout passes, frame times, and live GPU/glyph cache budgets in real time.

## 8. GPU / Render Resource Cache Budgets & Memory Reclamation

On low-VRAM industrial PCs, integrated GPUs, or long-running desktop apps that switch heavy vector diagrams or media screens, cap render caches at startup with `AwAppBuilder.UseRenderCacheOptions(...)` and reclaim idle memory on demand:

```csharp
AwAppBuilder.Create()
    .UseRenderCacheOptions(cache =>
    {
        cache.MaxGpuResourceBytes = 32L << 20; // Splits 60% GPU image cache / 40% retained layer cache
        cache.MaxGlyphCacheBytes = 4L << 20;   // Caps glyph mask LRU cache
    })
    .Run<MyApp>(args);
```

- Set `MaxGpuImageCacheBytes`, `MaxGpuLayerCacheBytes`, `MaxRasterImageCacheBytes`, or `MaxGlyphCacheBytes` individually when you need exact limits. Options automatically propagate to deferred-init GPU backends (`D3D11`, `GLES`, `Vulkan`) and independent-thread windows.
- Call `host.TrimMemory(aggressive: false)` when hiding or backgrounding a window, or `host.TrimMemory(aggressive: true)` when unloading a heavy diagram, to release retained layers, transient texture pools, and cached textures immediately.
- Inspect live usage vs. configured budgets in F12 DevTools (**Memory** tab / `Resources.getMemory`).

## High-Performance Component Checklist

- [ ] No `State<T>.Value` mutations inside 16ms timers or `OnPointerMove` handlers.
- [ ] Continuous transforms, opacity, and clip-path updates use `SetStyleOverride` / `SetStyleOverrides`.
- [ ] Multi-property overrides reuse a preallocated `KeyValuePair<string, string>[]` buffer and cached `Action` tick delegates.
- [ ] FLIP layout transitions capture before commit and invert inside `Root.RequestAfterLayout(...)` for zero 1-frame flash.
- [ ] Multi-state transitions are grouped inside `Reactive.Batch(...)` and dynamic lists use stable `Key`s.
- [ ] All timers, pointer captures, and event hooks are cleaned up in `OnUnmount()`, with zero timers running at rest; off-screen animated surfaces pause using `GetBoundingClientRect()`.
- [ ] Custom `DrawingSurface` animations stay on the GPU analytic fast path (no whole-container rotation, no oversized `VectorPath` rect batches > 1024px at 2× DPI, no nested `ClipRoundRect`/uncached `ClipPath`, no per-frame `PushLayer` fades).
- [ ] Large datasets (>100 rows) are virtualized and ref caches are bounded.
- [ ] Headless tests verify visual progression, `0` mid-flight VDOM rebuilds, and 2× DPI `GpuFrameStats` budgets for heavy custom surfaces.

## Next Steps

- [Custom Controls & Reusable Components](custom-controls.md)
- [Graphics, DrawingContext & CSS Animation](graphics-animation.md)
- [Component Model](../component-model.md)
- [Rendering Pipeline](../rendering.md)
- [Virtualizer Primitive](../controls/primitives/virtualizer.md)
- [Testing & Headless UI](../testing.md)
