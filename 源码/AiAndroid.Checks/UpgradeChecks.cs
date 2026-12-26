using AiAndroid.Core;
using System.Text.Json.Nodes;

internal static class UpgradeChecks
{
    public static async Task RunAsync(string root)
    {
        string isolated = Path.Combine(root, "废弃文件", "0.1.20-checks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(isolated, "运行时"));
        File.WriteAllText(Path.Combine(isolated, "运行时", "native-path.txt"), root);
        string store = Path.Combine(isolated, "数据", "instances.json");
        var android = new Device { Id = "android-00000001", ProjectName = "示例", ProjectAliases = ["Demo"], Snapshot = "freeze_1", PendingSnapshot = "freeze_2" };
        var harmony = new Device { Id = "ohos-00000002", OsVersion = Device.Harmony, IdleSeconds = 0 };
        var spare = new Device { Id = "android-00000003" };
        string dir = Path.Combine(isolated, "数据", "avd", android.Id + ".avd", "snapshots", "freeze_2");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "snapshot.pb"), "metadata");
        JsonDefaults.WriteAtomic(store, new[] { android, harmony, spare });
        var passed = new List<string>();
        void Check(bool valid, string title) { if (!valid) throw new Exception(title); passed.Add(title); }
        async Task Reject(string code, Func<Task> action) {
            try { await action(); throw new Exception("未拦截 " + code); }
            catch (AppFault ex) when (ex.Code == code) { passed.Add(code); }
        }
        using (var manager = new DeviceManager(isolated)) {
            var a = manager.FindProject("ＤＥＭＯ");
            Check(a.Snapshot == "freeze_1" && a.Notice != null && a.PendingSnapshot == null, "残缺快照不替换原记录");
            await Reject("PROJECT_VERSION_NOT_BOUND", () => manager.DispatchAsync("find_instance", new() { ["projectName"] = "Demo", ["osVersion"] = Device.Harmony }));
            await manager.DispatchAsync("set_ai_project", new() { ["instanceId"] = harmony.Id, ["projectName"] = "示例", ["purpose"] = "鸿蒙功能" });
            Check(manager.FindProject("demo", Device.Harmony).Id == harmony.Id && manager.FindProject("示例").Id == a.Id, "跨版本绑定及别名检索保留原默认机");
            await Reject("PROJECT_ALREADY_BOUND", () => manager.DispatchAsync("set_ai_project", new() { ["instanceId"] = spare.Id, ["projectName"] = "示例", ["purpose"] = "冲突" }));
            await Reject("UNKNOWN_VERSION", () => manager.DispatchAsync("find_instance", new() { ["projectName"] = "Demo", ["osVersion"] = "bad" }));
            await manager.DispatchAsync("set_ai_project", new() { ["instanceId"] = harmony.Id, ["projectName"] = "示例", ["purpose"] = "鸿蒙功能", ["makeDefault"] = true });
            Check((await manager.CreateAsync("复用", projectName:"Demo")).Id == harmony.Id &&
                (await manager.CreateAsync("复用", projectName:"Demo", osVersion:Device.Android)).Id == a.Id && manager.List().Length == 3, "默认复用与指定版本复用");
            Check(a.LastActivity == android.LastActivity && a.State == DeviceState.Frozen && manager.List().All(x => x.ProcessId == null), "查询绑定不唤醒且不改计时");
            for (int i = 0; i < 30 && a.Resources == null; i++) await Task.Delay(100);
            Check(a.Resources?.AllocatedBytes > 0 && a.Resources.DisplayFps == 0 && a.Resources.WorkingSetBytes == 0, "冻结设备磁盘采样及零预览");
            foreach (string f in new[] { "hardware.ini", "ram.bin", "textures.bin" }) File.WriteAllText(Path.Combine(dir, f), "test");
            File.WriteAllText(Path.Combine(dir,"ai-android-boot-id.txt"), Guid.NewGuid().ToString());
            File.WriteAllText(Path.Combine(dir,"ai-android-graphics.txt"), "swiftshader");
            File.WriteAllText(Path.Combine(dir,"ai-android-runtime.txt"), manager.Fingerprint);
            a.PendingSnapshot = "freeze_2";
            JsonDefaults.WriteAtomic(store, manager.List());
        }
        using (var manager = new DeviceManager(isolated)) {
            var a = manager.Get(android.Id);
            Check(a.Snapshot == "freeze_2" && a.PreviousSnapshot == "freeze_1" && a.State == DeviceState.Frozen, "重开后完成待提交快照");
            Check(manager.FindProject("Demo").Id == harmony.Id && manager.FindProject("Demo", Device.Android).Id == a.Id, "默认机持久化");
            await Reject("SNAPSHOT_CHANGED", () => manager.RestorePreviousAsync(a, "freeze_0"));
            await Reject("SNAPSHOT_SAVE_FAILED", () => manager.RestorePreviousAsync(a, "freeze_1"));
            Check(a.Snapshot == "freeze_2" && a.State == DeviceState.Frozen, "错误回滚请求不修改冻结状态");
        }
        JsonDefaults.WriteAtomic(Path.Combine(root, "验收资料", "0.1.20", "隔离检查.json"), passed);
        Console.WriteLine(string.Join(Environment.NewLine, passed));
    }
}
