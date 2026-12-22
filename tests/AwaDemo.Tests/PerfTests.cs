using AwaDemo.App;
using AwaDemo.App.Components;
using AwAUI;
using AwAUI.Render;
using AwAUI.Shadcn;
using AwAUI.Text.Testing;
using AwAUI.UI;
using Xunit;

namespace AwaDemo.Tests;

public sealed class PerfTests
{
    static (UIRoot Root, ManualUIClock Clock, RenderPipeline Pipeline) CreateRoot(Node rootNode)
    {
        var clock = new ManualUIClock();
        var pipeline = new RenderPipeline(new TestTextEngine());
        pipeline.SetViewport(new Size(1280, 820), 1);
        var root = new UIRoot
        {
            Pipeline = pipeline,
            Clock = clock,
        };
        ShadcnTheme.Register();
        root.Mount(rootNode);
        root.RunFrame();
        return (root, clock, pipeline);
    }

    [Fact]
    public void ReactivePerfPanel_ZeroVdomRebuildsDuringMotionAndBatch()
    {
        var panel = new ReactivePerfPanel();
        var (root, clock, _) = CreateRoot(panel);
        try
        {
            int buildsAtStart = panel.BuildCount;
            Assert.True(panel.IsAnimating);

            for (int i = 0; i < 10; i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(16));
                root.RunFrame();
            }

            Assert.True(panel.TickCount >= 5);
            Assert.Equal(buildsAtStart, panel.BuildCount);

            panel.RunBurstUpdates(10_000);
            root.RunFrame();

            Assert.Equal(10_000, panel.BurstTotal);
            Assert.Equal(buildsAtStart, panel.BuildCount);
        }
        finally
        {
            root.Unmount();
        }
    }

    [Fact]
    public void CanvasPerfPanel_ZeroVdomRebuildsDuringAnimation()
    {
        var panel = new CanvasPerfPanel();
        var (root, clock, _) = CreateRoot(panel);
        try
        {
            int buildsAtStart = panel.BuildCount;
            Assert.True(panel.IsAnimating);

            for (int i = 0; i < 8; i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(16));
                root.RunFrame();
            }

            Assert.True(panel.FrameCount >= 4);
            Assert.Equal(buildsAtStart, panel.BuildCount);
        }
        finally
        {
            root.Unmount();
        }
    }

    [Fact]
    public void VirtualListPanel_GeneratesAndFilters100kRows()
    {
        var panel = new VirtualListPanel();
        Assert.Equal(100_000, panel.TotalCount);
        Assert.Equal(100_000, panel.FilteredCount);

        panel.ApplyFilter("ERROR");
        Assert.True(panel.FilteredCount > 0);
        Assert.True(panel.FilteredCount < 100_000);

        panel.ApplyFilter(string.Empty);
        Assert.Equal(100_000, panel.FilteredCount);
    }

    [Fact]
    public void MainPage_MountsCleanly()
    {
        var page = new MainPage();
        var (root, clock, _) = CreateRoot(page);
        try
        {
            clock.Advance(TimeSpan.FromMilliseconds(32));
            root.RunFrame();
        }
        finally
        {
            root.Unmount();
        }
    }
}
