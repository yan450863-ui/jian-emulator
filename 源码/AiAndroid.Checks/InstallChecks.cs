using AiAndroid.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class InstallChecks
{
    public static async Task RunAsync(string root)
    {
        var isolated = Path.Combine(root, "废弃文件", "install-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isolated);
        static void Require(bool ok, string name) {
            if (!ok) throw new Exception(name);
            Console.WriteLine("PASS " + name);
        }
        try {
            foreach (var dir in new[] { "emulator", "system-images/android-35/google_apis/x86_64" }) {
                var folder = Directory.CreateDirectory(Path.Combine(isolated, "运行时", dir));
                File.WriteAllText(Path.Combine(folder.FullName, "source.properties"), "fixture");
            }
            var seed = new Device { Snapshot = "test", PreferredAbi = "x86_64" };
            JsonDefaults.WriteAtomic(Path.Combine(isolated, "数据", "instances.json"), new[] { seed });
            using var manager = new DeviceManager(isolated);
            var device = manager.Get(seed.Id);
            var before = device.LastActivity;
            JsonObject args = new() { ["instanceId"] = device.Id };
            async Task Reject(string action, string code, string stage) {
                try { await manager.DispatchAsync(action, args); }
                catch (AppFault e) when (e.Code == code) {
                    Require(e.Install is { InProgress: false, NextAction.Length: > 0, InstallState: "not_started" }
                        && e.Install.Stage == stage, action + " " + code);
                    return;
                }
                throw new Exception("Expected " + code);
            }
            await Reject("build_install", "BUILD_PROJECT_NOT_SET", "build_config");
            await Reject("install_apk", "APK_MISSING", "apk");
            args["path"] = Path.Combine(isolated, "损坏.apk");
            File.WriteAllText(args["path"]!.GetValue<string>(), "invalid");
            await Reject("install_and_start", "APK_INVALID", "apk");
            args.Remove("path");
            await Reject("check_install", "BUILD_PROJECT_NOT_SET", "build_config");
            var status = JsonSerializer.SerializeToNode(manager.Status(device), JsonDefaults.Options)!;
            Require(status["lastInstall"]?["code"]?.ToString() == "APK_INVALID" && !device.IsBuilding &&
                before == device.LastActivity && device.State == DeviceState.Frozen, "preflight preserves lastInstall and frozen state");
            var pending = new InstallProgress("install_and_start", "install", DateTimeOffset.UtcNow, InstallState: "unknown");
            var denied = pending.Failure(new AppFault("ADB_FAILED", "Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: test]"));
            Require(denied.Install is { InstallState: "failed", AndroidCode: "INSTALL_FAILED_UPDATE_INCOMPATIBLE" }
                && denied.Install.NextAction!.Contains("签名"), "signature conflict");
            Require(pending.Failure(new AppFault("COMMAND_TIMEOUT", "timeout")).Install!.InstallState == "unknown", "timeout");
            var installed = pending with { Stage = "wait_foreground", InstallState = "installed" };
            Require(installed.Failure(new AppFault("APP_NOT_READY", "timeout")).Install is { InstallState: "installed" } result
                && result.NextAction!.Contains("不要重装"), "installed but not ready");
        } finally { Directory.Delete(isolated, recursive: true); }
    }
}
