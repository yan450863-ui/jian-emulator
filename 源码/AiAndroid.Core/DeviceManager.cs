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

public sealed partial class DeviceManager : IDisposable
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
            if (!Regex.IsMatch(d.Id, d.OsVersion switch { Device.Android => "^android-[a-f0-9]{8}$", Device.Harmony => "^ohos-[a-f0-9]{8}$", _ => "(?!)" })) throw new AppFault("STORE_CORRUPT", "实例编号无效。");
            if (d.IdlePolicyVersion < 1) {
                if (d.IdleSeconds == 600) d.IdleSeconds = 300;
                d.IdlePolicyVersion = 1;
            }
            // Project identity belongs to persisted instance metadata, never to a machine-specific ID.
            d.ProjectIdentityVersion = 2;
            d.ManualControl = false;
            if (RecoverEngine(d)) continue;
            if (!HasOwnedProcess(d) && !PortsBusy(d)) RecoverPending(d);
            if (HasOwnedProcess(d)) {
                d.State = DeviceState.Running;
                if (!d.IsHarmony && !TryReattachRunningProcess(d)) {
                    Log(d, "安卓进程仍在运行，控制接口尚未连接。" + d.ConnectionError);
                    d.HealthFailures = 2;
                }
            } else {
                d.State = d.Snapshot != null && d.RestoreSnapshotOnStart ? DeviceState.Frozen : DeviceState.Stopped;
                d.ProcessId = null; d.ProcessStartedAt = null; d.Error = null; d.KeepAwakeUntil = null;
                if (PortsBusy(d)) { d.PortConflict = true; d.Error = PortConflict(d).Message; }
                d.Connection?.Dispose(); d.Connection = null;
            }
        }
        foreach (var d in devices) {
            d.EngineMemoryMb = ReadEngineMemory(d);
            if (d.State == DeviceState.Frozen && d.Snapshot != null && d.SnapshotExitCode == null)
                d.SnapshotExitCode = ReadFreezeExit(LogPath(d), d.Snapshot);
        }
        EnsureDefaults();
        Save();
        var token = shutdown.Token;
        idleLoop = Task.WhenAll(Task.Run(() => IdleLoopAsync(token)), Task.Run(() => SampleResourcesAsync(token)));
    }

    private string ImagePath => Path.Combine(RuntimeRoot, "system-images", "android-35", "google_apis", "x86_64");
    public Device[] List() { lock (sync) return devices.ToArray(); }
    public Device Get(string id) => List().FirstOrDefault(d => d.Id == id)
        ?? throw new AppFault("INSTANCE_NOT_FOUND", "找不到指定实例。请先按项目名调用 find_instance 或 list_instances，不要另建实例代替。");
    public string DevicePath(Device d) => d.IsHarmony ? Path.Combine(DataRoot, "openharmony", d.Id) : Path.Combine(DataRoot, "avd", d.Id + ".avd");
    private string NativeDevicePath(Device d) => Path.Combine(NativeRoot, "数据", "avd", d.Id + ".avd");
    public string PreviewPath(Device d) => Path.Combine(DevicePath(d), "last-screen.png");
    private string LogPath(Device d) => Path.Combine(DataRoot, "logs", d.Id + ".log");
    private string TransferRoot => Path.Combine(DataRoot, "transfer");

    private Dictionary<string,string> EnvironmentForTools() => new() {
        ["ANDROID_HOME"] = RuntimeRoot, ["ANDROID_SDK_ROOT"] = RuntimeRoot,
        ["ANDROID_AVD_HOME"] = Path.Combine(NativeRoot, "数据", "avd"),
        ["ANDROID_USER_HOME"] = Path.Combine(NativeRoot, "数据", "user"),
        ["ANDROID_EMULATOR_HOME"] = Path.Combine(NativeRoot, "数据", "user"),
        ["ANDROID_EMULATOR_WAIT_TIME_BEFORE_KILL"] = "25",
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

    public async Task<Device> CreateAsync(string name, int cores = 2, int memory = 2048, int width = 1220, int height = 2712,
        string projectName = "", string purpose = "", bool requirePurpose = false, int densityDpi = 520, string? osVersion = null,
        string? renderer = null, int? frameLimit = null, bool backgroundSaver = false)
    {
        if (osVersion is not (null or Device.Android or Device.Harmony)) throw new AppFault("UNKNOWN_VERSION", "请选择 Android 15 或 OpenHarmony 7.0。");
        ValidateConfig(cores, memory, width, height, 300, densityDpi);
        string project = ProjectIdentity.Normalize(projectName);
        await creationGate.WaitAsync();
        try {
            lock (sync) {
            RequireAcceptingOperations();
            if (project.Length > 0) {
                var group = ProjectDevices(project);
                if (SelectVersion(group, osVersion) is { } existing) return existing;
                if (group.Length > 0) project = group[0].ProjectName;
            }
            string use = ProjectIdentity.NormalizePurpose(purpose, requirePurpose);
            var d = new Device { Name = string.IsNullOrWhiteSpace(name) ? "安卓手机" : name.Trim(), Cores = cores,
                MemoryMb = memory, Width = width, Height = height, DensityDpi = densityDpi,
                ProjectName = project, Purpose = use, ProjectIdentityVersion = 2, IdlePolicyVersion = 1 };
            d.OsVersion = osVersion ?? Device.Android;
            d.Renderer = renderer ?? d.Renderer; d.FrameLimit = frameLimit ?? d.FrameLimit;
            d.BackgroundSaver = backgroundSaver;
            PreviewPolicy.Validate(d.IsHarmony, d.Renderer, d.FrameLimit);
            if (d.IsHarmony) {
                RequireHarmonyRuntime();
                d.Id = "ohos-" + Guid.NewGuid().ToString("N")[..8];
                d.IdleSeconds = 0; d.PreferredAbi = "x86_64"; d.GraphicsMode = "virtio";
            }
            for (int port = d.IsHarmony ? 16560 : 5560; port <= (d.IsHarmony ? 16658 : 5584); port += 2)
                if (!List().Any(x => x.ConsolePort == port) && PortFree(port) && PortFree(port + 1)) { d.ConsolePort = port; break; }
            if (d.ConsolePort == 0) throw new AppFault("PORT_UNAVAILABLE", "没有空闲的实例端口，请先删除不用的实例。");
            Directory.CreateDirectory(DevicePath(d));
            if (!d.IsHarmony) WriteAvd(d);
            devices.Add(d); EnsureDefaults();
            Notify(d); return d;
            }
        } finally { creationGate.Release(); }
    }

    private async Task<object> SetAiProjectAsync(Device d, string projectName, string[]? aliases, string? preferredAbi, string purpose, bool ai, bool makeDefault)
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
                foreach (var other in devices.Where(x => x != d && x.ProjectName.Length != 0)) {
                    if (SameProject(other, project)) {
                        if (other.OsVersion == d.OsVersion) throw new AppFault("PROJECT_ALREADY_BOUND", $"此项目已绑定 {d.OsVersion} 实例。");
                        continue;
                    }
                    if (names.Prepend(project).Any(n => n.Length > 0 && ProjectIdentity.Matches(other, n)))
                        throw new AppFault("PROJECT_ALREADY_BOUND", "项目名或别名已被其他项目使用。");
                }
                if (!SameProject(d, project)) d.ProjectDefault = false;
                d.ProjectName = project; d.ProjectAliases = names; d.PreferredAbi = abi; d.Purpose = use;
                EnsureDefaults(makeDefault ? d : null);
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

    private static void ValidateConfig(int cores, int memory, int width, int height, int idle, int densityDpi)
    {
        if (cores < 1 || cores > 8 || memory < 1536 || memory > 8192 || width < 320 || width > 2160 ||
            height < 480 || height > 3840 || width % 2 != 0 || height % 2 != 0 || idle < 0 || idle > 86400 || densityDpi < 120 || densityDpi > 960)
            throw new AppFault("INVALID_CONFIG", "CPU 支持 1～8 核，内存 1536～8192MB，分辨率须为偶数，DPI 支持 120～960；空闲秒数支持 0～86400（0 为关闭）。");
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
            hw.lcd.vsync={d.FrameLimit}
            hw.gpu.enabled=yes
            hw.gpu.mode={(d.Renderer == "swiftshader" ? "swiftshader" : "host")}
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
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(d.ActiveToken, ct);
        var result = await ProcessRunner.RunAsync(AdbPath, all, EnvironmentForTools(), seconds, linked.Token);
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
            if (d.IsHarmony ? !path.Equals(HarmonyQemu, StringComparison.OrdinalIgnoreCase) : !ProjectPaths.IsRuntimeProcess(path, Root)) return null;
            var owned = process; process = null;
            return owned;
        } catch { return null; }
        finally { process?.Dispose(); }
    }

    private bool HasOwnedProcess(Device d) { using var process = OwnedProcess(d); return process != null; }

    public long WorkingMemory(Device d)
    {
        using var p = OwnedProcess(d);
        try { return p?.WorkingSet64 ?? 0; }
        catch (InvalidOperationException) { return 0; }
    }

    private (GrpcConnection connection, int pid, DateTime started) DiscoverConnection(Device d) =>
        DiscoverConnection(d, Root, NativeRoot);

    internal static (GrpcConnection connection, int pid, DateTime started) DiscoverConnection(Device d, string root, string nativeRoot)
    {
        var discovery = Path.Combine(root, "数据", "localappdata", "Temp", "avd", "running");
        if (Directory.Exists(discovery)) foreach (var file in Directory.EnumerateFiles(discovery, "pid_*.ini")) {
            try {
                var values = File.ReadAllLines(file).Where(l => l.Contains('='))
                    .Select(l => l.Split('=', 2)).ToDictionary(x => x[0].Trim(), x => x[1].Trim());
                if (values.GetValueOrDefault("grpc.port") != d.GrpcPort.ToString() ||
                    values.GetValueOrDefault("avd.id") != d.Id ||
                    string.IsNullOrWhiteSpace(values.GetValueOrDefault("grpc.token"))) continue;
                if (!int.TryParse(Regex.Match(Path.GetFileName(file), @"^pid_(\d+)\.ini$").Groups[1].Value, out int pid)) continue;
                using var process = Process.GetProcessById(pid);
                string processPath = process.MainModule?.FileName ?? string.Empty;
                if (process.HasExited || !EngineOwnership.Matches(d, values, processPath, root, nativeRoot) ||
                    !ProjectPaths.IsRuntimeProcess(processPath, root) ||
                    !EngineOwnership.OwnsListeners(pid, d.ConsolePort, d.GrpcPort)) continue;
                var started = process.StartTime.ToUniversalTime();
                if (File.GetLastWriteTimeUtc(file) < started.AddSeconds(-1)) continue;
                return (new(d.GrpcPort, values["grpc.token"]), pid, started);
            } catch (IOException) { } catch (KeyNotFoundException) { } catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { } catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        throw new AppFault("GRPC_NOT_READY", "等待安卓控制接口就绪。");
    }

    private bool TryReattachRunningProcess(Device d, bool recovering = false)
    {
        GrpcConnection? connection = null;
        try {
            var discovered = DiscoverConnection(d);
            connection = discovered.connection;
            using var process = Process.GetProcessById(discovered.pid);
            if (process.HasExited || process.StartTime.ToUniversalTime() != discovered.started) return false;
            d.Connection?.Dispose(); d.Connection = connection; connection = null;
            d.ProcessId = process.Id; d.ProcessStartedAt = discovered.started; d.PortConflict = false;
            d.State = DeviceState.Running;
            d.Error = null;
            Log(d, $"AI_ANDROID_REATTACH pid={d.ProcessId}");
            return true;
        } catch (Exception ex) {
            if (recovering) return false;
            d.ConnectionError = "等待安卓控制接口：" + ex.Message;
            return false;
        } finally { connection?.Dispose(); }
    }

    private async Task RecordExitAsync(Device d, Process process, string role)
    {
        // Keep the process and its redirected readers alive until EOF; retain the actual exit code.
        using (process) {
            try {
                await process.WaitForExitAsync();
                if (role == "qemu" && d.PendingSnapshot != null && d.ProcessId == process.Id) d.PendingExitCode = process.ExitCode;
                Log(d, $"AI_ANDROID_EXIT role={role} pid={process.Id} code=0x{process.ExitCode:X8} state={d.State}");
            } catch (Exception ex) { Log(d, "进程退出记录：" + ex.Message); }
        }
    }

    private async Task CheckResponsiveAsync(Device d, CancellationToken ct = default)
    {
        if (d.Connection == null) throw new AppFault("GRPC_NOT_READY", "安卓控制接口尚未就绪。");
        await d.Connection.StatusAsync(ct, seconds: 3);
        await d.Connection.PreviewAsync(128, 284, ct);
        var response = await AdbAsync(d, ["shell", "echo", "ai-android-ready"], 5, ct);
        if (response.Output.Trim() != "ai-android-ready") throw new AppFault("ADB_NOT_READY", "安卓输入接口尚未就绪。");
        d.LastHealthCheck = DateTimeOffset.UtcNow; d.HealthFailures = 0;
    }

    private async Task ProbeAsync(Device d, bool reconnect)
    {
        var ct = d.ActiveToken;
        bool publish = d.ConnectionError != null || d.LastHealthCheck == default;
        try {
            if (d.IsHarmony) {
                if (reconnect) await ProcessRunner.RunAsync(Hdc, ["tconn", Target(d)], timeoutSeconds: 4, ct: ct);
                if ((await HdcAsync(d, ["shell", "echo jian-ready"], 4)).Trim() != "jian-ready")
                    throw new AppFault("HDC_NOT_READY", "HDC 未响应。");
            } else {
                if (d.Connection == null || reconnect) TryReattachRunningProcess(d);
                if (reconnect || d.LastHealthCheck == default) await ConnectAdbAsync(d, ct);
                await CheckResponsiveAsync(d, ct);
            }
            d.HealthFailures = 0; d.ConnectionError = null;
            if (d.RecoveredAt != null) {
                if (d.Notice == "已找回原虚拟机，正在检查连接。") d.Notice = "已重新连接原虚拟机，保留了运行现场。";
                d.RestoreSnapshotOnStart = false;
            }
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            d.HealthFailures++; publish = true;
            d.ConnectionError = d.OsVersion + " 连接中断，正在重试。" + ex.Message;
            Log(d, $"AI_ANDROID_HEALTH_FAILURE pid={d.ProcessId} error={ex.Message}");
            throw new AppFault("INSTANCE_UNRESPONSIVE", d.ConnectionError);
        } finally {
            if (!ct.IsCancellationRequested) d.LastHealthCheck = DateTimeOffset.UtcNow;
            if (publish) Changed?.Invoke(d);
        }
    }

    private void RequireAcceptingOperations()
    {
        if (exitRequested) throw new AppFault("EXIT_IN_PROGRESS", "管理器正在退出。");
    }

    public void PrepareExit()
    {
        lock (sync) {
            exitRequested = true;
        }
    }

    public void CancelExit() => exitRequested = false;

    private void RequireControl(Device d, bool ai)
    {
        RequireAcceptingOperations();
        if (ai && d.ManualControl) throw new AppFault("MANUAL_CONTROL", "用户已接管此实例，AI 操作暂时暂停。");
    }

    public async Task ResumeAsync(Device d, bool ai = false)
    {
        using var lease = await EnterAsync(d);
        RequireControl(d, ai);
        await Task.Run(() => StartLockedAsync(d), d.ActiveToken);
        d.LastActivity = DateTimeOffset.UtcNow;
    }

    public async Task FreezeAsync(Device d, bool ai = false)
    {
        RequireControl(d, ai);
        using var lease = await EnterExclusiveAsync(d);
        RequireControl(d, ai);
        if (d.IsHarmony) throw new AppFault("UNSUPPORTED", "OpenHarmony 暂不支持冻结，请关闭实例以保留磁盘数据。");
        try { await Task.Run(() => FreezeLockedAsync(d), d.ActiveToken); }
        catch (AppFault ex) when (ex.Code == "FREEZE_PENDING") { }
    }

    private async Task FreezeLockedAsync(Device d)
    {
        if (d.State is DeviceState.Frozen or DeviceState.Stopped) {
            if (RecoverEngine(d)) { Notify(d); await ProbeAsync(d, true); }
            else if (PortsBusy(d)) throw PortConflict(d);
            else return;
        }
        if (d.State != DeviceState.Running || d.Connection == null) throw new AppFault("NOT_RUNNING", "实例当前不可冻结：" + d.Error);
        if (d.PendingSnapshot != null) throw new AppFault("FREEZE_PENDING", "上次冻结正在等待退出。");
        string next = "freeze_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var watch = Stopwatch.StartNew();
        try {
            d.Error = null;
            Stage(d, "冻结 · 检查磁盘空间");
            SnapshotSafety.RequireSpace(new DriveInfo(Path.GetPathRoot(DataRoot)!).AvailableFreeSpace, Math.Max(d.MemoryMb, d.EngineMemoryMb ?? 0));
            Stage(d, "冻结 · 正在保存现场");
            try { File.WriteAllBytes(PreviewPath(d), await d.Connection.ScreenshotAsync(d.ActiveToken, 3)); } catch (Exception ex) { Log(d, "预览保存：" + ex.Message); }
            d.MemoryBeforeFreeze = WorkingMemory(d);
            string bootIdentity = (await AdbAsync(d, ["shell", "cat", "/proc/sys/kernel/random/boot_id"], 4)).Output.Trim();
            await d.Connection.SaveAsync(next, d.ActiveToken);
            Stage(d, "冻结 · 校验快照文件");
            File.WriteAllText(Path.Combine(SnapshotDirectory(d, next), "ai-android-runtime.txt"), Fingerprint);
            File.WriteAllText(Path.Combine(DevicePath(d), "snapshots", next, "ai-android-boot-id.txt"), bootIdentity);
            // Persist the renderer together with the pending transaction, including crash recovery.
            File.WriteAllText(Path.Combine(DevicePath(d), "snapshots", next, "ai-android-graphics.txt"), d.GraphicsMode);
            ValidateSavedSession(d, next);
            d.PendingExitCode = null; d.PendingSnapshot = next; Save();
            // Let the engine release qcow2 snapshot references as well as RAM files.
            var oldSnapshots = d.Resetting ? Array.Empty<string>() :
                Directory.GetDirectories(Path.Combine(DevicePath(d), "snapshots"), "freeze_*");
            foreach (var directory in oldSnapshots) {
                var name = Path.GetFileName(directory);
                if (name == d.Snapshot || name == d.PreviousSnapshot || name == next) continue;
                d.ActiveToken.ThrowIfCancellationRequested();
                try { await d.Connection.DeleteAsync(name, d.ActiveToken); } catch (Exception ex) { Log(d, "旧快照清理：" + ex.Message); }
            }
            d.ActiveToken.ThrowIfCancellationRequested();
            Stage(d, "冻结 · 等待虚拟机退出");
            await ReleaseVmAsync(d, freezing: true);
            CommitPending(d);
            d.Error = null; d.Notice = null; d.ConnectionError = null; Notify(d);
            Log(d, $"AI_ANDROID_FREEZE elapsedMs={watch.ElapsedMilliseconds}");
        } catch (Exception ex) {
            if (HasOwnedProcess(d)) {
                if (ex is not AppFault { Code: "FREEZE_PENDING" }) d.PendingSnapshot = null;
                d.State = DeviceState.Running;
            } else {
                RecoverPending(d); ResetDisconnected(d);
            }
            d.Error = ex is AppFault { Code: "FREEZE_PENDING" } ? ex.Message : "冻结失败：" + ex.Message;
            d.LastActivity = DateTimeOffset.UtcNow;
            Notify(d); throw;
        } finally { Stage(d, null); }
    }

    public async Task<T> UseAsync<T>(Device d, bool ai, Func<Task<T>> operation)
    {
        using var lease = await EnterAsync(d);
        try {
            RequireControl(d, ai);
            await StartLockedAsync(d);
            d.LastActivity = DateTimeOffset.UtcNow;
            return await operation();
        } catch (Exception) when (d.ActiveToken.IsCancellationRequested) {
            throw new OperationCanceledException(d.ActiveToken);
        } finally { d.LastActivity = DateTimeOffset.UtcNow; }
    }

    public async Task KeyAsync(Device d, int key, bool ai = false) =>
        await ActAsync(d, new() { ["kind"] = "key", ["keyCode"] = key }, ai);

    public Task<string> ActAsync(Device d, JsonObject args, bool ai = false) =>
        UseAsync(d, ai, () => ActLockedAsync(d, args));

    public Task<string> ActFromScreenAsync(Device d, JsonObject input, int imageWidth, int imageHeight, int? imageRotation) =>
        UseAsync(d, false, async () => {
            if (d.IsHarmony) return await HarmonyInputAsync(d, input);
            var current = await AdbAsync(d, ["shell", "dumpsys", "input"], 5);
            var display = InputDisplay.Parse(current.Output);
            return await ActLockedAsync(d, TouchMapping.ToAndroid(input, display, imageWidth, imageHeight, imageRotation));
        });

    private async Task<string> ActLockedAsync(Device d, JsonObject args)
    {
            string kind = Text(args, "kind", "tap"), reference = Text(args, "elementRef");
            if (reference != "" && kind is not ("tap" or "longPress"))
                throw new AppFault("INVALID_ACTION", "elementRef 仅支持点击和长按。");
            if (kind is "tap" or "longPress") {
                string text = Text(args, "text"), resourceId = Text(args, "resourceId"), description = Text(args, "description");
                if (reference.Length + text.Length + resourceId.Length + description.Length > 0) {
                    var node = ElementTree.Resolve(await ReadElementsAsync(d), reference, text, resourceId, description);
                    args = (JsonObject)args.DeepClone();
                    args["x"] = (node.Bounds[0] + node.Bounds[2]) / 2;
                    args["y"] = (node.Bounds[1] + node.Bounds[3]) / 2;
                }
            }
            if (d.IsHarmony) return await HarmonyInputAsync(d, args);
            if (kind == "text") {
                string text = Text(args, "text");
                if (text.Length > 100000) throw new AppFault("TEXT_TOO_LONG", "单次输入限 100000 个字符。");
                await d.Connection!.ClipboardAsync(text, d.ActiveToken);
                await AdbAsync(d, ["shell", "input", "keyevent", "279"]);
            } else if (kind == "key") {
                await AdbAsync(d, ["shell", "input", "keyevent", Number(args, "keyCode", 4).ToString()]);
            } else if (kind == "rotate") {
                int rotation = Number(args, "rotation", 0);
                if (rotation < 0 || rotation > 3) throw new AppFault("INVALID_ROTATION", "旋转方向支持 0、1、2、3。");
                await d.Connection!.RotateAsync(rotation, d.ActiveToken);
                await AdbAsync(d, ["shell", "settings", "put", "system", "accelerometer_rotation", "0"]);
                await AdbAsync(d, ["shell", "wm", "user-rotation", "lock", rotation.ToString()]);
            } else if (kind == "swipe") {
                var coordinates = new[] { Number(args, "x", d.Width / 2), Number(args, "y", d.Height * 3 / 4),
                    Number(args, "endX", d.Width / 2), Number(args, "endY", d.Height / 4) };
                if (coordinates.Any(n => n < 0 || n > 4096)) throw new AppFault("INVALID_COORDINATES", "坐标超出范围。");
                await AdbAsync(d, new[] { "shell", "input", "swipe" }.Concat(coordinates.Select(n => n.ToString())).Append(Math.Clamp(Number(args, "durationMs", 300), 50, 5000).ToString()));
            } else if (kind == "tap" || kind == "longPress") {
                int x = Number(args, "x", -1), y = Number(args, "y", -1);
                if (x < 0 || y < 0 || x > 4096 || y > 4096) throw new AppFault("INVALID_COORDINATES", "请提供有效的点击坐标或控件条件。");
                await AdbAsync(d, kind == "tap" ? ["shell", "input", "tap", x.ToString(), y.ToString()] :
                    ["shell", "input", "swipe", x.ToString(), y.ToString(), x.ToString(), y.ToString(), "700"]);
            } else throw new AppFault("UNKNOWN_ACTION", "支持 tap、longPress、swipe、text、key、rotate。");
            return "操作完成";
    }

    private async Task<string> TreeLockedAsync(Device d)
    {
        if (d.IsHarmony) return await HdcAsync(d, ["shell", "rm -f /data/local/tmp/jian.json && uitest dumpLayout -p /data/local/tmp/jian.json >/dev/null && cat /data/local/tmp/jian.json"]);
        await AdbAsync(d, ["shell", "rm -f /sdcard/ai-android-window.xml && uiautomator dump /sdcard/ai-android-window.xml"], 30);
        var result = await AdbAsync(d, ["shell", "cat", "/sdcard/ai-android-window.xml"]);
        int start = result.Output.IndexOf("<?xml", StringComparison.Ordinal);
        if (start < 0) throw new AppFault("TREE_UNAVAILABLE", "当前页面无法读取控件树，请使用截图和坐标操作。");
        return result.Output[start..].Trim();
    }

    private async Task<string> ForegroundLockedAsync(Device d)
    {
        if (d.IsHarmony) return await HdcAsync(d, ["shell", "aa dump -l"]);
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
            png = await CaptureLockedAsync(d);
            activity = await ForegroundLockedAsync(d);
            if (stable = before == activity) break;
            if (attempt == 0) await Task.Delay(200);
        }
        return new JsonObject { ["instanceId"] = d.Id, ["imageBase64"] = Convert.ToBase64String(png), ["mimeType"] = "image/png",
            ["uiTree"] = tree, ["treeError"] = treeError, ["foregroundActivity"] = activity,
            ["includeTree"] = includeTree, ["observationStable"] = stable, ["capturedAt"] = DateTimeOffset.UtcNow,
            ["width"] = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)),
            ["height"] = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)),
            ["coordinateSpace"] = d.IsHarmony ? "OpenHarmony display pixels" : "current Android display pixels" };
    });

    public async Task<byte[]> ScreenshotAsync(Device d, bool live, bool ai = true)
    {
        if (!live) return File.Exists(PreviewPath(d)) ? await File.ReadAllBytesAsync(PreviewPath(d)) : [];
        return await UseAsync(d, ai, () => CaptureLockedAsync(d));
    }

    public async Task<Android.Emulation.Control.Image?> PreviewFrameAsync(Device d, PreviewPlan plan, CancellationToken ct)
    {
        var connection = d.Connection;
        if (d.State != DeviceState.Running || connection == null) return null;
        Interlocked.Increment(ref d.PreviewFrameRequests);
        return await connection.PreviewAsync(plan.Width, plan.Height, ct);
    }

    public IAsyncEnumerable<Android.Emulation.Control.Image> StreamPreview(Device d, PreviewPlan plan, CancellationToken ct)
    {
        var connection = d.Connection ?? throw new AppFault("GRPC_NOT_READY", "画面连接尚未就绪。");
        Interlocked.Increment(ref d.PreviewFrameRequests);
        return connection.FramesAsync(plan.Width, plan.Height, ct);
    }

    public async Task<object> DispatchAsync(string action, JsonObject args, bool ai = true)
    {
        if (action == "list") return List().Select(Status).ToArray();
        if (action is "find_instance" or "find_version") return Status(FindProject(Text(args, "projectName"), args["osVersion"]?.GetValue<string>()));
        if (action != "status") RequireAcceptingOperations();
        if (action is "create" or "create_versioned" or "create_for_version" or "create_performance") {
            string project = Text(args, "projectName");
            if (ai && string.IsNullOrWhiteSpace(project))
                throw new AppFault("PROJECT_REQUIRED", "AI 新建实例必须指定项目名。先调用 find_instance 查找，禁止用新实例代替已有项目实例。");
            string? version = args["osVersion"]?.GetValue<string>();
            bool oh = version == Device.Harmony;
            var preset = PerformancePreset.Get(Text(args, "preset"));
            if (oh && preset != null) throw new AppFault("ANDROID_ONLY", "性能预设仅用于安卓。");
            return Status(await CreateAsync(Text(args, "name", oh ? "开源鸿蒙" : "安卓手机"), Number(args, "cores", preset?.Cores ?? 2),
                Number(args, "memoryMb", preset?.MemoryMb ?? 2048), Number(args, "width", preset?.Width ?? (oh ? 800 : 1220)),
                Number(args, "height", preset?.Height ?? (oh ? 500 : 2712)), project, Text(args, "purpose"), ai,
                Number(args, "densityDpi", preset?.Dpi ?? (oh ? 160 : 520)), version,
                args["renderer"]?.GetValue<string>() ?? preset?.Renderer, args["frameLimit"]?.GetValue<int>() ?? preset?.Fps,
                args["backgroundSaver"]?.GetValue<bool>() ?? false));
        }
        var d = Get(Text(args, "instanceId"));
        if (d.Resetting && action != "status") throw new AppFault("RESET_IN_PROGRESS", "实例正在重置或关机，请稍后查看状态。");
        if (d.IsHarmony && action == "check_install")
            return CheckHap(Text(args, "path"));
        if (d.IsHarmony && action is "install_apk" or "install_and_start" or "logs" or "start_app")
            return await UseAsync(d, ai, () => HarmonyToolAsync(d, action, args));
        if (d.IsHarmony && action is "push" or "pull")
            return await UseAsync(d, ai, () => HarmonyTransferAsync(d, action, args));
        if (d.IsHarmony && action is "build_install" or "set_build_project")
            throw new AppFault("ANDROID_ONLY", "此功能仅支持 Android，OpenHarmony 请使用 HAP 安装。");
        switch (action) {
            case "status": return Status(d);
            case "check_connection": await CheckConnectionAsync(d, ai); return Status(d);
            case "set_ai_project":
                return await SetAiProjectAsync(d, Text(args, "projectName"),
                    args["aliases"]?.Deserialize<string[]>(JsonDefaults.Options), args["preferredAbi"]?.GetValue<string>(),
                    Text(args, "purpose", ai ? "" : d.Purpose), ai, args["makeDefault"]?.GetValue<bool>() ?? false);
            case "stop": await StopAsync(d, ai); return Status(d);
            case "resume": case "start": await ResumeAsync(d, ai: ai); return Status(d);
            case "freeze": await FreezeAsync(d, ai); return Status(d);
            case "keep_awake":
                int seconds = Number(args, "seconds", 120);
                if (seconds < 0 || seconds > 86400) throw new AppFault("INVALID_LEASE", "保持运行时间支持 0～86400 秒，0 为释放。");
                if (ai && d.ManualControl) throw new AppFault("MANUAL_CONTROL", "用户已接管。");
                using (await EnterAsync(d)) {
                    RequireControl(d, ai);
                    d.KeepAwakeUntil = seconds == 0 ? null : DateTimeOffset.UtcNow.AddSeconds(seconds);
                    Notify(d);
                }
                return Status(d);
            case "elements": return await ElementsAsync(d, args, ai);
            case "act_element": case "act": return await ActAsync(d, args, ai);
            case "act_element_with_screenshot": case "act_with_screenshot": return await ActWithScreenshotAsync(d, args, ai);
            case "check_install": return await CheckInstallAsync(d, args["path"]?.GetValue<string>());
            case "observe": return await ObserveAsync(d, ai, args["includeTree"]?.GetValue<bool>() ?? false);
            case "screenshot": return new { mimeType = "image/png", imageBase64 = Convert.ToBase64String(await ScreenshotAsync(d, args["live"]?.GetValue<bool>() ?? true, ai)) };
            case "install_apk": case "install_and_start": case "build_install": return await RunInstallAsync(d, ai, action, args);
            case "set_build_project":
                if (ai) throw new AppFault("MANUAL_ACTION_REQUIRED", "请先在桌面界面选择源码项目目录和 Gradle assemble 任务。");
                return await SetBuildProjectAsync(d, Text(args, "projectDirectory"), Text(args, "task", "assembleDebug"), Text(args, "preferredAbi", d.PreferredAbi));

            case "start_app": return await UseAsync(d, ai, async () => {
                string package = Text(args, "package");
                if (!Regex.IsMatch(package, @"^[A-Za-z][A-Za-z0-9_.]+$")) throw new AppFault("INVALID_PACKAGE", "安卓包名无效。");
                return (await AdbAsync(d, ["shell", "monkey", "-p", package, "-c", "android.intent.category.LAUNCHER", "1"])).Output;
            });
            case "logs": return await UseAsync(d, ai, async () => (await AdbAsync(d, ["logcat", "-d", "-t", Math.Clamp(Number(args, "lines", 200), 1, 3000).ToString()])).Output);
            case "push": case "pull": return await UseAsync(d, ai, async () => {
                string local = Path.GetFullPath(Text(args, "localPath"));
                string remote = Text(args, "remotePath");
                if (remote.Length == 0 && action == "push")
                    remote = "/sdcard/Download/" + Path.GetFileName(local);
                if (!remote.StartsWith("/sdcard/", StringComparison.Ordinal) || remote.Contains("..") || !Regex.IsMatch(remote, @"^/sdcard/[\p{L}\p{N} _./()\-]+$"))
                    throw new AppFault("INVALID_REMOTE_PATH", "文件传输仅支持 /sdcard/ 下不含特殊命令字符的路径。");
                if (action == "push" && !File.Exists(local)) throw new AppFault("FILE_MISSING", "本地文件不存在。");
                if (action == "pull" && File.Exists(local)) throw new AppFault("FILE_EXISTS", "目标文件已存在，请选择其他文件名。");
                // ADB's Windows file-creation path still mishandles some Unicode destinations.
                // Keep its local filename ASCII; .NET performs the final Unicode file copy.
                Directory.CreateDirectory(TransferRoot);
                string staging = Path.Combine(TransferRoot, Guid.NewGuid().ToString("N"));
                try {
                    if (action == "push") File.Copy(local, staging);
                    var transfer = await AdbAsync(d, action == "push" ? ["push", staging, remote] : ["pull", remote, staging], 180);
                    if (action == "pull") File.Copy(staging, local, false);
                    return transfer.Output;
                } finally { if (File.Exists(staging)) File.Delete(staging); }
            });
            case "configure": case "configure_performance":
                await d.Gate.WaitAsync();
                try {
                    RequireControl(d, ai);
                    var preset = PerformancePreset.Get(Text(args, "preset"));
                    if (d.IsHarmony && preset != null) throw new AppFault("ANDROID_ONLY", "性能预设仅用于安卓。");
                    int cores = Number(args, "cores", preset?.Cores ?? d.Cores), memory = Number(args, "memoryMb", preset?.MemoryMb ?? d.MemoryMb),
                        width = Number(args, "width", preset?.Width ?? d.Width), height = Number(args, "height", preset?.Height ?? d.Height),
                        idle = Number(args, "idleSeconds", d.IdleSeconds), density = Number(args, "densityDpi", preset?.Dpi ?? d.ScreenDensity);
                    string renderer = Text(args, "renderer", preset?.Renderer ?? d.Renderer);
                    int fps = Number(args, "frameLimit", preset?.Fps ?? d.FrameLimit);
                    bool saver = args["backgroundSaver"]?.GetValue<bool>() ?? d.BackgroundSaver;
                    PreviewPolicy.Validate(d.IsHarmony, renderer, fps);
                    if (d.IsHarmony && (idle != 0 || density != d.ScreenDensity)) throw new AppFault("UNSUPPORTED", "OpenHarmony 暂不支持自动冻结或调整 DPI。");
                    ValidateConfig(cores, memory, width, height, idle, density);
                    bool hardware = renderer != d.Renderer || cores != d.Cores || memory != d.MemoryMb || width != d.Width || height != d.Height || density != d.ScreenDensity;
                    if (hardware) RequireOffline(d);
                    if (hardware && (HasOwnedProcess(d) || d.State != DeviceState.Stopped || d.Snapshot != null && d.RestoreSnapshotOnStart))
                        throw new AppFault("HARDWARE_LOCKED", "修改硬件前请先关闭实例。");
                    if (d.Renderer != renderer) d.AutoGpuFailed = false;
                    d.Renderer = renderer; d.FrameLimit = fps; d.BackgroundSaver = saver;
                    d.Name = Text(args, "name", d.Name).Trim(); d.IdleSeconds = idle;
                    d.Cores = cores; d.MemoryMb = memory; d.Width = width; d.Height = height; d.DensityDpi = density;
                    if (hardware) { d.RestoreSnapshotOnStart = false; if (!d.IsHarmony) WriteAvd(d); }
                    Notify(d); return Status(d);
                } finally { d.Gate.Release(); }
            case "delete":
                if (ai) throw new AppFault("MANUAL_ACTION_REQUIRED", "删除实例须从桌面界面主动确认。");
                await d.Gate.WaitAsync();
                try {
                    RequireOffline(d);
                    SafeDeleteDirectory(DevicePath(d), Path.Combine(DataRoot, d.IsHarmony ? "openharmony" : "avd"));
                    File.Delete(Path.Combine(DataRoot, "avd", d.Id + ".ini"));
                    lock (sync) buildProjects.Remove(d.Id);
                    SaveBuildProjects();
                    lock (sync) { devices.Remove(d); EnsureDefaults(); } Notify(d); return "实例已删除";
                } finally { d.Gate.Release(); }
            case "manual_control":
                if (ai) throw new AppFault("MANUAL_ACTION_REQUIRED", "仅桌面用户可切换接管。");
                await d.Gate.WaitAsync(); try { d.ManualControl = args["enabled"]?.GetValue<bool>() ?? true; Notify(d); return Status(d); } finally { d.Gate.Release(); }
            default: throw new AppFault("UNKNOWN_OPERATION", "未知操作：" + action);
        }
    }

    public object Status(Device d) => new { d.Id, d.Name, d.Platform, d.OsVersion, d.ProjectDefault, d.ProjectName, d.ProjectAliases, d.Purpose, d.PreferredAbi, d.State, d.StateLabel, d.Cores, d.MemoryMb, d.Width, d.Height, d.ScreenDensity,
        d.Booting, d.Stage, d.PendingSnapshot, d.PortConflict, d.RecoveredAt, d.ConsolePort, d.GrpcPort, d.ConnectionState, d.ConnectionError, d.LastHealthCheck, d.Notice, d.Error, d.IdleSeconds, d.LastActivity, d.KeepAwakeUntil, d.ManualControl,
        d.Snapshot, d.PreviousSnapshot, d.SnapshotExitCode, d.FreezeWarning, d.RestoreSnapshotOnStart, d.GraphicsMode, d.Renderer, d.FrameLimit, d.BackgroundSaver, d.AutoGpuFailed, d.PreviewMode, d.SnapshotGraphicsMode, d.ProcessId,
        d.SupportedAbis, d.NativeBridge, d.AbiCheckedAt,
        resources = d.Resources, workingSetBytes = WorkingMemory(d), d.EngineMemoryMb, d.AutoFreezeAt, d.MemoryBeforeFreeze, d.LastResumeSeconds,
        buildProjectConfigured = GetBuildProject(d.Id) != null, d.IsBuilding, d.LastInstall, d.PreviewFps, previewFrameRequests = Interlocked.Read(ref d.PreviewFrameRequests) };

    private async Task<string[]> ReadSupportedAbisLockedAsync(Device d)
    {
        var result = await AdbAsync(d, ["shell", "getprop", "ro.product.cpu.abilist"], 5);
        var abis = ApkAbi.ParseSupported(result.Output);
        var bridge = await AdbAsync(d, ["shell", "getprop", "ro.dalvik.vm.native.bridge"], 5);
        d.SupportedAbis = abis; d.NativeBridge = bridge.Output.Trim(); d.AbiCheckedAt = DateTimeOffset.UtcNow;
        Notify(d);
        return abis;
    }

    public async Task<object> ActWithScreenshotAsync(Device d, JsonObject args, bool ai = true) => await UseAsync(d, ai, async () => {
        string result = await ActLockedAsync(d, args);
        byte[] screenshot = await CaptureLockedAsync(d);
        return new { result, mimeType = "image/png", imageBase64 = Convert.ToBase64String(screenshot) };
    });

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

    private async Task<(string Output, string Activity)> LaunchAndWaitLockedAsync(Device d, string packageName, Action waiting)
    {
        var resolved = await AdbAsync(d, ["shell", "cmd", "package", "resolve-activity", "--brief", "-c", "android.intent.category.LAUNCHER", packageName], 10);
        string? component = resolved.Output.Split('\n').Select(x => x.Trim()).LastOrDefault(x =>
            Regex.IsMatch(x, "^" + Regex.Escape(packageName) + @"/[A-Za-z0-9_.$]+$"));
        if (component == null) throw new AppFault("APP_NOT_LAUNCHABLE", "安装完成，但该包没有可启动页面：" + packageName);
        var launched = await AdbAsync(d, ["shell", "am", "start", "-W", "-n", component], 30);
        if (launched.Output.Contains("Error:", StringComparison.OrdinalIgnoreCase) || launched.Error.Contains("Error", StringComparison.OrdinalIgnoreCase))
            throw new AppFault("APP_LAUNCH_FAILED", "安装完成，但应用启动失败：" + launched.Output + launched.Error);
        waiting();
        var timeout = Stopwatch.StartNew();
        string? previous = null;
        while (timeout.Elapsed < TimeSpan.FromSeconds(20)) {
            string activity = await ForegroundLockedAsync(d);
            if (Regex.IsMatch(activity, @"\s" + Regex.Escape(packageName) + "/")) {
                await d.Connection!.ScreenshotAsync(d.ActiveToken, 5);
                if (previous == activity) return (launched.Output.Trim(), activity);
                previous = activity;
            } else previous = null;
            await Task.Delay(350, d.ActiveToken);
        }
        throw new AppFault("APP_NOT_READY", "安装已完成，但应用页面尚未就绪。请先查询状态和实时截图，不要重复安装。");
    }

    public async Task StopBuildDaemonsAsync(CancellationToken ct = default)
    {
        if (List().Any(d => d.IsBuilding)) throw new AppFault("BUILD_IN_PROGRESS", "构建更新尚未完成，请完成后退出。");
        foreach (var settings in buildSessions.Values)
            await GradleApkBuilder.StopDaemonsAsync(settings, GradleHome, ct);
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
        try {
            while (await timer.WaitForNextTickAsync(ct)) {
                if (exitRequested) continue;
                foreach (var device in List()) {
                    if (device.State == DeviceState.Running || device.PortConflict || device.WatchEngineUntil > DateTimeOffset.UtcNow)
                        _ = MaintainAsync(device);
                }
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task MaintainAsync(Device d)
    {
        lock (d.QueueLock) {
            if (!d.Gate.Wait(0)) return;
            d.ActiveToken = d.Session.Token;
        }
        using var lease = new DeviceLease(d);
        try {
            if (exitRequested) return;
            if (d.State != DeviceState.Running) {
                if (RecoverEngine(d)) Notify(d);
                else {
                    if (d.PortConflict && !PortsBusy(d)) {
                        RecoverPending(d); ResetDisconnected(d);
                        d.PortConflict = false; d.Error = null; Notify(d);
                    }
                    return;
                }
            }
            if (!HasOwnedProcess(d) && !RecoverEngine(d)) {
                if (PortsBusy(d)) {
                    ResetDisconnected(d);
                    d.PortConflict = true; d.Error = PortConflict(d).Message;
                    Notify(d); return;
                }
                bool pending = d.PendingSnapshot != null;
                RecoverPending(d); ResetDisconnected(d);
                d.Error = pending && d.State == DeviceState.Frozen ? null : "实例已退出，可重新启动。";
                Notify(d); return;
            }
            if (d.PendingSnapshot != null) return;
            var now = DateTimeOffset.UtcNow;
            if (d.AutoFreezeAt <= now) {
                await FreezeLockedAsync(d); return;
            }
            if (now - d.LastHealthCheck < TimeSpan.FromSeconds(d.HealthFailures > 0 ? 6 : 20)) return;
            try { await ProbeAsync(d, d.HealthFailures > 0); }
            catch (AppFault ex) when (ex.Code == "INSTANCE_UNRESPONSIVE") { /* reported by ProbeAsync */ }
        } catch (Exception ex) {
            if (d.ActiveToken.IsCancellationRequested) return;
            d.Error = ex.Message; d.LastActivity = DateTimeOffset.UtcNow;
            Log(d, ex.ToString()); Notify(d);
        }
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
