using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Render;
using AwAUI.Render.Gpu;
using AwAUI.Rhi.D3D11;
using AwAUI.Text.Testing;
using AwAUI.UI;

// Standalone AwAUI Performance Benchmark (Windows D3D11 GPU vs Software CPU Rasterizer)
// Usage:
//   DOTNET_TieredCompilation=0 dotnet run -c Release --project benches/AwaDemo.Bench -- 120
// Methodology mirrors AwAUI's official tests/AwAUI.DrawingPerformance benchmark:
//   1536x1024, DPI 1, 32 warmup frames, 120 timed frames, no vsync/presentation pacing.

const int Width = 1536;
const int Height = 1024;
const int Warmup = 32;
int frames = args.Length > 0 && int.TryParse(args[0], out int parsed) && parsed > 0 ? parsed : 120;

Console.WriteLine($"AwAUI 0.3.5 Benchmark | .NET {Environment.Version} | OS: {Environment.OSVersion}");
Console.WriteLine($"CPU logical cores: {Environment.ProcessorCount} | Canvas: {Width}x{Height} DPI=1 | Warmup={Warmup} | Frames={frames}");
Console.WriteLine();

var results = new List<BenchResult>();

// 1. Rendering benchmarks (D3D11 GPU + Software CPU)
if (OperatingSystem.IsWindows() && D3D11Device.IsSupported)
{
    using var device = D3D11Device.TryCreate();
    if (device is not null)
    {
        Console.WriteLine($"GPU Device: {device.Name}");
        using var d3d = new GpuRenderBackend(device);
        results.Add(MeasureRender(d3d, "D3D11", "scatter", frames, tiled: false));
        results.Add(MeasureRender(d3d, "D3D11", "bars", frames, tiled: false));
        results.Add(MeasureRender(d3d, "D3D11", "heatmap-full", frames, tiled: false));
        results.Add(MeasureRender(d3d, "D3D11", "heatmap-tiled", frames, tiled: true));
    }
    else
    {
        Console.WriteLine("GPU Device: D3D11Device.TryCreate() returned null; running CPU only.");
    }
}
else
{
    Console.WriteLine("GPU Device: D3D11 not supported on this OS; running CPU only.");
}

using (var cpu = new SoftwareRenderBackend())
{
    results.Add(MeasureRender(cpu, "CPU", "scatter", frames, tiled: false));
    results.Add(MeasureRender(cpu, "CPU", "bars", frames, tiled: false));
    results.Add(MeasureRender(cpu, "CPU", "heatmap-full", frames, tiled: false));
    results.Add(MeasureRender(cpu, "CPU", "heatmap-tiled", frames, tiled: true));
}

Console.WriteLine();
Console.WriteLine("| Backend | Scene | Avg ms | P95 ms | FPS | Alloc B/frame | Upload B/frame | Paint calls | SHA-256 (10) |");
Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|---|");
foreach (var r in results)
{
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"| {r.Backend} | {r.Scene} | {r.MeanMs:F4} | {r.P95Ms:F4} | {r.Fps:F1} | {r.AllocBytes:F0} | {r.UploadBytes} | {r.Calls} | `{r.Sha}` |"));
}

// Check full vs tiled hash parity per backend
foreach (var backendGroup in results.GroupBy(r => r.Backend))
{
    var full = backendGroup.FirstOrDefault(r => r.Scene == "heatmap-full");
    var tiled = backendGroup.FirstOrDefault(r => r.Scene == "heatmap-tiled");
    if (full is not null && tiled is not null)
    {
        Console.WriteLine($"Heatmap pixel parity ({backendGroup.Key} full vs tiled): {(full.Sha == tiled.Sha ? "MATCH" : $"DIFF ({full.Sha} vs {tiled.Sha})")}");
    }
}

// 2. Micro-benchmarks: DrawingContext command recording (no rasterization) & Reactive.Batch
Console.WriteLine();
Console.WriteLine("=== CPU Micro-Benchmarks ===");
MeasureDisplayListRecording();
MeasureReactiveState();

