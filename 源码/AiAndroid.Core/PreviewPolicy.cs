namespace AiAndroid.Core;

public sealed record PerformancePreset(string Id, string Label, int Cores, int MemoryMb, int Width, int Height,
    int Dpi, int Fps, string Renderer)
{
    public static readonly PerformancePreset[] Choices = [
        new("light", "轻量", 2, 2048, 720, 1600, 320, 15, "swiftshader"),
        new("balanced", "均衡", 2, 3072, 1080, 2400, 440, 30, "swiftshader"),
        new("performance", "高性能", 4, 4096, 1220, 2712, 520, 60, "auto")
    ];

    public static PerformancePreset? Get(string? id) => string.IsNullOrEmpty(id) ? null :
        Choices.FirstOrDefault(p => p.Id == id) ?? throw new AppFault("INVALID_PRESET", "可选 light、balanced 或 performance。");
}

public readonly record struct PreviewPlan(int Width, int Height, int Fps);

public static class PreviewPolicy
{
    public static void Validate(bool harmony, string renderer, int fps)
    {
        if (harmony && (renderer != "virtio" || fps != 2))
            throw new AppFault("ANDROID_ONLY", "OpenHarmony 暂时固定使用 VirtIO 和 2 FPS 预览。");
        if (!harmony && (renderer is not ("auto" or "host" or "swiftshader") || fps is not (15 or 30 or 60)))
            throw new AppFault("INVALID_PERFORMANCE", "渲染器支持 auto、host、swiftshader，帧率支持 15、30、60。");
    }

    public static int FramesPerSecond(bool visible, bool minimized, bool active, TimeSpan idle,
        int limit = 30, bool backgroundSaver = false) =>
        !visible || minimized || !active && backgroundSaver ? 0 : !active || idle >= TimeSpan.FromSeconds(15) ? 2 : limit;

    public static PreviewPlan Plan(Device d, double pixelWidth, double pixelHeight, int fps)
    {
        if (fps <= 0 || pixelWidth <= 0 || pixelHeight <= 0) return default;
        if (d.IsHarmony) return new(d.Width, d.Height, 2);
        // Bucket size changes to avoid reopening the stream for each pixel during resizing.
        int cap = fps <= 2 ? 720 : fps == 15 ? 1200 : 1920;
        int Bucket(double size) => Math.Clamp((int)Math.Ceiling(size / 64) * 64, 64, cap);
        return new(Bucket(pixelWidth), Bucket(pixelHeight), fps);
    }
}
