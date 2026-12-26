using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiAndroid.Core;

public enum DeviceState { Stopped, Running, Frozen }

public sealed class Device
{
    public const string Android = "Android 15", Harmony = "OpenHarmony 7.0";
    public string OsVersion { get; set; } = Android;
    [JsonIgnore] public bool IsHarmony => OsVersion == Harmony;
    public string Platform => IsHarmony ? "openharmony" : "android";
    public string Id { get; set; } = "android-" + Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "安卓手机";
    public string ProjectName { get; set; } = "";
    public bool ProjectDefault { get; set; }
    public string? Notice { get; set; }
    public string Purpose { get; set; } = "";
    public string[] ProjectAliases { get; set; } = [];
    public int ProjectIdentityVersion { get; set; }
    public string PreferredAbi { get; set; } = "auto";
    public int Cores { get; set; } = 2;
    public int MemoryMb { get; set; } = 2048;
    [JsonIgnore] public int? EngineMemoryMb { get; internal set; }
    [JsonIgnore] public DateTimeOffset? AutoFreezeAt {
        get {
            if (IsHarmony || IdleSeconds <= 0 || State != DeviceState.Running || IsBusy ||
                PendingSnapshot != null || HealthFailures != 0 || LastHealthCheck == default || PortConflict) return null;
            var idleAt = LastActivity.AddSeconds(IdleSeconds);
            return KeepAwakeUntil > idleAt ? KeepAwakeUntil : idleAt;
        }
    }
    public int Width { get; set; } = 1220;
    public int Height { get; set; } = 2712;
    public int? DensityDpi { get; set; }
    public int IdleSeconds { get; set; } = 300;
    public int IdlePolicyVersion { get; set; }
    public int ConsolePort { get; set; }
    public int GrpcPort { get; set; }
    public int? ProcessId { get; set; }
    public DateTimeOffset? ProcessStartedAt { get; set; }
    public DeviceState State { get; set; }
    public string? Snapshot { get; set; }
    public string? PreviousSnapshot { get; set; }
    public string? PendingSnapshot { get; set; }
    public int? SnapshotExitCode { get; set; }
    [JsonIgnore] internal int? PendingExitCode { get; set; }
    [JsonIgnore] public string? FreezeWarning => State == DeviceState.Frozen && SnapshotExitCode is int code && code != 0
        ? $"快照已保存，但引擎退出异常（0x{code:X8}）。恢复失败时可用“强制关机”改为从磁盘启动。" : null;
    public string? SnapshotFingerprint { get; set; }
    public string GraphicsMode { get; set; } = "swiftshader";
    private string? renderer;
    private int? frameLimit;
    public string Renderer { get => renderer ?? (IsHarmony ? "virtio" : "swiftshader"); set => renderer = value; }
    public int FrameLimit { get => frameLimit ?? (IsHarmony ? 2 : 30); set => frameLimit = value; }
    public bool BackgroundSaver { get; set; }
    public bool AutoGpuFailed { get; set; }
    [JsonIgnore] public string PreviewMode { get; set; } = "off";
    public string SnapshotGraphicsMode { get; set; } = "host";
    public bool RestoreSnapshotOnStart { get; set; } = true;
    public string? Error { get; set; }
    public bool ManualControl { get; set; }
    public DateTimeOffset LastActivity { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? KeepAwakeUntil { get; set; }
    public double? LastResumeSeconds { get; set; }
    public long? MemoryBeforeFreeze { get; set; }
    public string[]? SupportedAbis { get; set; }
    public string? NativeBridge { get; set; }
    public DateTimeOffset? AbiCheckedAt { get; set; }
    [JsonIgnore] public SemaphoreSlim Gate { get; } = new(1, 1);
    [JsonIgnore] internal object QueueLock { get; } = new();
    [JsonIgnore] internal CancellationTokenSource Session { get; set; } = new();
    [JsonIgnore] internal CancellationToken ActiveToken { get; set; }
    [JsonIgnore] internal Process? Launcher { get; set; }
    [JsonIgnore] public bool Booting { get; internal set; }
    [JsonIgnore] internal GrpcConnection? Connection { get; set; }
    [JsonIgnore] internal DateTimeOffset LastHealthCheck { get; set; }
    [JsonIgnore] internal int HealthFailures { get; set; }
    [JsonIgnore] public bool IsBuilding { get; set; }
    [JsonIgnore] internal volatile InstallProgress? LastInstall;
    [JsonIgnore] public int PreviewFps { get; set; }
    [JsonIgnore] public long PreviewFrameRequests;
    [JsonIgnore] public long RenderedFrames;
    [JsonIgnore] public volatile ResourceSample? Resources;
    [JsonIgnore] public int ScreenDensity => DensityDpi ?? (Width >= 1080 ? 480 : Width >= 720 ? 320 : 240);
    [JsonIgnore] public string? Stage { get; internal set; }
    [JsonIgnore] public string? ConnectionError { get; internal set; }
    [JsonIgnore] internal DateTimeOffset WatchEngineUntil { get; set; }
    [JsonIgnore] public bool PortConflict { get; internal set; }
    [JsonIgnore] public DateTimeOffset? RecoveredAt { get; internal set; }
    [JsonIgnore] public string ConnectionState => PortConflict ? "port_conflict" : Booting ? "checking" : State != DeviceState.Running ? "offline" :
        ConnectionError != null ? "disconnected" : LastHealthCheck == default ? "checking" : "connected";
    [JsonIgnore] public bool Resetting { get; internal set; }
    [JsonIgnore] public bool IsBusy => Resetting || IsBuilding || Booting || Stage != null;
    [JsonIgnore] public string StateLabel => Stage ?? (PortConflict ? "端口占用 · 待核对" : Booting ? "正在启动…" : ConnectionError != null && State == DeviceState.Running ? "连接异常" : State switch {
        DeviceState.Stopped => "已关闭", DeviceState.Running => "运行中", _ => "已冻结 · 内存已释放" });
}

public sealed class AppFault(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
    public InstallProgress? Install { get; init; }
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) {
        WriteIndented = true, Converters = { new DeviceStateJsonConverter(), new JsonStringEnumConverter() } };
    public static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Options));
        File.Move(temporary, path, true);
    }
}

