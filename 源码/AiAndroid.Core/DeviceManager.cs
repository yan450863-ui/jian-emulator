using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AiAndroid.Core;

public sealed class DeviceManager : IDisposable
{
    public string Root { get; }
    public string NativeRoot { get; }
    public string DataRoot => Path.Combine(Root, "数据");
    public string RuntimeRoot => Path.Combine(NativeRoot, "运行时");
    public string AdbPath => Path.Combine(RuntimeRoot, "platform-tools", "adb.exe");
    public int AdbPort { get; } = 15041;
    public string Fingerprint { get; }
    public event Action<Device>? Changed;
    private readonly List<Device> devices;
    private readonly object sync = new();
    private volatile bool exitRequested;
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task idleLoop;
    private readonly SemaphoreSlim creationGate = new(1, 1);
    private readonly SemaphoreSlim bootGate = new(1, 1);
    private readonly Dictionary<string, BuildProjectSettings> buildProjects = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> buildLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BuildProjectSettings> buildSessions = new(StringComparer.OrdinalIgnoreCase);
    private string GradleHome => Path.Combine(DataRoot, "user", "gradle");
    private string StorePath => Path.Combine(DataRoot, "instances.json");
    private string BuildProjectStorePath => Path.Combine(DataRoot, "user", "build-projects.json");

