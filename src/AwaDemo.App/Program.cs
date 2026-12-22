using System;
using System.Diagnostics;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Shadcn;

namespace AwaDemo.App;

public static class Program
{
    public static int Main(string[] args)
    {
        AppRuntimeInfo.StartTimestamp = Stopwatch.GetTimestamp();
        AppRuntimeInfo.ProcessStartUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        bool software = Array.Exists(args, static a => string.Equals(a, "--software", StringComparison.OrdinalIgnoreCase));
        AppRuntimeInfo.RequestedSoftware = software;

        return AwAppBuilder.Create()
#if DEBUG
            .UseDevToolsPanel()
#endif
            .UseShadcnTheme()
            .Run<MainPage>(args, window =>
            {
                window.Title = software
                    ? "AwAUI Perf Studio (Software Rasterizer)"
                    : "AwAUI Perf Studio (GPU D3D11)";
                window.Size = new Size(1280, 820);
            });
    }
}

public static class AppRuntimeInfo
{
    public static long StartTimestamp { get; set; }
    public static DateTime ProcessStartUtc { get; set; }
    public static bool RequestedSoftware { get; set; }
    public static double FirstFrameMs { get; set; }
}