static BenchResult MeasureRender(RenderBackend backend, string label, string scene, int frames, bool tiled)
{
    using var target = backend.CreateOffscreenTarget(new PixelSize(Width, Height), 1);
    var gpu = target as GpuRenderTarget;
    var pipeline = new RenderPipeline(new TestTextEngine());
    pipeline.SetViewport(new Size(Width, Height), 1);
    var root = new UIRoot { Pipeline = pipeline };
    var reference = new Ref<Element>();

    var centers = new Point[16384];
    var bars = new Rect[2048];
    var colors = new Color[256];
    for (int i = 0; i < colors.Length; i++)
        colors[i] = Color.FromRgb((byte)i, (byte)(255 - i), 120);

    int tick = 0;
    int calls = 0;

    void Draw(DrawingSurfacePaintContext ctx, Rect region)
    {
        calls++;
        var dc = ctx.DrawingContext;
        if (scene == "scatter")
            dc.FillCircles(centers, 3, Color.FromRgb(26, 114, 216));
        else if (scene == "bars")
            dc.FillRects(bars, Color.FromRgb(11, 148, 136));
        else
        {
            for (int y = (int)region.Top; y < region.Bottom; y += 8)
            for (int x = (int)region.Left; x < region.Right; x += 8)
            {
                int change = x is >= 256 and < 384 && y is >= 384 and < 512 ? tick : 0;
                dc.FillRect(new Rect(x, y, 7, 7), colors[(x * 7 + y * 3 + change) & 255]);
            }
        }
    }

    var surface = new DrawingSurface
    {
        Style = $"width: {Width}px; height: {Height}px;",
        Ref = reference,
        Draw = ctx => Draw(ctx, ctx.ContentBox),
    };
    if (tiled)
    {
        surface.DrawTile = Draw;
        surface.TileSize = 128;
    }

    root.Mount(surface);
    var element = (DrawingSurfaceElement)reference.Current!;
    var options = new RenderOptions(Color.White, visualSlots: pipeline.VisualSlots);
    var samples = new double[frames];
    long bytes = 0;
    long uploaded = 0;
    var image = new byte[Width * Height * 4];
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    for (int i = -Warmup; i < frames; i++)
    {
        if (i == 0) calls = 0;
        long a = GC.GetTotalAllocatedBytes(true);
        long start = Stopwatch.GetTimestamp();
        tick = i + Warmup;

        if (scene == "scatter")
        {
            for (int j = 0; j < centers.Length; j++)
                centers[j] = new Point(4 + (j * 73 + tick * 3) % (Width - 8), 4 + (j * 131 + tick) % (Height - 8));
        }
        else if (scene == "bars")
        {
            for (int j = 0; j < bars.Length; j++)
            {
                float h = 2.25f + (j * 13 + tick) % 52;
                bars[j] = new Rect(j % 128 * 12 + 0.25f, j / 128 * 64 + 60 - h, 9.5f, h);
            }
        }

        if (tiled)
            element.InvalidatePaint(new Rect(256, 384, 128, 128));
        else
            element.InvalidatePaint();

        root.RunFrame();
        target.Render(pipeline.Frame, options);
        gpu?.WaitForGpu();

        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (i < 0) continue;

        bytes += GC.GetTotalAllocatedBytes(true) - a;
        samples[i] = ms;
        uploaded += gpu?.LastFrameStats?.UploadBytes ?? 0;

        if (i == 0 || i == frames / 2 || i == frames - 1)
        {
            target.ReadPixels(new PixelRect(0, 0, Width, Height), image, PixelFormat.Rgba8888);
            hash.AppendData(image);
        }
    }

    Array.Sort(samples);
    double mean = samples.Average();
    double p95 = samples[(int)Math.Ceiling(frames * 0.95) - 1];
    string sha = Convert.ToHexString(hash.GetHashAndReset())[..10];
    root.Unmount();

    return new BenchResult(label, scene, mean, p95, 1000.0 / mean, bytes / (double)frames, uploaded / frames, calls, sha);
}

static void MeasureDisplayListRecording()
{
    var centers = new Point[16384];
    for (int i = 0; i < centers.Length; i++)
        centers[i] = new Point(4 + (i * 73) % (Width - 8), 4 + (i * 131) % (Height - 8));

    using var dc = new DrawingContext();
    byte[]? slot = null;
    // Warmup
    for (int i = 0; i < 100; i++)
    {
        dc.Reset();
        dc.FillCircles(centers, 3, Color.FromRgb(26, 114, 216));
        _ = dc.FinishReusing(ref slot);
    }

    const int iterations = 2000;
    long allocBefore = GC.GetTotalAllocatedBytes(true);
    long t0 = Stopwatch.GetTimestamp();
    for (int i = 0; i < iterations; i++)
    {
        dc.Reset();
        dc.FillCircles(centers, 3, Color.FromRgb(26, 114, 216));
        _ = dc.FinishReusing(ref slot);
    }
    double totalMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    long allocDelta = GC.GetTotalAllocatedBytes(true) - allocBefore;
    Console.WriteLine($"DisplayList record-only (16,384 circles, reused slot): {totalMs / iterations:F4} ms/iter | {allocDelta / (double)iterations:F1} B/iter");
}

static void MeasureReactiveState()
{
    var state = new State<int>(0);
    int notifications = 0;
    using var effect = Reactive.Effect(() =>
    {
        _ = state.Value;
        notifications++;
    });

    // Warmup
    for (int i = 0; i < 1000; i++) state.Value = i;
    notifications = 0;

    const int iterations = 100_000;
    long allocBefore = GC.GetTotalAllocatedBytes(true);
    long t0 = Stopwatch.GetTimestamp();
    Reactive.Batch(() =>
    {
        for (int i = 0; i < iterations; i++)
            state.Value = i;
    });
    double batchMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    long batchAlloc = GC.GetTotalAllocatedBytes(true) - allocBefore;
    Console.WriteLine($"Reactive.Batch (100,000 writes -> {notifications} effect run): {batchMs:F3} ms total ({batchMs * 1_000_000 / iterations:F1} ns/write) | {batchAlloc} B alloc");
}

sealed record BenchResult(
    string Backend,
    string Scene,
    double MeanMs,
    double P95Ms,
    double Fps,
    double AllocBytes,
    long UploadBytes,
    int Calls,
    string Sha);
