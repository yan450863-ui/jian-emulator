using AiAndroid.Core;
using System.Text.Json.Nodes;

internal static class PerformanceChecks
{
    public static async Task RunAsync(string root)
    {
        string isolated = Path.Combine(root, "废弃文件", "性能检查-0.1.21", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(isolated, "运行时"));
        File.WriteAllText(Path.Combine(isolated, "运行时", "native-path.txt"), root);
        var old = new Device { Id = "android-00000210", Snapshot = "freeze_123", ProjectName = "原机" };
        var oh = new Device { Id = "ohos-00000211", OsVersion = Device.Harmony, IdleSeconds = 0 };
        JsonDefaults.WriteAtomic(Path.Combine(isolated, "数据", "instances.json"), new[] { old, oh });
        var passed = new List<string>();
        void Check(bool condition, string name) {
            if (!condition) throw new Exception(name);
            passed.Add(name);
        }
        using (var m = new DeviceManager(isolated)) {
            foreach (var p in PerformancePreset.Choices) {
                await m.DispatchAsync("create_performance", new() { ["projectName"] = p.Id, ["purpose"] = "性能检查", ["preset"] = p.Id });
                var d = m.FindProject(p.Id);
                var config = File.ReadAllText(Path.Combine(m.DevicePath(d), "config.ini"));
                Check(d.MemoryMb == p.MemoryMb && d.Cores == p.Cores && d.Renderer == p.Renderer && d.Width == p.Width &&
                    d.Height == p.Height && d.ScreenDensity == p.Dpi && d.FrameLimit == p.Fps && config.Contains($"hw.lcd.vsync={p.Fps}") &&
                    config.Contains("hw.gpu.mode=" + (p.Renderer == "swiftshader" ? "swiftshader" : "host")), p.Label + "预设与 AVD 配置");
            }
            async Task Reject(string id, string field, object value, string code) {
                var args = new JsonObject { ["instanceId"] = id, [field] = JsonValue.Create(value) };
                try { await m.DispatchAsync("configure_performance", args); throw new Exception("未拦截 " + field); }
                catch (AppFault ex) when (ex.Code == code) { passed.Add(field + " " + code); }
            }
            await Reject(old.Id, "renderer", "host", "HARDWARE_LOCKED");
            await Reject(old.Id, "frameLimit", 90, "INVALID_PERFORMANCE");
            await Reject(oh.Id, "renderer", "host", "ANDROID_ONLY");
            await Reject(oh.Id, "preset", "light", "ANDROID_ONLY");
            await m.DispatchAsync("configure_performance", new() { ["instanceId"] = old.Id, ["frameLimit"] = 60, ["backgroundSaver"] = true });
            var small = PreviewPolicy.Plan(old, 350, 786, 30);
            Check(small == new PreviewPlan(384, 832, 30) && PreviewPolicy.Plan(old, 1600, 3000, 2).Height == 720, "按窗口尺寸缩放与空闲限幅");
            Check(PreviewPolicy.FramesPerSecond(true, false, false, TimeSpan.Zero, 60, true) == 0 &&
                PreviewPolicy.FramesPerSecond(true, false, true, TimeSpan.Zero, 60, true) == 60 &&
                PreviewPolicy.FramesPerSecond(true, false, true, TimeSpan.FromSeconds(16), 60) == 2 &&
                PreviewPolicy.FramesPerSecond(true, true, true, TimeSpan.Zero) == 0, "激活、空闲、后台节能和最小化");
        }
        using (var m = new DeviceManager(isolated)) {
            var d = m.Get(old.Id);
            Check(d.State == DeviceState.Frozen && d.ProcessId == null && d.FrameLimit == 60 && d.BackgroundSaver &&
                d.Renderer == "swiftshader" && d.Snapshot == old.Snapshot && d.LastActivity == old.LastActivity, "冻结实例设置持久化且不唤醒");
        }
        JsonDefaults.WriteAtomic(Path.Combine(root, "验收资料", "0.1.21", "性能检查.json"), passed);
        Console.WriteLine(string.Join(Environment.NewLine, passed));
    }
}