    public DeviceManager(string root)
    {
        Root = Path.GetFullPath(root);
        var nativeFile = Path.Combine(root, "运行时", "native-path.txt");
        NativeRoot = File.Exists(nativeFile) ? File.ReadAllText(nativeFile).Trim() : Root;
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(Path.Combine(DataRoot, "avd"));
        Directory.CreateDirectory(Path.Combine(DataRoot, "user"));
        Directory.CreateDirectory(Path.Combine(DataRoot, "logs"));
        Directory.CreateDirectory(Path.Combine(DataRoot, "tmp"));
        Directory.CreateDirectory(Path.Combine(DataRoot, "localappdata", "Temp", "avd", "running"));
        if (File.Exists(BuildProjectStorePath)) {
            var savedProjects = JsonSerializer.Deserialize<Dictionary<string, BuildProjectSettings>>(File.ReadAllText(BuildProjectStorePath), JsonDefaults.Options)
                ?? throw new AppFault("BUILD_CONFIG_CORRUPT", "源码项目配置损坏，请保留配置文件并重新设置源码目录。");
            foreach (var entry in savedProjects) buildProjects[entry.Key] = entry.Value;
        }
        var emulatorProperties = File.ReadAllText(Path.Combine(RuntimeRoot, "emulator", "source.properties"));
        var imageProperties = File.ReadAllText(Path.Combine(ImagePath, "source.properties"));
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(emulatorProperties + imageProperties + NativeRoot)));
        devices = File.Exists(StorePath) ? JsonSerializer.Deserialize<List<Device>>(File.ReadAllText(StorePath), JsonDefaults.Options)
            ?? throw new AppFault("STORE_CORRUPT", "实例清单损坏，请保留数据并查看日志。") : [];
        foreach (var d in devices) {
            if (!Regex.IsMatch(d.Id, "^android-[a-f0-9]{8}$")) throw new AppFault("STORE_CORRUPT", "实例编号无效。");
            if (d.IdlePolicyVersion < 1) {
                if (d.IdleSeconds == 600) d.IdleSeconds = 300;
                d.IdlePolicyVersion = 1;
            }
            // Project identity belongs to persisted instance metadata, never to a machine-specific ID.
            d.ProjectIdentityVersion = 2;
            d.ManualControl = false;
            if (d.State == DeviceState.Stopping) {
                d.RestoreSnapshotOnStart = false;
                if (!HasOwnedProcess(d)) {
                    d.State = DeviceState.Stopped; d.ProcessId = null; d.ProcessStartedAt = null;
                    d.RecoveryRequired = false; d.Error = null; d.KeepAwakeUntil = null;
                } else {
                    d.State = DeviceState.Error; d.RecoveryRequired = true;
                    d.Error = "管理器在正常关机期间退出，安卓进程仍在运行。请重试停止；不会自动恢复旧快照。";
                    try { d.Connection = DiscoverConnection(d).connection; } catch { }
                }
            }
            if (d.State == DeviceState.Freezing && !HasOwnedProcess(d) && d.PendingSnapshot != null &&
                File.Exists(Path.Combine(DevicePath(d), "snapshots", d.PendingSnapshot, "snapshot.pb"))) {
                d.PreviousSnapshot = d.Snapshot; d.Snapshot = d.PendingSnapshot; d.PendingSnapshot = null;
                string graphicsFile = Path.Combine(DevicePath(d), "snapshots", d.Snapshot, "ai-android-graphics.txt");
                d.SnapshotGraphicsMode = File.Exists(graphicsFile) ? File.ReadAllText(graphicsFile).Trim() : "host";
                d.State = DeviceState.Frozen; d.ProcessId = null; d.ProcessStartedAt = null; d.SnapshotFingerprint = Fingerprint;
                d.RestoreSnapshotOnStart = true;
            }
            if (d.State is DeviceState.Running or DeviceState.Starting or DeviceState.Restoring or DeviceState.Freezing) {
                if (HasOwnedProcess(d)) {
                    d.State = DeviceState.Running; d.Error = null;
                    d.LastActivity = DateTimeOffset.UtcNow;
                    try {
                        d.Connection = DiscoverConnection(d).connection;
                        d.RecoveryRequired = false;
                        Log(d, $"AI_ANDROID_REATTACH pid={d.ProcessId}");
                    } catch (Exception ex) {
                        d.State = DeviceState.Error; d.RecoveryRequired = true;
                        d.Error = "安卓控制接口尚未就绪：" + ex.Message;
                    }
                } else {
                    d.State = DeviceState.Error; d.RecoveryRequired = true;
                    d.Error = "上次运行未正常保存。请明确选择恢复已有快照或冷启动，原数据已保留。";
                }
            } else if (d.State == DeviceState.Error && HasOwnedProcess(d)) {
                TryReattachRunningProcess(d);
            }
        }
        Save();
        idleLoop = IdleLoopAsync(shutdown.Token);
    }

    private string ImagePath => Path.Combine(RuntimeRoot, "system-images", "android-35", "google_apis", "x86_64");
    public Device[] List() { lock (sync) return devices.ToArray(); }
    public Device Get(string id) => List().FirstOrDefault(d => d.Id == id)
        ?? throw new AppFault("INSTANCE_NOT_FOUND", "找不到指定实例。请先按项目名调用 find_instance 或 list_instances，不要另建实例代替。");
    public Device FindProject(string projectName)
    {
        string project = ProjectIdentity.Normalize(projectName);
        if (project.Length == 0) throw new AppFault("PROJECT_REQUIRED", "请指定项目名称，或先调用 list_instances 查看项目归属。");
        var matches = List().Where(d => ProjectIdentity.Matches(d, project)).ToArray();
        return matches.Length switch {
            1 => matches[0],
            0 => throw new AppFault("PROJECT_NOT_BOUND", "未找到项目“" + project + "”。请先 list_instances 确认现有测试机，再调用 set_ai_project 填写项目和用途，不要自动新建。"),
            _ => throw new AppFault("PROJECT_AMBIGUOUS", "项目归属重复，请在 AI 设置中指定唯一实例。")
        };
    }
    public string DevicePath(Device d) => Path.Combine(DataRoot, "avd", d.Id + ".avd");
    private string NativeDevicePath(Device d) => Path.Combine(NativeRoot, "数据", "avd", d.Id + ".avd");
    public string PreviewPath(Device d) => Path.Combine(DevicePath(d), "last-screen.png");
    private string LogPath(Device d) => Path.Combine(DataRoot, "logs", d.Id + ".log");

    private Dictionary<string,string> EnvironmentForTools() => new() {
        ["ANDROID_HOME"] = RuntimeRoot, ["ANDROID_SDK_ROOT"] = RuntimeRoot,
        ["ANDROID_AVD_HOME"] = Path.Combine(NativeRoot, "数据", "avd"),
        ["ANDROID_USER_HOME"] = Path.Combine(NativeRoot, "数据", "user"),
        ["ANDROID_EMULATOR_HOME"] = Path.Combine(NativeRoot, "数据", "user"),
        ["ANDROID_ADB_SERVER_PORT"] = AdbPort.ToString(),
        ["ADB_SERVER_SOCKET"] = $"tcp:127.0.0.1:{AdbPort}",
        ["TEMP"] = Path.Combine(NativeRoot, "数据", "tmp"),
        ["TMP"] = Path.Combine(NativeRoot, "数据", "tmp"),
        ["LOCALAPPDATA"] = Path.Combine(NativeRoot, "数据", "localappdata"),
        ["QT_LOGGING_RULES"] = "*.debug=false"
    };

    private void Save() { lock (sync) JsonDefaults.WriteAtomic(StorePath, devices); }
    private void SaveBuildProjects() { lock (sync) JsonDefaults.WriteAtomic(BuildProjectStorePath, buildProjects); }
    private BuildProjectSettings? GetBuildProject(string instanceId)
    {
        lock (sync) {
            var settings = buildProjects.GetValueOrDefault(instanceId);
            return settings == null ? null : settings with { PreferredAbi = Get(instanceId).PreferredAbi };
        }
    }
    public BuildProjectSettings? BuildProjectFor(string instanceId) => GetBuildProject(instanceId);
    private void Notify(Device d) { Save(); Changed?.Invoke(d); }
    private void Log(Device d, string message) { lock (sync) File.AppendAllText(LogPath(d), $"{DateTimeOffset.Now:O} {message}\n"); }
    private static int Number(JsonObject args, string key, int fallback) => args[key]?.GetValue<int>() ?? fallback;
    private static string Text(JsonObject args, string key, string fallback = "") => args[key]?.GetValue<string>() ?? fallback;

    public async Task<Device> CreateAsync(string name, int cores = 2, int memory = 2048, int width = 540, int height = 1200,
        string projectName = "", string purpose = "", bool requirePurpose = false)
    {
        ValidateConfig(cores, memory, width, height, 300);
        string project = ProjectIdentity.Normalize(projectName);
        await creationGate.WaitAsync();
        try {
            lock (sync) {
            RequireAcceptingOperations();
            if (project.Length > 0) {
                var existing = devices.Where(device => ProjectIdentity.Matches(device, project)).ToArray();
                if (existing.Length > 1) throw new AppFault("PROJECT_AMBIGUOUS", "项目归属重复，请在 AI 设置中指定唯一实例。");
                if (existing.Length == 1) return existing[0];
            }
            string use = ProjectIdentity.NormalizePurpose(purpose, requirePurpose);
            var d = new Device { Name = string.IsNullOrWhiteSpace(name) ? "安卓手机" : name.Trim(), Cores = cores,
                MemoryMb = memory, Width = width, Height = height, ProjectName = project, Purpose = use, ProjectIdentityVersion = 2, IdlePolicyVersion = 1 };
            for (int port = 5560; port <= 5584; port += 2)
                if (!List().Any(x => x.ConsolePort == port) && PortFree(port) && PortFree(port + 1)) { d.ConsolePort = port; break; }
            if (d.ConsolePort == 0) throw new AppFault("PORT_UNAVAILABLE", "没有空闲的安卓端口，请先删除不用的实例。");
            Directory.CreateDirectory(DevicePath(d));
            WriteAvd(d);
            devices.Add(d);
            Notify(d); return d;
            }
        } finally { creationGate.Release(); }
    }

    private async Task<object> SetAiProjectAsync(Device d, string projectName, string[]? aliases, string? preferredAbi, string purpose, bool ai)
    {
        string project = ProjectIdentity.Normalize(projectName);
        if (ai && project.Length == 0) throw new AppFault("PROJECT_REQUIRED", "请填写测试机归属项目。先查询已有实例，复用原测试机。");
        string use = ProjectIdentity.NormalizePurpose(purpose, required: ai);
        await d.Gate.WaitAsync();
        try {
            lock (sync) {
                RequireAcceptingOperations();
                if (ai && d.ManualControl) throw new AppFault("MANUAL_CONTROL", "用户已接管。");
                string abi = preferredAbi ?? d.PreferredAbi;
                RequirePreferredAbi(abi);
                string[] names = (aliases ?? d.ProjectAliases).Select(ProjectIdentity.Normalize).Where(x => x.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (names.Length > 10 || project.Length == 0 && names.Length > 0)
                    throw new AppFault("INVALID_PROJECT_NAME", "请先填写项目名称，别名最多 10 个。");
                foreach (string name in new[] { project }.Concat(names).Where(x => x.Length > 0))
                    if (devices.Any(other => other.Id != d.Id && ProjectIdentity.Matches(other, name)))
                        throw new AppFault("PROJECT_ALREADY_BOUND", "“" + name + "”已绑定其他实例。");
                d.ProjectName = project; d.ProjectAliases = names; d.PreferredAbi = abi; d.Purpose = use;
                Notify(d);
                return Status(d);
            }
        } finally { d.Gate.Release(); }
    }

    private static void RequirePreferredAbi(string abi)
    {
        if (abi is not ("auto" or "x86_64" or "arm64-v8a" or "x86" or "armeabi-v7a"))
            throw new AppFault("INVALID_BUILD_ABI", "请选择有效的测试架构。");
    }

    private static void ValidateConfig(int cores, int memory, int width, int height, int idle)
    {
        if (cores < 1 || cores > 8 || memory < 1536 || memory > 8192 || width < 320 || width > 2160 ||
            height < 480 || height > 3840 || width % 2 != 0 || height % 2 != 0 || idle < 0 || idle > 86400)
            throw new AppFault("INVALID_CONFIG", "CPU 支持 1～8 核，内存 1536～8192MB，分辨率须为偶数；空闲秒数支持 0～86400（0 为关闭）。");
    }

    private void WriteAvd(Device d)
    {
        File.WriteAllText(Path.Combine(DataRoot, "avd", d.Id + ".ini"), $"avd.ini.encoding=UTF-8\npath={NativeDevicePath(d)}\ntarget=android-35\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(DevicePath(d), "config.ini"), $"""
            avd.ini.encoding=UTF-8
            AvdId={d.Id}
            avd.ini.displayname={d.Id}
            abi.type=x86_64
            hw.cpu.arch=x86_64
            hw.cpu.ncore={d.Cores}
            hw.ramSize={d.MemoryMb}
            hw.lcd.width={d.Width}
            hw.lcd.height={d.Height}
            hw.lcd.density={d.ScreenDensity}
            hw.lcd.vsync=30
            hw.gpu.enabled=yes
            hw.gpu.mode=swiftshader
            hw.keyboard=yes
            hw.mainKeys=no
            hw.audioInput=yes
            hw.camera.back=none
            hw.camera.front=none
            hw.sensors.orientation=yes
            disk.dataPartition.size=16G
            image.sysdir.1={ImagePath}
            tag.id=google_apis
            tag.display=Google APIs
            target=android-35
            showDeviceFrame=no
            fastboot.forceColdBoot=no
            fastboot.forceFastBoot=yes
            PlayStore.enabled=false
            """ + "\n", new UTF8Encoding(false));
    }

    public async Task<CommandResult> AdbAsync(Device d, IEnumerable<string> args, int seconds = 60, CancellationToken ct = default)
    {
        var all = new List<string> { "-P", AdbPort.ToString(), "-s", $"127.0.0.1:{d.ConsolePort + 1}" };
        all.AddRange(args);
        var result = await ProcessRunner.RunAsync(AdbPath, all, EnvironmentForTools(), seconds, ct);
        if (result.ExitCode != 0) throw new AppFault("ADB_FAILED", (result.Error + " " + result.Output).Trim());
        return result;
    }

    private Process? OwnedProcess(Device d)
    {
        if (d.ProcessId == null) return null;
        Process? process = null;
        try {
            process = Process.GetProcessById(d.ProcessId.Value);
            if (process.HasExited || d.ProcessStartedAt == null || Math.Abs((process.StartTime.ToUniversalTime() - d.ProcessStartedAt.Value.UtcDateTime).TotalSeconds) > 1) return null;
            var path = process.MainModule?.FileName ?? "";
            if (!ProjectPaths.IsRuntimeProcess(path, Root)) return null;
            var owned = process; process = null;
            return owned;
        } catch { return null; }
        finally { process?.Dispose(); }
    }

    private bool HasOwnedProcess(Device d) { using var process = OwnedProcess(d); return process != null; }

    public long WorkingMemory(Device d)
    {
        using var p = OwnedProcess(d);
        return p?.WorkingSet64 ?? 0;
    }

    private (GrpcConnection connection, int pid) DiscoverConnection(Device d)
    {
        var discovery = Path.Combine(DataRoot, "localappdata", "Temp", "avd", "running");
        if (Directory.Exists(discovery)) foreach (var file in Directory.EnumerateFiles(discovery, "pid_*.ini")) {
            try {
                var values = File.ReadAllLines(file).Where(l => l.Contains('='))
                    .Select(l => l.Split('=', 2)).ToDictionary(x => x[0].Trim(), x => x[1].Trim());
                if (values.GetValueOrDefault("grpc.port") != d.GrpcPort.ToString() ||
                    values.GetValueOrDefault("avd.id") != d.Id ||
                    string.IsNullOrWhiteSpace(values.GetValueOrDefault("grpc.token"))) continue;
                int pid = int.Parse(Regex.Match(Path.GetFileName(file), @"pid_(\d+)").Groups[1].Value);
                using var process = Process.GetProcessById(pid);
                string processPath = process.MainModule?.FileName ?? string.Empty;
                if (process.HasExited || !ProjectPaths.IsRuntimeProcess(processPath, Root)) continue;
                return (new(d.GrpcPort, values["grpc.token"]), pid);
            } catch (IOException) { } catch (KeyNotFoundException) { }
            catch (ArgumentException) { } catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        throw new AppFault("GRPC_NOT_READY", "等待安卓控制接口就绪。");
    }

    private bool TryReattachRunningProcess(Device d)
    {
        GrpcConnection? connection = null;
        try {
            var discovered = DiscoverConnection(d);
            connection = discovered.connection;
            using var process = Process.GetProcessById(discovered.pid);
            d.Connection?.Dispose(); d.Connection = connection; connection = null;
            d.ProcessId = process.Id; d.ProcessStartedAt = process.StartTime.ToUniversalTime();
            d.State = DeviceState.Running; d.RecoveryRequired = false;
            d.Error = null;
            Log(d, $"AI_ANDROID_REATTACH pid={d.ProcessId}");
            d.LastActivity = DateTimeOffset.UtcNow;
            return true;
        } catch (Exception ex) {
            connection?.Dispose();
            d.Error = "检测到仍在运行的安卓进程，但控制接口尚未就绪：" + ex.Message;
            return false;
        }
    }

    private async Task RecordExitAsync(Device d, Process process, string role)
    {
        // Keep the process and its redirected readers alive until EOF; retain the actual exit code.
        using (process) {
            try {
                await process.WaitForExitAsync();
                Log(d, $"AI_ANDROID_EXIT role={role} pid={process.Id} code=0x{process.ExitCode:X8} state={d.State}");
            } catch (Exception ex) { Log(d, "进程退出记录：" + ex.Message); }
        }
    }

    private async Task CheckResponsiveAsync(Device d, CancellationToken ct = default)
    {
        if (d.Connection == null) throw new AppFault("GRPC_NOT_READY", "安卓控制接口尚未就绪。");
        await d.Connection.StatusAsync(ct, seconds: 3);
        await d.Connection.ScreenshotAsync(ct, seconds: 5);
        var response = await AdbAsync(d, ["shell", "echo", "ai-android-ready"], 5, ct);
        if (response.Output.Trim() != "ai-android-ready") throw new AppFault("ADB_NOT_READY", "安卓输入接口尚未就绪。");
        d.LastHealthCheck = DateTimeOffset.UtcNow; d.HealthFailures = 0;
    }

    private async Task StartLockedAsync(Device d, bool explicitResume = false, bool cold = false)
    {
        if (d.State == DeviceState.Running && HasOwnedProcess(d)) return;
        if (d.State == DeviceState.Running) {
            d.State = DeviceState.Error; d.RecoveryRequired = true;
            d.Error = "安卓进程意外退出，未自动恢复旧快照。请主动选择恢复已有快照或冷启动。";
            d.Connection?.Dispose(); d.Connection = null; Notify(d);
        }
        if (HasOwnedProcess(d)) {
            // Reconnecting a surviving process must not launch or roll back the guest.
            if (TryReattachRunningProcess(d)) {
                try { await CheckResponsiveAsync(d); d.Error = null; Notify(d); return; }
                catch (Exception ex) {
                    d.State = DeviceState.Error; d.RecoveryRequired = true;
                    d.Error = "安卓进程仍在运行，但控制接口无响应：" + ex.Message; Notify(d);
                }
            }
            throw new AppFault("INSTANCE_UNRESPONSIVE", "实例进程仍在运行但未就绪，请先处理当前故障；未重复启动或恢复旧快照。");
        }
        if (d.RecoveryRequired && !explicitResume) throw new AppFault("RECOVERY_REQUIRED", d.Error ?? "请在界面选择恢复或冷启动。");
        bool load = !cold && d.RestoreSnapshotOnStart && d.Snapshot != null;
        if (load && d.SnapshotFingerprint != Fingerprint) throw new AppFault("SNAPSHOT_INCOMPATIBLE", "运行时或路径已变化，无法安全恢复。请保留现场并主动选择冷启动。");
        if (load && !File.Exists(Path.Combine(DevicePath(d), "snapshots", d.Snapshot!, "snapshot.pb")))
            throw new AppFault("SNAPSHOT_MISSING", "冻结快照缺失；已保留用户数据，请主动选择冷启动。");
        await bootGate.WaitAsync();
        try {
            if (List().Count(x => x.Id != d.Id && HasOwnedProcess(x)) >= 3)
                throw new AppFault("CAPACITY_REACHED", "最多同时运行 3 个实例，请先冻结一个实例。");
            var portDeadline = DateTime.UtcNow.AddSeconds(10);
            while ((!PortFree(d.ConsolePort) || !PortFree(d.ConsolePort + 1)) && DateTime.UtcNow < portDeadline)
                await Task.Delay(150);
            if (!PortFree(d.ConsolePort) || !PortFree(d.ConsolePort + 1))
                throw new AppFault("PORT_IN_USE", "实例端口已被其他程序占用，请释放端口后重试。");
            // Persist the cold-boot decision before launching: a later crash must not roll disk data back to an older snapshot.
            if (!load) d.RestoreSnapshotOnStart = false;
            d.GrpcPort = FreePort();
            d.State = load ? DeviceState.Restoring : DeviceState.Starting; d.Error = null; Notify(d);
            // Host OpenGL snapshot restoration hangs in NVIDIA's driver on this machine.
            // Existing snapshots keep their renderer; disk boots establish new software-rendered sessions.
            string graphicsFile = Path.Combine(DevicePath(d), "snapshots", d.Snapshot ?? "", "ai-android-graphics.txt");
            if (load && File.Exists(graphicsFile)) d.SnapshotGraphicsMode = File.ReadAllText(graphicsFile).Trim();
            d.GraphicsMode = load ? d.SnapshotGraphicsMode : "swiftshader";
            if (d.GraphicsMode is not ("host" or "swiftshader")) throw new AppFault("INVALID_GRAPHICS", "快照图形模式无效，请保留现场并主动选择冷启动。");
            Log(d, $"AI_ANDROID_START mode={d.GraphicsMode} restore={load} snapshot={(load ? d.Snapshot : "none")}");
            var args = new List<string> { "-avd", d.Id, "-ports", $"{d.ConsolePort},{d.ConsolePort + 1}",
                "-grpc", d.GrpcPort.ToString(), "-grpc-use-token", "-no-window", "-no-snapshot-save",
                "-gpu", d.GraphicsMode, "-feature", "-Vulkan", "-no-boot-anim", "-no-metrics",
                "-memory", d.MemoryMb.ToString() };
            if (load) { args.Add("-snapshot"); args.Add(d.Snapshot!); args.Add("-force-snapshot-load"); } else args.Add("-no-snapshot-load");
            await ProcessRunner.RunAsync(AdbPath, ["-P", AdbPort.ToString(), "start-server"], EnvironmentForTools());
            var watch = Stopwatch.StartNew();
            var process = Process.Start(ProcessRunner.Info(Path.Combine(RuntimeRoot, "emulator", "emulator.exe"), args, EnvironmentForTools()))!;
            process.OutputDataReceived += (_, e) => { if (e.Data != null) Log(d, e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) Log(d, e.Data); };
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            d.ProcessId = process.Id; d.ProcessStartedAt = process.StartTime.ToUniversalTime(); Save();
            int launcherPid = process.Id;
            _ = RecordExitAsync(d, process, "launcher");
            Exception? last = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
            while (!timeout.IsCancellationRequested) {
                try {
                    if (d.Connection == null) {
                        var discovered = DiscoverConnection(d); d.Connection = discovered.connection;
                        var actual = Process.GetProcessById(discovered.pid);
                        d.ProcessId = actual.Id; d.ProcessStartedAt = actual.StartTime.ToUniversalTime(); Save();
                        _ = RecordExitAsync(d, actual, "qemu");
                    }
                    await d.Connection.StatusAsync(timeout.Token);
                    await ProcessRunner.RunAsync(AdbPath, ["-P", AdbPort.ToString(), "connect", $"127.0.0.1:{d.ConsolePort + 1}"], EnvironmentForTools(), 10, timeout.Token);
                    var boot = await AdbAsync(d, ["shell", "getprop", "sys.boot_completed"], 10, timeout.Token);
                    if (boot.Output.Trim() == "1") {
                        // boot_completed may precede user unlock and the emulated shared-storage mount.
                        var storage = await AdbAsync(d, ["shell", "test -d /sdcard/Android && getprop sys.user.0.ce_available"], 10, timeout.Token);
                        if (storage.Output.Trim() == "true") break;
                    }
                } catch (Exception ex) { last = ex; }
                bool launcherExited;
                try { using var launcher = Process.GetProcessById(launcherPid); launcherExited = launcher.HasExited; }
                catch (ArgumentException) { launcherExited = true; }
                if (launcherExited && !HasOwnedProcess(d)) throw new AppFault("BOOT_FAILED", "安卓启动失败，请查看实例日志：" + LogPath(d));
                try { await Task.Delay(400, timeout.Token); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { break; }
            }
            if (timeout.IsCancellationRequested) throw new AppFault("BOOT_TIMEOUT", "安卓启动超时：" + last?.Message);
            if (load) {
                // The emulator may silently cold-boot when a snapshot is invalid. Never advertise that as a restore.
                string identityFile = Path.Combine(DevicePath(d), "snapshots", d.Snapshot!, "ai-android-boot-id.txt");
                if (File.Exists(identityFile)) {
                    var actualBoot = await AdbAsync(d, ["shell", "cat", "/proc/sys/kernel/random/boot_id"]);
                    if (actualBoot.Output.Trim() != File.ReadAllText(identityFile).Trim())
                        throw new AppFault("SNAPSHOT_RESTORE_FAILED", "恢复后的运行标识与原现场不一致。原快照已保留，请主动选择冷启动。");
                }
                var tail = File.ReadAllText(LogPath(d));
                var segment = tail[(tail.LastIndexOf("AI_ANDROID_START", StringComparison.Ordinal) is var marker && marker >= 0 ? marker : 0)..];
                if (segment.Contains("Failed to load snapshot", StringComparison.OrdinalIgnoreCase) ||
                    segment.Contains("Failed to load state", StringComparison.OrdinalIgnoreCase))
                    throw new AppFault("SNAPSHOT_RESTORE_FAILED", "引擎未能恢复快照，请保留原快照并主动选择冷启动。");
            }
            // getStatus and the first cached screenshot can succeed before lazy GL restore stalls.
            // Exercise live display + ADB twice before publishing Running.
            await CheckResponsiveAsync(d);
            await Task.Delay(1000);
            await CheckResponsiveAsync(d);
            d.LastResumeSeconds = watch.Elapsed.TotalSeconds;
            d.State = DeviceState.Running; d.RecoveryRequired = false; d.LastActivity = DateTimeOffset.UtcNow;
            Notify(d);
        } catch (Exception ex) {
            d.State = DeviceState.Error; d.Error = ex.Message; d.RecoveryRequired = true; Notify(d); throw;
        } finally { bootGate.Release(); }
    }

    private void RequireAcceptingOperations()
    {
        if (exitRequested) throw new AppFault("EXIT_IN_PROGRESS", "正在保存并退出，请稍后再操作。");
    }

    public void PrepareExit()
    {
        lock (sync) {
            if (devices.Any(d => d.IsBuilding)) throw new AppFault("BUILD_IN_PROGRESS", "构建更新尚未完成，请完成后退出。");
            exitRequested = true;
        }
    }

    public void CancelExit() => exitRequested = false;

    private void RequireControl(Device d, bool ai)
    {
        RequireAcceptingOperations();
        if (ai && d.ManualControl) throw new AppFault("MANUAL_CONTROL", "用户已接管此实例，AI 操作暂时暂停。");
    }

    public async Task ResumeAsync(Device d, bool cold = false, bool ai = false)
    {
        await d.Gate.WaitAsync();
        try {
            RequireControl(d, ai);
            if (cold && HasOwnedProcess(d)) {
                if (d.State == DeviceState.Running) throw new AppFault("INSTANCE_RUNNING", "请先冻结正在运行的实例，再选择冷启动。");
                await ConsoleAsync(d, "kill");
                var deadline = DateTime.UtcNow.AddSeconds(25);
                while (HasOwnedProcess(d) && DateTime.UtcNow < deadline) await Task.Delay(100);
                if (HasOwnedProcess(d)) throw new AppFault("EXIT_FAILED", "故障实例尚未退出，请查看日志后重试。");
                d.Connection?.Dispose(); d.Connection = null; d.ProcessId = null; d.ProcessStartedAt = null;
            }
            await StartLockedAsync(d, true, cold);
        }
        finally { d.Gate.Release(); }
    }

    public async Task FreezeAsync(Device d, bool ai = false, bool forExit = false)
    {
        await d.Gate.WaitAsync();
        try { if (!forExit) RequireControl(d, ai); await FreezeLockedAsync(d); } finally { d.Gate.Release(); }
    }

    public async Task StopAsync(Device d, bool restart = false, bool ai = false)
    {
        await d.Gate.WaitAsync();
        try {
            RequireControl(d, ai);
            await StopLockedAsync(d);
            if (restart) await StartLockedAsync(d, explicitResume: true, cold: true);
        } finally { d.Gate.Release(); }
    }

    private async Task StopLockedAsync(Device d)
    {
        if (d.State == DeviceState.Stopped && !HasOwnedProcess(d)) return;
        // A frozen guest must first resume so Android can flush its filesystem and shut down normally.
        if (d.State == DeviceState.Frozen) await StartLockedAsync(d, explicitResume: true);
        if (!HasOwnedProcess(d)) throw new AppFault("NOT_RUNNING", "实例没有可正常关机的安卓进程，请先处理恢复错误：" + d.Error);
        if (d.State != DeviceState.Running && d.State != DeviceState.Error)
            throw new AppFault("INSTANCE_BUSY", "实例当前不可停止，请等待正在执行的操作完成。");
        d.State = DeviceState.Stopping; d.RestoreSnapshotOnStart = false;
        d.PendingSnapshot = null; d.KeepAwakeUntil = null; d.Error = null; Notify(d);
        try {
            // Android's power service performs an orderly app/filesystem shutdown, rather than killing QEMU.
            try { await AdbAsync(d, ["shell", "reboot", "-p"], 15); }
            catch (Exception ex) { Log(d, "正常关机请求（连接可能随关机关闭）：" + ex.Message); }
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (HasOwnedProcess(d) && DateTime.UtcNow < deadline) await Task.Delay(150);
            if (HasOwnedProcess(d)) throw new AppFault("SHUTDOWN_TIMEOUT", "安卓未在规定时间内正常退出，未强制结束进程。请查看日志后重试停止。");
            d.Connection?.Dispose(); d.Connection = null; d.ProcessId = null; d.ProcessStartedAt = null;
            d.State = DeviceState.Stopped; d.RecoveryRequired = false; d.LastActivity = DateTimeOffset.UtcNow;
            Notify(d);
        } catch (Exception ex) {
            d.State = DeviceState.Error; d.RecoveryRequired = true; d.Error = "停止失败：" + ex.Message;
            Notify(d); throw;
        }
    }

    private async Task FreezeLockedAsync(Device d)
    {
        if (d.State is DeviceState.Frozen or DeviceState.Stopped) return;
        if (d.State != DeviceState.Running || d.Connection == null) throw new AppFault("NOT_RUNNING", "实例当前不可冻结：" + d.Error);
        var drive = new DriveInfo(Path.GetPathRoot(DataRoot)!);
        SnapshotSafety.RequireSpace(drive.AvailableFreeSpace, d.MemoryMb);
        string next = "freeze_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool paused = false;
        try {
            d.State = DeviceState.Freezing; d.Error = null; Notify(d);
            try { File.WriteAllBytes(PreviewPath(d), await d.Connection.ScreenshotAsync()); } catch (Exception ex) { Log(d, "预览保存：" + ex.Message); }
            d.MemoryBeforeFreeze = WorkingMemory(d);
            string bootIdentity = (await AdbAsync(d, ["shell", "cat", "/proc/sys/kernel/random/boot_id"])).Output.Trim();
            await d.Connection.SaveAsync(next);
            SnapshotSafety.RequireComplete(Path.Combine(DevicePath(d), "snapshots", next));
            File.WriteAllText(Path.Combine(DevicePath(d), "snapshots", next, "ai-android-boot-id.txt"), bootIdentity);
            // Persist the renderer together with the pending transaction, including crash recovery.
            File.WriteAllText(Path.Combine(DevicePath(d), "snapshots", next, "ai-android-graphics.txt"), d.GraphicsMode);
            d.PendingSnapshot = next; Save();
            // Let the engine release qcow2 snapshot references as well as RAM files.
            foreach (var directory in Directory.EnumerateDirectories(Path.Combine(DevicePath(d), "snapshots"), "freeze_*").ToArray()) {
                var name = Path.GetFileName(directory);
                if (name == d.Snapshot || name == next) continue;
                try { await d.Connection.DeleteAsync(name); } catch (Exception ex) { Log(d, "旧快照清理：" + ex.Message); }
            }
            await d.Connection.PauseAsync(true); paused = true;
            await ConsoleAsync(d, "kill");
            var deadline = DateTime.UtcNow.AddSeconds(25);
            while (HasOwnedProcess(d) && DateTime.UtcNow < deadline) await Task.Delay(100);
            if (HasOwnedProcess(d)) throw new AppFault("EXIT_FAILED", "现场已保存，但虚拟机未退出，尚未释放内存。");
            d.PreviousSnapshot = d.Snapshot; d.Snapshot = next; d.SnapshotFingerprint = Fingerprint;
            d.SnapshotGraphicsMode = d.GraphicsMode;
            d.PendingSnapshot = null;
            d.RestoreSnapshotOnStart = true;
            d.Connection.Dispose(); d.Connection = null; d.ProcessId = null; d.ProcessStartedAt = null;
            d.State = DeviceState.Frozen; d.RecoveryRequired = false; d.Error = null; Notify(d);
            try {
                foreach (var directory in Directory.EnumerateDirectories(Path.Combine(DevicePath(d), "snapshots"), "freeze_*")) {
                    var name = Path.GetFileName(directory);
                    if (name != d.Snapshot && name != d.PreviousSnapshot)
                        try { SafeDeleteDirectory(directory, DevicePath(d)); } catch (Exception ex) { Log(d, "旧快照目录清理：" + ex.Message); }
                }
            } catch (Exception ex) { Log(d, "旧快照目录枚举：" + ex.Message); }
        } catch (Exception ex) {
            if (paused && HasOwnedProcess(d)) try { await d.Connection!.PauseAsync(false); } catch { }
            d.State = HasOwnedProcess(d) ? DeviceState.Running : DeviceState.Error;
            d.Error = "冻结失败：" + ex.Message; d.LastActivity = DateTimeOffset.UtcNow;
            if (d.State == DeviceState.Error) d.RecoveryRequired = true;
            Notify(d); throw;
        }
    }

    private async Task ConsoleAsync(Device d, string command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, d.ConsolePort, timeout.Token);
        using var stream = tcp.GetStream(); using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        async Task<string> ReadReply() {
            var b = new StringBuilder();
            while (true) {
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line == null) return b.ToString();
                b.AppendLine(line); if (line == "OK" || line.StartsWith("KO:")) return b.ToString();
            }
        }
        var greeting = await ReadReply();
        if (greeting.Contains("Authentication required")) {
            var match = Regex.Match(greeting, @"'([^']*auth_token)'", RegexOptions.IgnoreCase);
            string tokenFile = match.Success ? match.Groups[1].Value : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".emulator_console_auth_token");
            string token = File.ReadAllText(tokenFile).Trim();
            await writer.WriteLineAsync("auth " + token);
            if ((await ReadReply()).Contains("KO:")) throw new AppFault("CONSOLE_AUTH_FAILED", "安卓控制台认证失败。");
        }
        await writer.WriteLineAsync(command);
        var result = await ReadReply();
        if (result.Contains("KO:")) throw new AppFault("CONSOLE_FAILED", result);
    }

    public async Task<T> UseAsync<T>(Device d, bool ai, Func<Task<T>> operation)
    {
        await d.Gate.WaitAsync();
        try {
            RequireControl(d, ai);
            await StartLockedAsync(d);
            d.LastActivity = DateTimeOffset.UtcNow;
            return await operation();
        } finally { d.LastActivity = DateTimeOffset.UtcNow; d.Gate.Release(); }
    }

    public async Task KeyAsync(Device d, int key, bool ai = false) =>
        await UseAsync(d, ai, async () => await AdbAsync(d, ["shell", "input", "keyevent", key.ToString()]));

    public Task<string> ActAsync(Device d, JsonObject args, bool ai = false) =>
        UseAsync(d, ai, () => ActLockedAsync(d, args));

    public Task<string> ActFromScreenAsync(Device d, JsonObject input, int imageWidth, int imageHeight, int? imageRotation) =>
        UseAsync(d, false, async () => {
            var current = await AdbAsync(d, ["shell", "dumpsys", "input"], 5);
            var display = InputDisplay.Parse(current.Output);
            return await ActLockedAsync(d, TouchMapping.ToAndroid(input, display, imageWidth, imageHeight, imageRotation));
        });

    private async Task<string> ActLockedAsync(Device d, JsonObject args)
    {
            string kind = Text(args, "kind", "tap");
            if (kind == "text") {
                string text = Text(args, "text");
                if (text.Length > 100000) throw new AppFault("TEXT_TOO_LONG", "单次输入限 100000 个字符。");
                await d.Connection!.ClipboardAsync(text);
                await AdbAsync(d, ["shell", "input", "keyevent", "279"]);
            } else if (kind == "key") {
                await AdbAsync(d, ["shell", "input", "keyevent", Number(args, "keyCode", 4).ToString()]);
            } else if (kind == "rotate") {
                int rotation = Number(args, "rotation", 0);
                if (rotation < 0 || rotation > 3) throw new AppFault("INVALID_ROTATION", "旋转方向支持 0、1、2、3。");
                await d.Connection!.RotateAsync(rotation);
                await AdbAsync(d, ["shell", "settings", "put", "system", "accelerometer_rotation", "0"]);
                await AdbAsync(d, ["shell", "wm", "user-rotation", "lock", rotation.ToString()]);
            } else if (kind == "swipe") {
                var coordinates = new[] { Number(args, "x", d.Width / 2), Number(args, "y", d.Height * 3 / 4),
                    Number(args, "endX", d.Width / 2), Number(args, "endY", d.Height / 4) };
                if (coordinates.Any(n => n < 0 || n > 4096)) throw new AppFault("INVALID_COORDINATES", "坐标超出范围。");
                await AdbAsync(d, new[] { "shell", "input", "swipe" }.Concat(coordinates.Select(n => n.ToString())).Append(Math.Clamp(Number(args, "durationMs", 300), 50, 5000).ToString()));
            } else if (kind == "tap" || kind == "longPress") {
                int x = Number(args, "x", -1), y = Number(args, "y", -1);
                string selector = Text(args, "resourceId"), text = Text(args, "text"), desc = Text(args, "description");
                if (selector.Length + text.Length + desc.Length > 0) {
                    string xml = await TreeLockedAsync(d);
                    var nodes = XDocument.Parse(xml).Descendants("node").Where(n =>
                        (selector.Length == 0 || (string?)n.Attribute("resource-id") == selector) &&
                        (text.Length == 0 || (string?)n.Attribute("text") == text) &&
                        (desc.Length == 0 || (string?)n.Attribute("content-desc") == desc)).ToArray();
                    if (nodes.Length != 1) throw new AppFault("SELECTOR_AMBIGUOUS", $"控件匹配 {nodes.Length} 项，请提供更精确条件或使用坐标。");
                    var m = Regex.Match((string?)nodes[0].Attribute("bounds") ?? "", @"\[(\d+),(\d+)\]\[(\d+),(\d+)\]");
                    if (!m.Success) throw new AppFault("ELEMENT_NOT_VISIBLE", "控件没有可点击区域。");
                    x = (int.Parse(m.Groups[1].Value) + int.Parse(m.Groups[3].Value)) / 2;
                    y = (int.Parse(m.Groups[2].Value) + int.Parse(m.Groups[4].Value)) / 2;
                }
                if (x < 0 || y < 0 || x > 4096 || y > 4096) throw new AppFault("INVALID_COORDINATES", "请提供有效的点击坐标或控件条件。");
                await AdbAsync(d, kind == "tap" ? ["shell", "input", "tap", x.ToString(), y.ToString()] :
                    ["shell", "input", "swipe", x.ToString(), y.ToString(), x.ToString(), y.ToString(), "700"]);
            } else throw new AppFault("UNKNOWN_ACTION", "支持 tap、longPress、swipe、text、key、rotate。");
            return "操作完成";
    }

    private async Task<string> TreeLockedAsync(Device d)
    {
        await AdbAsync(d, ["shell", "uiautomator", "dump", "/sdcard/ai-android-window.xml"], 30);
        var result = await AdbAsync(d, ["shell", "cat", "/sdcard/ai-android-window.xml"]);
        int start = result.Output.IndexOf("<?xml", StringComparison.Ordinal);
        if (start < 0) throw new AppFault("TREE_UNAVAILABLE", "当前页面无法读取控件树，请使用截图和坐标操作。");
        return result.Output[start..].Trim();
    }

    private async Task<string> ForegroundLockedAsync(Device d)
    {
        var foreground = await AdbAsync(d, ["shell", "dumpsys", "activity", "activities"], 5);
        return string.Join('\n', foreground.Output.Split('\n').Where(l => l.Contains("ResumedActivity") || l.Contains("mFocusedApp")));
    }

    public async Task<JsonObject> ObserveAsync(Device d, bool ai = true, bool includeTree = false) => await UseAsync(d, ai, async () => {
        byte[] png = []; string? tree = null, treeError = null; string activity = "";
        bool stable = false;
        for (int attempt = 0; attempt < 2; attempt++) {
            string before = await ForegroundLockedAsync(d);
            tree = null; treeError = null;
            if (includeTree) try { tree = await TreeLockedAsync(d); } catch (Exception ex) { treeError = ex.Message; }
            png = await d.Connection!.ScreenshotAsync();
            activity = await ForegroundLockedAsync(d);
            if (stable = before == activity) break;
            if (attempt == 0) await Task.Delay(200);
        }
        return new JsonObject { ["instanceId"] = d.Id, ["imageBase64"] = Convert.ToBase64String(png), ["mimeType"] = "image/png",
            ["uiTree"] = tree, ["treeError"] = treeError, ["foregroundActivity"] = activity,
            ["includeTree"] = includeTree, ["observationStable"] = stable, ["capturedAt"] = DateTimeOffset.UtcNow,
            ["width"] = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)),
            ["height"] = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)),
            ["coordinateSpace"] = "current Android display pixels" };
    });

    public async Task<byte[]> ScreenshotAsync(Device d, bool live, bool ai = true)
    {
        if (!live) return File.Exists(PreviewPath(d)) ? await File.ReadAllBytesAsync(PreviewPath(d)) : [];
        return await UseAsync(d, ai, () => d.Connection!.ScreenshotAsync());
    }

    public async Task<Android.Emulation.Control.Image?> PreviewFrameAsync(Device d, CancellationToken ct)
    {
        var connection = d.Connection;
        if (d.State != DeviceState.Running || connection == null) return null;
        Interlocked.Increment(ref d.PreviewFrameRequests);
        return await connection.PreviewAsync(Math.Min(d.Width, 720), Math.Min(d.Height, 1600), ct);
    }

    public async Task<object> DispatchAsync(string action, JsonObject args, bool ai = true)
    {
        if (action == "list") return List().Select(Status).ToArray();
        if (action == "find_instance") return Status(FindProject(Text(args, "projectName")));
        if (action != "status") RequireAcceptingOperations();
        if (action == "create") {
            string project = Text(args, "projectName");
            if (ai && string.IsNullOrWhiteSpace(project))
                throw new AppFault("PROJECT_REQUIRED", "AI 新建实例必须指定项目名。先调用 find_instance 查找，禁止用新实例代替已有项目实例。");
            return Status(await CreateAsync(Text(args, "name", "安卓手机"), Number(args, "cores", 2),
                Number(args, "memoryMb", 2048), Number(args, "width", 540), Number(args, "height", 1200), project, Text(args, "purpose"), ai));
        }
        var d = Get(Text(args, "instanceId"));
        switch (action) {
            case "status": return Status(d);
            case "set_ai_project":
                return await SetAiProjectAsync(d, Text(args, "projectName"),
                    args["aliases"]?.Deserialize<string[]>(JsonDefaults.Options), args["preferredAbi"]?.GetValue<string>(),
                    Text(args, "purpose", ai ? "" : d.Purpose), ai);
            case "resume": await ResumeAsync(d, ai: ai); return Status(d);
            case "cold_boot": if (ai) throw new AppFault("MANUAL_ACTION_REQUIRED", "冷启动须从桌面界面主动确认。"); await ResumeAsync(d, true); return Status(d);
            case "freeze": await FreezeAsync(d, ai); return Status(d);
            case "stop": await StopAsync(d, ai: ai); return Status(d);
            case "restart": await StopAsync(d, restart: true, ai: ai); return Status(d);
            case "keep_awake":
                int seconds = Number(args, "seconds", 120);
                if (seconds < 0 || seconds > 86400) throw new AppFault("INVALID_LEASE", "保持运行时间支持 0～86400 秒，0 为释放。");
                if (ai && d.ManualControl) throw new AppFault("MANUAL_CONTROL", "用户已接管。");
                await d.Gate.WaitAsync(); try { d.KeepAwakeUntil = seconds == 0 ? null : DateTimeOffset.UtcNow.AddSeconds(seconds); Notify(d); } finally { d.Gate.Release(); }
                return Status(d);
            case "act": return await ActAsync(d, args, ai);
            case "observe": return await ObserveAsync(d, ai, args["includeTree"]?.GetValue<bool>() ?? false);
            case "screenshot": return new { mimeType = "image/png", imageBase64 = Convert.ToBase64String(await ScreenshotAsync(d, args["live"]?.GetValue<bool>() ?? true, ai)) };
            case "install_apk": return await UseAsync(d, ai, () => InstallApkLockedAsync(d, Text(args, "path")));
            case "set_build_project":
                if (ai) throw new AppFault("MANUAL_ACTION_REQUIRED", "请先在桌面界面选择源码项目目录和 Gradle assemble 任务。");
                return await SetBuildProjectAsync(d, Text(args, "projectDirectory"), Text(args, "task", "assembleDebug"), Text(args, "preferredAbi", d.PreferredAbi));
            case "build_install": return await BuildAndInstallAsync(d, ai);
            case "start_app": return await UseAsync(d, ai, async () => {
                string package = Text(args, "package");
                if (!Regex.IsMatch(package, @"^[A-Za-z][A-Za-z0-9_.]+$")) throw new AppFault("INVALID_PACKAGE", "安卓包名无效。");
                return (await AdbAsync(d, ["shell", "monkey", "-p", package, "-c", "android.intent.category.LAUNCHER", "1"])).Output;
            });
            case "logs": return await UseAsync(d, ai, async () => (await AdbAsync(d, ["logcat", "-d", "-t", Math.Clamp(Number(args, "lines", 200), 1, 3000).ToString()])).Output);
            case "push": case "pull": return await UseAsync(d, ai, async () => {
                string local = Path.GetFullPath(Text(args, "localPath"));
                string remote = Text(args, "remotePath");
                if (!remote.StartsWith("/sdcard/", StringComparison.Ordinal) || remote.Contains("..") || !Regex.IsMatch(remote, @"^/sdcard/[\p{L}\p{N} _./()\-]+$"))
                    throw new AppFault("INVALID_REMOTE_PATH", "文件传输仅支持 /sdcard/ 下不含特殊命令字符的路径。");
                if (action == "push" && !File.Exists(local)) throw new AppFault("FILE_MISSING", "本地文件不存在。");
                if (action == "pull" && File.Exists(local)) throw new AppFault("FILE_EXISTS", "目标文件已存在，请选择其他文件名。");
                // ADB's Windows file-creation path still mishandles some Unicode destinations.
                // Keep its local filename ASCII; .NET performs the final Unicode file copy.
                string staging = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiAndroid", "transfer", Guid.NewGuid().ToString("N"));
                if (!Directory.Exists(Path.GetDirectoryName(staging))) throw new AppFault("TRANSFER_PATH_MISSING", "文件中转映射缺失，请重新运行构建脚本。");
                try {
                    if (action == "push") File.Copy(local, staging);
                    var transfer = await AdbAsync(d, action == "push" ? ["push", staging, remote] : ["pull", remote, staging], 180);
                    if (action == "pull") File.Copy(staging, local, false);
                    return transfer.Output;
                } finally { if (File.Exists(staging)) File.Delete(staging); }
            });
            case "configure":
                await d.Gate.WaitAsync();
                try {
                    int cores = Number(args, "cores", d.Cores), memory = Number(args, "memoryMb", d.MemoryMb),
                        width = Number(args, "width", d.Width), height = Number(args, "height", d.Height), idle = Number(args, "idleSeconds", d.IdleSeconds);
                    ValidateConfig(cores, memory, width, height, idle);
                    bool hardware = cores != d.Cores || memory != d.MemoryMb || width != d.Width || height != d.Height;
                    if (hardware && (HasOwnedProcess(d) || d.State != DeviceState.Stopped || d.Snapshot != null && d.RestoreSnapshotOnStart))
                        throw new AppFault("HARDWARE_LOCKED", "请先正常停止实例再更改硬件；冻结现场不能直接更改配置。");
                    d.Name = Text(args, "name", d.Name).Trim(); d.IdleSeconds = idle;
                    d.Cores = cores; d.MemoryMb = memory; d.Width = width; d.Height = height;
                    if (hardware) { d.RestoreSnapshotOnStart = false; WriteAvd(d); }
                    Notify(d); return Status(d);
                } finally { d.Gate.Release(); }
            case "delete":
                if (ai) throw new AppFault("MANUAL_ACTION_REQUIRED", "删除实例须从桌面界面主动确认。");
                await d.Gate.WaitAsync();
                try {
                    if (HasOwnedProcess(d)) throw new AppFault("INSTANCE_RUNNING", "请先冻结实例再删除。");
                    SafeDeleteDirectory(DevicePath(d), Path.Combine(DataRoot, "avd"));
                    File.Delete(Path.Combine(DataRoot, "avd", d.Id + ".ini"));
                    lock (sync) buildProjects.Remove(d.Id);
                    SaveBuildProjects();
                    lock (sync) devices.Remove(d); Notify(d); return "实例已删除";
                } finally { d.Gate.Release(); }
            case "manual_control":
                if (ai) throw new AppFault("MANUAL_ACTION_REQUIRED", "仅桌面用户可切换接管。");
                await d.Gate.WaitAsync(); try { d.ManualControl = args["enabled"]?.GetValue<bool>() ?? true; Notify(d); return Status(d); } finally { d.Gate.Release(); }
            default: throw new AppFault("UNKNOWN_OPERATION", "未知操作：" + action);
        }
    }

    public object Status(Device d) => new { d.Id, d.Name, d.ProjectName, d.ProjectAliases, d.Purpose, d.PreferredAbi, d.State, d.StateLabel, d.Error, d.Cores, d.MemoryMb, d.Width, d.Height, d.ScreenDensity,
        d.IdleSeconds, d.LastActivity, d.KeepAwakeUntil, d.ManualControl, d.RecoveryRequired,
        d.Snapshot, d.PreviousSnapshot, d.RestoreSnapshotOnStart, d.GraphicsMode, d.SnapshotGraphicsMode, d.ProcessId,
        d.SupportedAbis, d.NativeBridge, d.AbiCheckedAt,
        workingSetBytes = WorkingMemory(d), d.MemoryBeforeFreeze, d.LastResumeSeconds,
        buildProjectConfigured = GetBuildProject(d.Id) != null, d.IsBuilding, d.PreviewFps, previewFrameRequests = Interlocked.Read(ref d.PreviewFrameRequests) };

    private async Task<string[]> ReadSupportedAbisLockedAsync(Device d)
    {
        var result = await AdbAsync(d, ["shell", "getprop", "ro.product.cpu.abilist"], 5);
        var abis = ApkAbi.ParseSupported(result.Output);
        var bridge = await AdbAsync(d, ["shell", "getprop", "ro.dalvik.vm.native.bridge"], 5);
        d.SupportedAbis = abis; d.NativeBridge = bridge.Output.Trim(); d.AbiCheckedAt = DateTimeOffset.UtcNow;
        Notify(d);
        return abis;
    }

    private async Task<string> InstallApkLockedAsync(Device d, string sourcePath, string[]? supportedAbis = null)
    {
        string path = Path.GetFullPath(sourcePath);
        if (!File.Exists(path) || Path.GetExtension(path).ToLowerInvariant() != ".apk") throw new AppFault("APK_MISSING", "请选择存在的 APK 文件。");
        var apkAbis = ApkAbi.Read(path);
        await StartLockedAsync(d);
        supportedAbis ??= await ReadSupportedAbisLockedAsync(d);
        ApkAbi.RequireCompatible(apkAbis, supportedAbis);
        if (d.PreferredAbi != "auto" && apkAbis.Length > 0 && !apkAbis.Contains(d.PreferredAbi, StringComparer.Ordinal))
            throw new AppFault("APK_ABI_MISMATCH", $"该实例固定使用 {d.PreferredAbi}，所选 APK 为 {ApkAbi.Describe(apkAbis)}。");
        var result = await AdbAsync(d, ["install", "-r", path], 180);
        if (!result.Output.Contains("Success", StringComparison.OrdinalIgnoreCase)) throw new AppFault("INSTALL_FAILED", result.Output + result.Error);
        return result.Output.Trim();
    }

    private async Task<object> SetBuildProjectAsync(Device d, string projectDirectory, string task, string preferredAbi)
    {
        BuildProjectSettings settings = GradleApkBuilder.Validate(projectDirectory, task, preferredAbi);
        await d.Gate.WaitAsync();
        try {
            lock (sync) buildProjects[d.Id] = settings;
            d.PreferredAbi = settings.PreferredAbi;
            SaveBuildProjects();
            Notify(d);
            return new { configured = true, task = settings.Task, preferredAbi = settings.PreferredAbi };
        } finally { d.Gate.Release(); }
    }

    private async Task<object> BuildAndInstallAsync(Device d, bool ai)
    {
        await d.Gate.WaitAsync();
        try {
            RequireControl(d, ai);
            var settings = GetBuildProject(d.Id)
                ?? throw new AppFault("BUILD_PROJECT_NOT_SET", "请先在桌面界面为该实例设置源码项目和 Gradle 任务。");
            if (d.RecoveryRequired && !HasOwnedProcess(d))
                throw new AppFault("RECOVERY_REQUIRED", d.Error ?? "该实例需要先处理恢复状态。");

            lock (sync) { RequireAcceptingOperations(); d.IsBuilding = true; }
            Notify(d);
            var buildGate = buildLocks.GetOrAdd(ProjectPaths.NormalizeRoot(settings.ProjectDirectory), _ => new SemaphoreSlim(1, 1));
            await buildGate.WaitAsync();
            try {
                string buildOutput;
                try {
                    buildSessions[ProjectPaths.NormalizeRoot(settings.ProjectDirectory)] = settings;
                    buildOutput = await GradleApkBuilder.BuildAsync(settings, shutdown.Token, GradleHome);
                } catch (Exception ex) {
                    WriteBuildLog(d, ex.Message);
                    throw;
                }

                string logPath = WriteBuildLog(d, buildOutput);
                await StartLockedAsync(d);
                string[] supportedAbis = await ReadSupportedAbisLockedAsync(d);
                BuildArtifact artifact = GradleApkBuilder.SelectApk(settings.ProjectDirectory, settings.Task, supportedAbis, buildOutput, settings.PreferredAbi);
                string packageName = await GradleApkBuilder.ReadPackageNameAsync(settings, artifact.ApkPath, shutdown.Token);
                string installOutput = await InstallApkLockedAsync(d, artifact.ApkPath, supportedAbis);
                var launched = await LaunchAndWaitLockedAsync(d, packageName);
                d.LastActivity = DateTimeOffset.UtcNow;
                Notify(d);
                return new { task = settings.Task, apkPath = artifact.ApkPath, abi = artifact.Abi,
                    preferredAbi = settings.PreferredAbi, supportedAbis, nativeBridge = d.NativeBridge, logPath, installOutput,
                    packageName, launchOutput = launched.Output, foregroundActivity = launched.Activity, ready = true };
            } finally { buildGate.Release(); }
        } finally {
            d.IsBuilding = false;
            d.LastActivity = DateTimeOffset.UtcNow;
            try { Notify(d); } finally { d.Gate.Release(); }
        }
    }

    private async Task<(string Output, string Activity)> LaunchAndWaitLockedAsync(Device d, string packageName)
    {
        var resolved = await AdbAsync(d, ["shell", "cmd", "package", "resolve-activity", "--brief", "-c", "android.intent.category.LAUNCHER", packageName], 10);
        string? component = resolved.Output.Split('\n').Select(x => x.Trim()).LastOrDefault(x =>
            Regex.IsMatch(x, "^" + Regex.Escape(packageName) + @"/[A-Za-z0-9_.$]+$"));
        if (component == null) throw new AppFault("APP_NOT_LAUNCHABLE", "安装完成，但该包没有可启动页面：" + packageName);
        var launched = await AdbAsync(d, ["shell", "am", "start", "-W", "-n", component], 30);
        if (launched.Output.Contains("Error:", StringComparison.OrdinalIgnoreCase) || launched.Error.Contains("Error", StringComparison.OrdinalIgnoreCase))
            throw new AppFault("APP_LAUNCH_FAILED", "安装完成，但应用启动失败：" + launched.Output + launched.Error);
        var timeout = Stopwatch.StartNew();
        string? previous = null;
        while (timeout.Elapsed < TimeSpan.FromSeconds(20)) {
            string activity = await ForegroundLockedAsync(d);
            if (Regex.IsMatch(activity, @"\s" + Regex.Escape(packageName) + "/")) {
                await d.Connection!.ScreenshotAsync(seconds: 5);
                if (previous == activity) return (launched.Output.Trim(), activity);
                previous = activity;
            } else previous = null;
            await Task.Delay(350, shutdown.Token);
        }
        throw new AppFault("APP_NOT_READY", "安装已完成，但应用页面尚未就绪。请先查询状态和实时截图，不要重复安装。");
    }

    public async Task StopBuildDaemonsAsync()
    {
        if (List().Any(d => d.IsBuilding)) throw new AppFault("BUILD_IN_PROGRESS", "构建更新尚未完成，请完成后退出。");
        foreach (var settings in buildSessions.Values)
            await GradleApkBuilder.StopDaemonsAsync(settings, GradleHome);
        buildSessions.Clear();
    }

    private string WriteBuildLog(Device d, string contents)
    {
        string path = Path.Combine(DataRoot, "user", "build-logs", d.Id + ".log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents, Encoding.UTF8);
        return path;
    }

    private async Task IdleLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try { while (await timer.WaitForNextTickAsync(ct)) foreach (var d in List()) {
            if (d.State == DeviceState.Running && !HasOwnedProcess(d) && await d.Gate.WaitAsync(0, ct)) {
                try {
                    d.State = DeviceState.Error; d.RecoveryRequired = true;
                    d.Error = "安卓进程意外退出，请主动选择恢复已有快照或冷启动。";
                    d.Connection?.Dispose(); d.Connection = null; Notify(d);
                } finally { d.Gate.Release(); }
            }
            if (d.State == DeviceState.Running && DateTimeOffset.UtcNow - d.LastHealthCheck >= TimeSpan.FromSeconds(30) &&
                await d.Gate.WaitAsync(0, ct)) {
                try {
                    if (d.State == DeviceState.Running) {
                        try { await CheckResponsiveAsync(d, ct); }
                        catch (Exception ex) when (!ct.IsCancellationRequested) {
                            d.LastHealthCheck = DateTimeOffset.UtcNow;
                            Log(d, $"AI_ANDROID_HEALTH_FAILURE pid={d.ProcessId} mode={d.GraphicsMode} error={ex.Message}");
                            if (++d.HealthFailures >= 2) {
                                d.State = DeviceState.Error; d.RecoveryRequired = true;
                                d.Error = "安卓进程仍在运行，但画面或 ADB 连续无响应。原数据与快照已保留，请处理故障后再启动。";
                                Notify(d);
                            }
                        }
                    }
                } finally { d.Gate.Release(); }
            }
            if (d.State != DeviceState.Running || d.IdleSeconds == 0 || d.KeepAwakeUntil > DateTimeOffset.UtcNow ||
                DateTimeOffset.UtcNow - d.LastActivity < TimeSpan.FromSeconds(d.IdleSeconds) || !await d.Gate.WaitAsync(0, ct)) continue;
            try {
                if (d.State == DeviceState.Running && d.KeepAwakeUntil <= DateTimeOffset.UtcNow ||
                    d.State == DeviceState.Running && d.KeepAwakeUntil == null) await FreezeLockedAsync(d);
            } catch (Exception ex) { d.Error = ex.Message; Log(d, ex.ToString()); Notify(d); }
            finally { d.Gate.Release(); }
        } } catch (OperationCanceledException) { }
    }

    // Exclusive bind probes falsely reject a just-stopped emulator during TCP TIME_WAIT.
    private static bool PortFree(int port) => !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port);
    private static int FreePort() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
    private static void SafeDeleteDirectory(string target, string parent)
    {
        string resolved = Path.GetFullPath(target), boundary = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(boundary, StringComparison.OrdinalIgnoreCase) || resolved == Path.GetPathRoot(resolved))
            throw new AppFault("UNSAFE_PATH", "拒绝删除项目范围之外的目录。");
        if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
    }

    public void Dispose() { shutdown.Cancel(); foreach (var d in List()) d.Connection?.Dispose(); shutdown.Dispose(); }
}
