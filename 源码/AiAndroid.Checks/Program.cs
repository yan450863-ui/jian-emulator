using AiAndroid.Core;
using System.Text.Json;

if (args.FirstOrDefault() == "--engine-fixture") { await Task.Delay(30000); return; }
string root = ProjectPaths.FindRoot();
if (args.Contains("--reconnect")) { await ReconnectChecks.RunAsync(root, args.SkipWhile(x => x != "--reconnect").Skip(1).FirstOrDefault()); return; }
if (args.Contains("--elements")) { ElementChecks.Run(); ElementChecks.Archive(root); return; }
if (args.Contains("--performance")) { await PerformanceChecks.RunAsync(root); return; }
if (args.Contains("--upgrade")) { await UpgradeChecks.RunAsync(root); return; }
if (args.Contains("--install")) { await InstallChecks.RunAsync(root); return; }
if (args.Contains("--display")) { await DisplayChecks.RunAsync(root, args.Contains("--continue-after-defaults")); return; }
if (args.Contains("--ai-project")) { await AiProjectChecks.RunAsync(root); return; }
if (args.Contains("--development")) { await DevelopmentChecks.RunAsync(root, args.Contains("--continue-after-binding")); return; }
if (args.Contains("--touch")) { TouchChecks.Run(root); return; }
if (args.Contains("--abi")) { AbiChecks.Run(root); return; }
string fixtures = Path.Combine(root, "验收资料", "安全边界夹具");
Directory.CreateDirectory(fixtures);
var results = new List<object>();
void Expect(string name, string? expectedCode, Action action) {
    try {
        action();
        if (expectedCode != null) throw new Exception("未触发预期保护：" + expectedCode);
        results.Add(new { name, passed = true });
    } catch (AppFault fault) when (fault.Code == expectedCode) { results.Add(new { name, passed = true, errorCode = fault.Code }); }
}
long boundary = 3584L * 1024 * 1024;
Expect("磁盘预检：低于保存所需余量时拒绝", "DISK_FULL", () => SnapshotSafety.RequireSpace(boundary - 1, 3072));
Expect("空间等于内存与余量时允许保存", null, () => SnapshotSafety.RequireSpace(boundary, 3072));
Expect("大内存实例按64位计算磁盘需求", "DISK_FULL", () => SnapshotSafety.RequireSpace(8L * 1024 * 1024 * 1024, 8192));
Expect("快照缺少元数据不能提交", "SNAPSHOT_SAVE_FAILED", () => SnapshotSafety.RequireComplete(fixtures));
File.WriteAllBytes(Path.Combine(fixtures,"snapshot.pb"), []);
Expect("空快照元数据不能提交", "SNAPSHOT_SAVE_FAILED", () => SnapshotSafety.RequireComplete(fixtures));
File.Delete(Path.Combine(fixtures,"snapshot.pb"));
Directory.Delete(fixtures);
JsonDefaults.WriteAtomic(Path.Combine(root,"验收资料","安全边界结果.json"), results);
Console.WriteLine(JsonSerializer.Serialize(results, JsonDefaults.Options));
