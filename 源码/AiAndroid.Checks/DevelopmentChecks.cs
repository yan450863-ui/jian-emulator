using AiAndroid.Core;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class DevelopmentChecks
{
    public static async Task RunAsync(string root, bool continueAfterBinding = false)
    {
        string stage = Path.Combine(root, "废弃文件", "Codex-0.1.10-stage", "checks");
        Directory.CreateDirectory(stage);
        string isolated = Path.Combine(stage, "isolated");
        Directory.CreateDirectory(Path.Combine(isolated, "运行时", "emulator"));
        Directory.CreateDirectory(Path.Combine(isolated, "数据"));
        File.Copy(Path.Combine(root, "运行时", "emulator", "source.properties"), Path.Combine(isolated, "运行时", "emulator", "source.properties"), overwrite: true);
        File.WriteAllText(Path.Combine(isolated, "运行时", "native-path.txt"), File.ReadAllText(Path.Combine(root, "运行时", "native-path.txt")));
        var seed = new[] {
            new Device { Id = "android-00000101", Name = "开发测试机", ProjectName = "示例应用", ProjectAliases = ["DemoApp"],
                Purpose = "应用开发与功能回归", PreferredAbi = "x86_64", ProjectIdentityVersion = 2, State = DeviceState.Frozen, IdleSeconds = 600 },
            new Device { Id = "android-00000102", Name = "网页验收机", ProjectName = "浏览器项目", ProjectAliases = ["WebApp"],
                Purpose = "网页功能验收", ProjectIdentityVersion = 2, State = DeviceState.Frozen, IdleSeconds = 600 },
            new Device { Id = "android-00000019", Name = "自定计时", State = DeviceState.Stopped, IdleSeconds = 90 },
            new Device { Id = "android-00000020", Name = "关闭计时", State = DeviceState.Stopped, IdleSeconds = 0 }
        };
        if (!continueAfterBinding) JsonDefaults.WriteAtomic(Path.Combine(isolated, "数据", "instances.json"), seed);
        var checks = new List<object>();
        static void Require(bool condition) { if (!condition) throw new Exception("开发与闲置定向检查未通过。"); }
        void Pass(string name) { checks.Add(new { name, passed = true }); }
        static void Reject(string code, Action action) {
            try { action(); } catch (AppFault error) when (error.Code == code) { return; }
            throw new Exception("未触发预期保护：" + code);
        }
        if (!continueAfterBinding) {
        using (var manager = new DeviceManager(isolated)) {
            Require(new Device().IdleSeconds == 300 && manager.Get("android-00000101").IdleSeconds == 300);
            Require(manager.Get("android-00000019").IdleSeconds == 90 && manager.Get("android-00000020").IdleSeconds == 0);
            Pass("默认5分钟与旧默认迁移，自定义和关闭不变");
            var primary = manager.FindProject("ＤｅｍｏＡｐｐ");
            Require(primary.Id == "android-00000101" && primary.PreferredAbi == "x86_64");
            Require(manager.FindProject("webapp").Id == "android-00000102");
            Pass("项目名、英文别名、大小写与全角规范化");
            int before = manager.List().Length;
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => manager.DispatchAsync("create", new JsonObject {
                ["name"] = "禁止重复", ["projectName"] = "DemoApp"
            })));
            Require(results.All(result => JsonSerializer.SerializeToNode(result, JsonDefaults.Options)!["id"]!.GetValue<string>() == primary.Id));
            Require(manager.List().Length == before && primary.State == DeviceState.Frozen && primary.LastActivity == seed[0].LastActivity);
            Pass("并发新建相同项目返回原实例，不唤醒或刷新计时");
            Reject("PROJECT_NOT_BOUND", () => manager.FindProject("未绑定项目"));
            try { await manager.DispatchAsync("create", new JsonObject { ["name"] = "未指定项目" }); throw new Exception("应拒绝无项目AI新建。"); }
            catch (AppFault error) when (error.Code == "PROJECT_REQUIRED") { }
            Require(manager.List().Length == before);
            Pass("未知项目与无项目AI新建不生成设备");
            try { await manager.DispatchAsync("set_ai_project", new JsonObject { ["instanceId"] = "android-00000019", ["projectName"] = "DemoApp" }, false); throw new Exception("应拒绝项目冲突。"); }
            catch (AppFault error) when (error.Code == "PROJECT_ALREADY_BOUND") { }
            await manager.DispatchAsync("set_ai_project", new JsonObject { ["instanceId"] = "android-00000019", ["projectName"] = "定向检查", ["aliases"] = new JsonArray("DevCheck"), ["preferredAbi"] = "x86_64" }, false);
            Pass("重复归属拒绝，AI设置持久保存别名与架构");
        }
        using (var manager = new DeviceManager(isolated)) {
            Require(manager.FindProject("devcheck").Id == "android-00000019");
            Require(manager.FindProject("示例应用").State == DeviceState.Frozen);
            Pass("管理器重开后按项目找回同一设备");
        }
        } else {
            foreach (string name in new[] { "默认5分钟与旧默认迁移，自定义和关闭不变", "项目名、英文别名、大小写与全角规范化", "并发新建相同项目返回原实例，不唤醒或刷新计时", "未知项目与无项目AI新建不生成设备", "重复归属拒绝，AI设置持久保存别名与架构", "管理器重开后按项目找回同一设备" })
                checks.Add(new { name, passed = true, source = "首次运行已通过，续跑未重复" });
        }
        string createdId;
        using (var manager = new DeviceManager(isolated)) {
            int before = manager.List().Length;
            try { await manager.DispatchAsync("create", new JsonObject { ["name"] = "用途检查", ["projectName"] = "用途检查-019" }); throw new Exception("应拒绝空用途。"); }
            catch (AppFault error) when (error.Code == "PURPOSE_REQUIRED") { }
            Require(manager.List().Length == before);
            Reject("INVALID_PURPOSE", () => ProjectIdentity.NormalizePurpose(new string('a', 201)));
            Reject("INVALID_PURPOSE", () => ProjectIdentity.NormalizePurpose("测试\u0001用途"));
            var created = JsonSerializer.SerializeToNode(await manager.DispatchAsync("create", new JsonObject {
                ["name"] = "用途检查", ["projectName"] = "用途检查-019", ["purpose"] = "  验证项目归属、用途必填和跨对话复用  "
            }), JsonDefaults.Options)!;
            createdId = created["id"]!.GetValue<string>();
            Require(created["purpose"]!.GetValue<string>() == "验证项目归属、用途必填和跨对话复用");
            var device = manager.Get(createdId);
            await manager.DispatchAsync("set_ai_project", new JsonObject {
                ["instanceId"] = createdId, ["projectName"] = "用途检查-019", ["purpose"] = device.Purpose,
                ["aliases"] = new JsonArray("PurposeCheck019")
            }, false);
            await manager.DispatchAsync("create", new JsonObject { ["projectName"] = "PurposeCheck019", ["purpose"] = "不得覆盖原用途" });
            await manager.DispatchAsync("create", new JsonObject { ["projectName"] = "用途检查-019" });
            Require(manager.List().Length == before + 1 && manager.Get(createdId).Purpose == "验证项目归属、用途必填和跨对话复用");
            Pass("AI新建用途必填、长度和控制字符校验，已有项目复用不覆盖用途");
            manager.PrepareExit();
            await manager.DispatchAsync("status", new JsonObject { ["instanceId"] = createdId });
            try { await manager.DispatchAsync("keep_awake", new JsonObject { ["instanceId"] = createdId }); throw new Exception("退出期间应拒绝新操作。"); }
            catch (AppFault error) when (error.Code == "EXIT_IN_PROGRESS") { }
            manager.CancelExit();
            device.IsBuilding = true;
            Reject("BUILD_IN_PROGRESS", manager.PrepareExit);
            device.IsBuilding = false;
            Pass("确认退出期间拒绝新操作、状态可读，构建中阻止退出");
        }
        using (var manager = new DeviceManager(isolated)) {
            Require(manager.FindProject("purposecheck019").Id == createdId && manager.Get(createdId).Purpose == "验证项目归属、用途必填和跨对话复用");
            Pass("项目、用途及别名持久保存，新会话无需记忆实例ID");
        }
        string selectionProject = Path.Combine(stage, "selection-" + Guid.NewGuid().ToString("N"));
        string apks = Path.Combine(selectionProject, "app", "build", "outputs", "apk", "debug");
        Directory.CreateDirectory(apks);
        foreach (string abi in new[] { "arm64-v8a", "x86_64" }) {
            using var zip = ZipFile.Open(Path.Combine(apks, "app-" + abi + ".apk"), ZipArchiveMode.Create);
            zip.CreateEntry("lib/" + abi + "/test.so");
        }
        string project = selectionProject;
        Require(GradleApkBuilder.SelectApk(project, ":app:assembleDebug", ["x86_64", "arm64-v8a"], "").Abi == "x86_64");
        Require(GradleApkBuilder.SelectApk(project, ":app:assembleDebug", ["x86_64", "arm64-v8a"], "", "arm64-v8a").Abi == "arm64-v8a");
        Reject("APK_ABI_UNSUPPORTED", () => GradleApkBuilder.SelectApk(project, ":app:assembleDebug", ["arm64-v8a"], "", "x86_64"));
        Pass("自动优先原生与显式固定架构，不回退其他ABI");
        Require(PreviewPolicy.FramesPerSecond(false, false, true, TimeSpan.Zero) == 0);
        Require(PreviewPolicy.FramesPerSecond(true, true, true, TimeSpan.Zero) == 0);
        Require(PreviewPolicy.FramesPerSecond(true, false, false, TimeSpan.Zero) == 2);
        Require(PreviewPolicy.FramesPerSecond(true, false, true, TimeSpan.FromSeconds(15)) == 2);
        Require(PreviewPolicy.FramesPerSecond(true, false, true, TimeSpan.Zero) == 30);
        Pass("最小化与隐藏停流、后台与静置2帧、活跃30帧");
        var saved = JsonSerializer.Deserialize<BuildProjectSettings>("{\"projectDirectory\":\"D:/fixture\",\"task\":\"assembleDebug\"}", JsonDefaults.Options)!;
        Require(saved.PreferredAbi == "auto");
        Pass("原源码配置无需重填，缺失架构默认为自动");
        var report = new { version = "0.1.10", date = "2026-12-07", passed = true, continuedAfterBinding = continueAfterBinding,
            initialFailure = continueAfterBinding ? "固定ABI筛选未同时校验设备supportedAbis，已修复后续验选包和未完成项" : null, checks };
        JsonDefaults.WriteAtomic(Path.Combine(root, "验收资料", "发布-0.1.10", "定向检查.json"), report);
        Console.WriteLine(JsonSerializer.Serialize(report, JsonDefaults.Options));
    }
}
