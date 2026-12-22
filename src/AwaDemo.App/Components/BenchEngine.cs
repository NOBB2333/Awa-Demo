using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Render;
using AwAUI.Render.Gpu;
using AwAUI.Rhi.D3D11;
using AwAUI.Text.Testing;
using AwAUI.UI;

namespace AwaDemo.App.Components;

public sealed record BenchResultRow(
    string Scene,
    string Backend,
    double MeanMs,
    double P95Ms,
    double Fps,
    double AllocBytesPerFrame,
    long UploadBytesPerFrame,
    int PaintCalls,
    string HashPrefix,
    string Note);

public sealed record BenchSuiteResult(
    string GpuName,
    double TotalSeconds,
    IReadOnlyList<BenchResultRow> Rows);

/// <summary>
/// Runs AwAUI's real offscreen rendering benchmarks (Direct3D 11 GPU vs CPU Software Rasterizer)
/// using the exact methodology from AwAUI's tests/AwAUI.DrawingPerformance benchmark.
/// </summary>
public static class BenchEngine
{
    const int Width = 1536;
    const int Height = 1024;
    const int Warmup = 16;

    public static BenchSuiteResult RunSuite(int frames = 60)
    {
        long suiteStart = Stopwatch.GetTimestamp();
        var rows = new List<BenchResultRow>(8);
        string gpuName = "Unavailable";

        if (OperatingSystem.IsWindows() && D3D11Device.IsSupported)
        {
            using var device = D3D11Device.TryCreate();
            if (device is not null)
            {
                gpuName = device.Name;
                using var d3dBackend = new GpuRenderBackend(device);
                rows.Add(Measure(d3dBackend, "D3D11 GPU", "scatter", frames, tiled: false));
                rows.Add(Measure(d3dBackend, "D3D11 GPU", "bars", frames, tiled: false));
                rows.Add(Measure(d3dBackend, "D3D11 GPU", "heatmap-full", frames, tiled: false));
                rows.Add(Measure(d3dBackend, "D3D11 GPU", "heatmap-tiled", frames, tiled: true));
            }
        }

        using var cpuBackend = new SoftwareRenderBackend();
        rows.Add(Measure(cpuBackend, "Software CPU", "scatter", frames, tiled: false));
        rows.Add(Measure(cpuBackend, "Software CPU", "bars", frames, tiled: false));
        rows.Add(Measure(cpuBackend, "Software CPU", "heatmap-full", frames, tiled: false));
        rows.Add(Measure(cpuBackend, "Software CPU", "heatmap-tiled", frames, tiled: true));

        double totalSec = Stopwatch.GetElapsedTime(suiteStart).TotalSeconds;
        return new BenchSuiteResult(gpuName, totalSec, rows);
    }

    static BenchResultRow Measure(RenderBackend backend, string backendLabel, string scene, int frames, bool tiled)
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
            {
                dc.FillCircles(centers, 3, Color.FromRgb(26, 114, 216));
            }
            else if (scene == "bars")
            {
                dc.FillRects(bars, Color.FromRgb(11, 148, 136));
            }
            else
            {
                for (int y = (int)region.Top; y < region.Bottom; y += 8)
                {
                    for (int x = (int)region.Left; x < region.Right; x += 8)
                    {
                        int change = x is >= 256 and < 384 && y is >= 384 and < 512 ? tick : 0;
                        dc.FillRect(new Rect(x, y, 7, 7), colors[(x * 7 + y * 3 + change) & 255]);
                    }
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
        long allocBytes = 0;
        long uploaded = 0;
        var image = new byte[Width * Height * 4];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        for (int i = -Warmup; i < frames; i++)
        {
            if (i == 0) calls = 0;
            long allocStart = GC.GetTotalAllocatedBytes(true);
            long t0 = Stopwatch.GetTimestamp();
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

            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (i < 0) continue;

            allocBytes += GC.GetTotalAllocatedBytes(true) - allocStart;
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
        double p95 = samples[Math.Clamp((int)Math.Ceiling(frames * 0.95) - 1, 0, frames - 1)];
        string sha = Convert.ToHexString(hash.GetHashAndReset())[..10];
        root.Unmount();

        string note = scene switch
        {
            "scatter" => "16,384 circles (1 batch)",
            "bars" => "2,048 subpixel bars (1 batch)",
            "heatmap-tiled" => "24,576 cells, 1/96 dirty tile",
            _ => "24,576 cells, full re-record",
        };

        return new BenchResultRow(
            scene,
            backendLabel,
            mean,
            p95,
            1000.0 / Math.Max(0.0001, mean),
            allocBytes / (double)frames,
            uploaded / frames,
            calls,
            sha,
            note);
    }
}
