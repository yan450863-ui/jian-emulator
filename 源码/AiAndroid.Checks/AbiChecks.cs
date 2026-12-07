using AiAndroid.Core;
using System.IO.Compression;

internal static class AbiChecks
{
    public static void Run(string root)
    {
        string fixtures = Path.Combine(root, "废弃文件", "Codex-0.1.8-stage", "abi-fixtures");
        Directory.CreateDirectory(fixtures);
        var results = new List<object>();
        string[] translated = ["x86_64", "arm64-v8a"];
        string[] native = ["x86_64"];
        static void Require(bool value) { if (!value) throw new Exception("APK 架构验收失败。"); }
        static void Reject(string code, Action action) {
            try { action(); } catch (AppFault fault) when (fault.Code == code) { return; }
            throw new Exception("未触发预期架构保护：" + code);
        }
        void Check(string name, Action action) { action(); results.Add(new { name, passed = true }); }
        string Make(string scenario, string fileName, string variant, params string[] abis) {
            string apk = Path.Combine(fixtures, scenario, "app", "build", "outputs", "apk", variant, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(apk)!);
            using var archive = ZipFile.Open(apk, ZipArchiveMode.Create);
            archive.CreateEntry("AndroidManifest.xml");
            foreach (string abi in abis) archive.CreateEntry("lib/" + abi + "/libfixture.so");
            return apk;
        }
        BuildArtifact Pick(string scenario, string[] supported) => GradleApkBuilder.SelectApk(
            Path.Combine(fixtures, scenario), ":app:assembleDebug", supported, "Gradle fixture output");

        Check("实测架构解析与未知能力拒绝", () => {
            Require(ApkAbi.ParseSupported("x86_64,arm64-v8a\n").SequenceEqual(translated));
            Reject("ABI_UNAVAILABLE", () => ApkAbi.ParseSupported("\n"));
            Reject("ABI_UNAVAILABLE", () => ApkAbi.ParseSupported("x86_64 warning"));
        });
        Check("ARM64仅在安卓声明支持时允许安装", () => {
            string apk = Make("arm-install", "phone.apk", "debug", "arm64-v8a");
            var abis = ApkAbi.Read(apk);
            Require(abis.SequenceEqual(new[] { "arm64-v8a" }));
            ApkAbi.RequireCompatible(abis, translated);
            Reject("APK_ABI_UNSUPPORTED", () => ApkAbi.RequireCompatible(abis, native));
        });
        Check("32位ARM或x86不从64位能力推断兼容", () => {
            Reject("APK_ABI_UNSUPPORTED", () => ApkAbi.RequireCompatible(new[] { "armeabi-v7a" }, translated));
            Reject("APK_ABI_UNSUPPORTED", () => ApkAbi.RequireCompatible(new[] { "x86" }, translated));
        });
        Check("无原生库和多架构APK仍可安装", () => {
            Require(ApkAbi.Read(Make("neutral", "app.apk", "debug")).Length == 0);
            ApkAbi.RequireCompatible([], translated);
            ApkAbi.RequireCompatible(new[] { "arm64-v8a", "x86_64" }, native);
        });
        Check("自动选择优先设备原生架构", () => {
            Make("phone-first", "app-arm64-v8a-debug.apk", "debug", "arm64-v8a");
            Make("phone-first", "app-x86_64-debug.apk", "debug", "x86_64");
            Require(Pick("phone-first", translated).Abi == "x86_64");
            Require(Pick("phone-first", native).Abi == "x86_64");
        });
        Check("通用文件名不能绕过架构检测", () => {
            Make("unsupported-universal", "app-universal.apk", "debug", "armeabi-v7a");
            Reject("APK_ABI_UNSUPPORTED", () => Pick("unsupported-universal", translated));
            string universal = Make("universal", "app-universal.apk", "debug", "arm64-v8a", "x86_64");
            Make("universal", "app-arm64.apk", "debug", "arm64-v8a");
            Require(Pick("universal", translated).ApkPath == universal);
        });
        Check("构建任务只选对应变体并拒绝同架构歧义", () => {
            string debug = Make("variants", "app-debug.apk", "debug", "arm64-v8a");
            Make("variants", "app-release.apk", "release", "arm64-v8a");
            Require(Pick("variants", translated).ApkPath == debug);
            Make("ambiguous", "app-one.apk", "debug", "arm64-v8a");
            Make("ambiguous", "app-two.apk", "debug", "arm64-v8a");
            Reject("APK_AMBIGUOUS", () => Pick("ambiguous", translated));
        });
        Check("只有ARM64产物时不要求补打x86包", () => {
            Make("arm-only", "phone-debug.apk", "debug", "arm64-v8a");
            Require(Pick("arm-only", translated).Abi == "arm64-v8a");
            Reject("APK_ABI_UNSUPPORTED", () => Pick("arm-only", native));
            Directory.CreateDirectory(Path.Combine(fixtures, "empty"));
            Reject("APK_NOT_FOUND", () => Pick("empty", translated));
        });
        var report = new { version = "0.1.8", date = "2026-12-06", passed = true, checks = results };
        JsonDefaults.WriteAtomic(Path.Combine(root, "验收资料", "ARM64接入-0.1.8", "架构选择验收.json"), report);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, JsonDefaults.Options));
    }
}
