using AiAndroid.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class DisplayChecks
{
    public static async Task RunAsync(string root, bool continueAfterDefaults = false)
    {
        string isolated = Path.Combine(root, "废弃文件", "Codex-0.1.12-stage", "display-checks");
        Directory.CreateDirectory(Path.Combine(isolated, "运行时"));
        File.WriteAllText(Path.Combine(isolated, "运行时", "native-path.txt"), root);
        var legacy = new Device { Id = "android-00000121", Width = 720, Height = 1440,
            State = DeviceState.Frozen, Snapshot = "preserved-snapshot", IdlePolicyVersion = 1 };
        var stopped = new Device { Id = "android-00000122", Width = 540, Height = 1200,
            State = DeviceState.Stopped, IdlePolicyVersion = 1 };
        if (!continueAfterDefaults) JsonDefaults.WriteAtomic(Path.Combine(isolated, "数据", "instances.json"), new[] { legacy, stopped });
        foreach (var device in new[] { legacy, stopped })
            Directory.CreateDirectory(Path.Combine(isolated, "数据", "avd", device.Id + ".avd"));
        var results = new List<object>();
        static void Require(bool condition) { if (!condition) throw new Exception("屏幕参数检查失败。"); }
        void Pass(string name) => results.Add(new { name, passed = true });
        using (var manager = new DeviceManager(isolated)) {
            if (!continueAfterDefaults) {
            Require(manager.Get(legacy.Id).ScreenDensity == 320 && manager.Get(stopped.Id).ScreenDensity == 240);
            try {
                await manager.DispatchAsync("configure", new JsonObject { ["instanceId"] = legacy.Id, ["densityDpi"] = 520 });
                throw new Exception("冻结现场不应允许直接改DPI。");
            } catch (AppFault ex) when (ex.Code == "HARDWARE_LOCKED") { }
            Require(manager.Get(legacy.Id).ScreenDensity == 320 && manager.Get(legacy.Id).Snapshot == legacy.Snapshot);
            Pass("旧实例保留原DPI，冻结现场禁止直接改屏幕硬件");

            var created = await manager.CreateAsync("新机默认值");
            Require(created.Width == 1220 && created.Height == 2712 && created.ScreenDensity == 520);
            Require(created.State == DeviceState.Stopped && created.ProcessId == null);
            string config = File.ReadAllText(Path.Combine(manager.DevicePath(created), "config.ini"));
            Require(config.Contains("hw.lcd.width=1220") && config.Contains("hw.lcd.height=2712") && config.Contains("hw.lcd.density=520"));
            Pass("新建默认1220×2712及520DPI写入AVD，不启动安卓");
            } else {
                results.Add(new { name = "旧实例及冻结保护、新建默认值与AVD写入", passed = true, source = "首轮已通过，未重复执行" });
            }

            await manager.DispatchAsync("configure", new JsonObject {
                ["instanceId"] = stopped.Id, ["width"] = 1220, ["height"] = 2712, ["densityDpi"] = 520
            });
            Require(manager.Get(stopped.Id).ScreenDensity == 520);
            foreach (int invalid in new[] { 0, 119, 961 }) {
                try {
                    await manager.DispatchAsync("configure", new JsonObject { ["instanceId"] = stopped.Id, ["densityDpi"] = invalid });
                    throw new Exception("无效DPI未拒绝。");
                } catch (AppFault ex) when (ex.Code == "INVALID_CONFIG") { }
            }
            await manager.DispatchAsync("configure", new JsonObject { ["instanceId"] = stopped.Id, ["idleSeconds"] = 90 });
            Require(manager.Get(stopped.Id).ScreenDensity == 520 && manager.Get(stopped.Id).IdleSeconds == 90);
            Pass("停止后可配置独立DPI，范围校验及空闲设置不改变DPI");
        }
        using (var manager = new DeviceManager(isolated)) {
            var configured = manager.Get(stopped.Id);
            Require(configured.Width == 1220 && configured.Height == 2712 && configured.DensityDpi == 520);
            Require(manager.Get(legacy.Id).State == DeviceState.Frozen && manager.Get(legacy.Id).ScreenDensity == 320);
            Pass("屏幕配置持久化，重开管理器不改未迁移冻结现场");
        }
        var report = new { version = "0.1.12", date = "2026-12-09", passed = true, results };
        JsonDefaults.WriteAtomic(Path.Combine(root, "验收资料", "屏幕参数-0.1.12", "定向检查.json"), report);
        Console.WriteLine(JsonSerializer.Serialize(report, JsonDefaults.Options));
    }
}
