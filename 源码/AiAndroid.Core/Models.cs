using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiAndroid.Core;

public enum DeviceState { Stopped, Starting, Running, Freezing, Frozen, Restoring, Error, Stopping }

public sealed class Device
{
    public string Id { get; set; } = "android-" + Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "安卓手机";
    public string ProjectName { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string[] ProjectAliases { get; set; } = [];
    public int ProjectIdentityVersion { get; set; }
    public string PreferredAbi { get; set; } = "auto";
    public int Cores { get; set; } = 2;
    public int MemoryMb { get; set; } = 2048;
    public int Width { get; set; } = 540;
    public int Height { get; set; } = 1200;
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
    public string? SnapshotFingerprint { get; set; }
    public string GraphicsMode { get; set; } = "host";
    public string SnapshotGraphicsMode { get; set; } = "host";
    public bool RestoreSnapshotOnStart { get; set; } = true;
    public string? Error { get; set; }
    public bool RecoveryRequired { get; set; }
    public bool ManualControl { get; set; }
    public DateTimeOffset LastActivity { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? KeepAwakeUntil { get; set; }
    public double? LastResumeSeconds { get; set; }
    public long? MemoryBeforeFreeze { get; set; }
    public string[]? SupportedAbis { get; set; }
    public string? NativeBridge { get; set; }
    public DateTimeOffset? AbiCheckedAt { get; set; }
    [JsonIgnore] public SemaphoreSlim Gate { get; } = new(1, 1);
    [JsonIgnore] internal GrpcConnection? Connection { get; set; }
    [JsonIgnore] internal DateTimeOffset LastHealthCheck { get; set; }
    [JsonIgnore] internal int HealthFailures { get; set; }
    [JsonIgnore] public bool IsBuilding { get; set; }
    [JsonIgnore] public int PreviewFps { get; set; }
    [JsonIgnore] public long PreviewFrameRequests;
    [JsonIgnore] public int ScreenDensity => Width >= 1080 ? 480 : Width >= 720 ? 320 : 240;
    [JsonIgnore] public bool IsBusy => IsBuilding || State is DeviceState.Starting or DeviceState.Restoring or DeviceState.Freezing or DeviceState.Stopping;
    [JsonIgnore] public string StateLabel => State switch {
        DeviceState.Stopped => "已停止", DeviceState.Starting => "正在启动", DeviceState.Running => "运行中",
        DeviceState.Freezing => "正在保存现场", DeviceState.Frozen => "已冻结 · 内存已释放",
        DeviceState.Restoring => "正在恢复", DeviceState.Stopping => "正在正常关机", _ => "需要处理" };
}

public sealed class AppFault(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Options));
        File.Move(temporary, path, true);
    }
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