public sealed class DeviceStateJsonConverter : JsonConverter<DeviceState>
{
    public override DeviceState Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        return value switch {
            "Running" or "Starting" or "Restoring" or "Stopping" or "Error" => DeviceState.Running,
            "Frozen" or "Freezing" => DeviceState.Frozen,
            _ => DeviceState.Stopped
        };
    }

    public override void Write(Utf8JsonWriter writer, DeviceState value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public static class ProjectPaths
{
    public static string NormalizeRoot(string root)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var directory = new DirectoryInfo(fullPath);
        var target = directory.ResolveLinkTarget(returnFinalTarget: true);
        if (target != null) fullPath = Path.GetFullPath(target.FullName);
        return Path.TrimEndingDirectorySeparator(fullPath).ToUpperInvariant();
    }

    public static bool IsRuntimeProcess(string processPath, string root)
    {
        string fullPath = Path.GetFullPath(processPath);
        string marker = $"{Path.DirectorySeparatorChar}运行时{Path.DirectorySeparatorChar}emulator{Path.DirectorySeparatorChar}";
        int markerIndex = fullPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0) return false;
        return string.Equals(NormalizeRoot(fullPath[..markerIndex]), NormalizeRoot(root), StringComparison.OrdinalIgnoreCase);
    }

    public static string FindRoot()
    {
        var configured = Environment.GetEnvironmentVariable("AI_ANDROID_ROOT");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "运行时", "emulator"))) return dir.FullName;
        throw new AppFault("RUNTIME_MISSING", "找不到项目运行时，请从项目根目录的启动入口运行。");
    }
}
