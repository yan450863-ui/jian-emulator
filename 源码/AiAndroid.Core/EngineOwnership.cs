using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace AiAndroid.Core;

// Never infer ownership from a port conflict, a stale pid file, or a process name alone.
internal static class EngineOwnership
{
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool ordered,
        int addressFamily, int tableClass, int reserved);

    // MIB_TCPTABLE_OWNER_PID, TCP_TABLE_OWNER_PID_LISTENER (IPv4).
    internal static bool OwnsListeners(int pid, int console, int? grpc)
    {
        if (pid <= 0 || console is <= 0 or >= 65535 || grpc is <= 0 or > 65535 ||
            grpc == console || grpc == console + 1 || !OperatingSystem.IsWindows()) return false;
        int size = 0;
        const int ipv4 = 2, listeners = 3, rowSize = 24;
        for (int attempt = 0; attempt < 3; attempt++) {
            int capacity = size;
            IntPtr buffer = capacity == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(capacity);
            try {
                uint result = GetExtendedTcpTable(buffer, ref size, false, ipv4, listeners, 0);
                if (result == 122) continue;
                if (result != 0 || capacity < 4) return false;
                int count = Marshal.ReadInt32(buffer);
                if (count < 0 || count > (capacity - 4) / rowSize) return false;
                int found = 0;
                for (int i = 0; i < count; i++) {
                    IntPtr row = buffer + 4 + i * rowSize;
                    if (Marshal.ReadInt32(row, 4) != 0x0100007f) continue; // 127.0.0.1
                    int port = BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(row, 8));
                    int bit = port == console ? 1 : port == console + 1 ? 2 : port == grpc ? 4 : 0;
                    if (bit == 0) continue;
                    if (Marshal.ReadInt32(row, 20) != pid) return false;
                    found |= bit;
                }
                return found == (grpc.HasValue ? 7 : 3);
            } finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
        }
        return false;
    }

    internal static bool Matches(Device d, Dictionary<string,string> values, string processPath,
        string root, string nativeRoot)
    {
        if (d.IsHarmony || values.GetValueOrDefault("avd.id") != d.Id ||
            values.GetValueOrDefault("port.serial") != d.ConsolePort.ToString() ||
            values.GetValueOrDefault("port.adb") != (d.ConsolePort + 1).ToString() ||
            values.GetValueOrDefault("grpc.port") != d.GrpcPort.ToString() ||
            string.IsNullOrWhiteSpace(values.GetValueOrDefault("grpc.token")) ||
            !values.TryGetValue("avd.dir", out var dir) || !Path.IsPathFullyQualified(dir)) return false;
        foreach (string location in new[] { nativeRoot, root }) {
            string expected = Path.Combine(location, "运行时", "emulator", "qemu", "windows-x86_64", "qemu-system-x86_64-headless.exe");
            string disk = Path.Combine(location, "数据", "avd", d.Id + ".avd");
            if (string.Equals(processPath, expected, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)), disk, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

public sealed partial class DeviceManager
{
    private bool RecoverEngine(Device d)
    {
        if (d.IsHarmony || d.ConsolePort <= 0 || d.GrpcPort <= 0 || HasOwnedProcess(d)) return false;
        if (!TryReattachRunningProcess(d, recovering: true)) return false;
        d.ConnectionError = null;
        d.LastHealthCheck = default;
        d.HealthFailures = 0;
        d.RestoreSnapshotOnStart = false;
        d.Notice = "已找回原虚拟机，正在检查连接。";
        d.RecoveredAt = DateTimeOffset.UtcNow;
        d.EngineMemoryMb = ReadEngineMemory(d);
        Log(d, $"AI_ANDROID_RECOVER pid={d.ProcessId} console={d.ConsolePort} grpc={d.GrpcPort}");
        return true;
    }

    private static bool PortsBusy(Device d) => d.ConsolePort > 0 &&
        (!PortFree(d.ConsolePort) || !PortFree(d.ConsolePort + 1));

    private static AppFault PortConflict(Device d) => new("PORT_IN_USE",
        $"端口 {d.ConsolePort} / {d.ConsolePort + 1} 正在使用，无法确认归属。已保留占用进程，请在端口释放后点“检查连接”。");

    // Called with the per-device gate held before changing a disk, backup or snapshot.
    private void RequireOffline(Device d)
    {
        if (RecoverEngine(d)) Notify(d);
        if (HasOwnedProcess(d)) throw new AppFault("INSTANCE_RUNNING", "请先关闭实例。");
        if (PortsBusy(d)) throw PortConflict(d);
    }

    public async Task CheckConnectionAsync(Device d, bool ai = false)
    {
        using var lease = await EnterAsync(d);
        RequireControl(d, ai);
        Stage(d, "正在检查连接");
        try {
            await Task.Run(async () => {
                if (!HasOwnedProcess(d) && !RecoverEngine(d)) {
                    if (PortsBusy(d)) throw PortConflict(d);
                    RecoverPending(d);
                    ResetDisconnected(d);
                    if (d.PortConflict) d.Error = null;
                    d.PortConflict = false;
                    return;
                }
                if (d.PendingSnapshot != null) throw new AppFault("FREEZE_PENDING", "冻结还在等待引擎退出。");
                await ProbeAsync(d, true);
            }, d.ActiveToken);
        } catch (AppFault ex) when (ex.Code == "PORT_IN_USE") {
            d.PortConflict = true; d.Error = ex.Message; throw;
        } finally { Stage(d, null); Notify(d); }
    }
}
