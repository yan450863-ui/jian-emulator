using AiAndroid.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class AiProjectChecks
{
    public static async Task RunAsync(string root)
    {
        string isolated = Path.Combine(root, "废弃文件", "Codex-0.1.11-stage", "checks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(isolated, "运行时"));
        File.WriteAllText(Path.Combine(isolated, "运行时", "native-path.txt"), root);
        var seed = new[] {
            new Device { Id = "android-00000111", Name = "项目测试机", State = DeviceState.Frozen,
                PreferredAbi = "x86_64", ProjectAliases = ["ExistingAlias"], IdlePolicyVersion = 1 },
            new Device { Id = "android-00000112", Name = "其他项目机", State = DeviceState.Frozen,
                ProjectName = "其他项目", Purpose = "其他项目回归", ProjectAliases = ["OtherApp"], IdlePolicyVersion = 1 }
        };
        JsonDefaults.WriteAtomic(Path.Combine(isolated, "数据", "instances.json"), seed);
        var checks = new List<object>();
        void Require(bool ok) { if (!ok) throw new Exception("AI 设置定向检查未通过。"); }
        void Pass(string name) => checks.Add(new { name, passed = true });
        JsonObject Settings(string project = "示例项目", string purpose = "源码更新与功能回归") => new() {
            ["instanceId"] = seed[0].Id, ["projectName"] = project, ["purpose"] = purpose
        };
        async Task Reject(DeviceManager manager, string code, JsonObject args) {
            string before = File.ReadAllText(Path.Combine(isolated, "数据", "instances.json"));
            try { await manager.DispatchAsync("set_ai_project", args); }
            catch (AppFault ex) when (ex.Code == code) {
                Require(File.ReadAllText(Path.Combine(isolated, "数据", "instances.json")) == before);
                return;
            }
            throw new Exception("未触发预期保护：" + code);
        }
        using (var manager = new DeviceManager(isolated)) {
            var device = manager.Get(seed[0].Id);
            var activity = device.LastActivity;
            await manager.DispatchAsync("set_ai_project", Settings());
            Require(manager.FindProject("示例项目").Id == device.Id && device.Purpose == "源码更新与功能回归");
            Require(device.PreferredAbi == "x86_64" && device.ProjectAliases.SequenceEqual(["ExistingAlias"]));
            Pass("AI直接绑定既有实例，省略别名和架构保留原值");

            var update = Settings(); update["aliases"] = new JsonArray("Ｄｅｍｏ", "demo"); update["preferredAbi"] = "auto";
            await manager.DispatchAsync("set_ai_project", update);
            Require(manager.FindProject("DEMO").Id == device.Id && device.ProjectAliases.Length == 1 && device.PreferredAbi == "auto");
            update["aliases"] = new JsonArray();
            await manager.DispatchAsync("set_ai_project", update);
            Require(device.ProjectAliases.Length == 0);
            Pass("AI更新别名和架构，规范化去重并支持显式清空别名");

            await Reject(manager, "PROJECT_REQUIRED", Settings(" "));
            await Reject(manager, "PURPOSE_REQUIRED", Settings(purpose: " "));
            var missingPurpose = Settings(); missingPurpose.Remove("purpose");
            await Reject(manager, "PURPOSE_REQUIRED", missingPurpose);
            await Reject(manager, "INVALID_PURPOSE", Settings(purpose: new string('a', 201)));
            await Reject(manager, "INVALID_PROJECT_NAME", Settings("项目\u0001"));
            var invalidAbi = Settings(); invalidAbi["preferredAbi"] = "unknown";
            await Reject(manager, "INVALID_BUILD_ABI", invalidAbi);
            Pass("AI必填项目用途及格式校验，失败不改实例文件");

            await Reject(manager, "PROJECT_ALREADY_BOUND", Settings("OtherApp"));
            var aliasConflict = Settings(); aliasConflict["aliases"] = new JsonArray("其他项目");
            await Reject(manager, "PROJECT_ALREADY_BOUND", aliasConflict);
            device.ManualControl = true;
            await Reject(manager, "MANUAL_CONTROL", Settings());
            device.ManualControl = false;
            Pass("拒绝占用其他实例的项目或别名，遵守人工接管");

            var first = Settings("并发项目"); first["aliases"] = new JsonArray("RaceAlias");
            var second = Settings("并发项目"); second["instanceId"] = seed[1].Id;
            var results = await Task.WhenAll(new[] { first, second }.Select(async args => {
                try { await manager.DispatchAsync("set_ai_project", args); return "ok"; }
                catch (AppFault ex) { return ex.Code; }
            }));
            Require(results.Count(result => result == "ok") == 1 && results.Count(result => result == "PROJECT_ALREADY_BOUND") == 1);
            Require(manager.List().Length == 2 && manager.List().All(d => d.State == DeviceState.Frozen && d.ProcessId == null));
            Require(device.LastActivity == activity);
            Pass("并发绑定保持项目唯一，不新建、不唤醒、不刷新计时");
        }
        using (var manager = new DeviceManager(isolated)) {
            Require(manager.FindProject("racealias").Id == seed[0].Id && manager.FindProject("并发项目").Purpose == "源码更新与功能回归");
            Pass("重开管理器后按别名复用原实例，项目用途持久保存");
        }
        var report = new { version = "0.1.11", date = "2026-12-08", passed = true, checks };
        JsonDefaults.WriteAtomic(Path.Combine(root, "验收资料", "AI设置-0.1.11", "定向检查.json"), report);
        Console.WriteLine(JsonSerializer.Serialize(report, JsonDefaults.Options));
    }
}
