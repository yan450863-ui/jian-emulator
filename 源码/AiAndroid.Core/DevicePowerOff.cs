using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace AiAndroid.Core;

public sealed partial class DeviceManager
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    private static string[] Arguments(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out int count);
        if (argv == IntPtr.Zero) throw new Win32Exception();
        try {
            var result = new string[count];
            for (int i = 0; i < count; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
            return result;
        } finally { LocalFree(argv); }
    }

    internal static bool MatchesPowerOff(Device d, string[] args)
    {
        bool Pair(string key, string value) {
            int index = Array.IndexOf(args, key);
            return index >= 0 && index + 1 < args.Length && args[index + 1] == value &&
                Array.LastIndexOf(args, key) == index;
        }
        if (d.ConsolePort is <= 0 or >= 65535) return false;
        return d.IsHarmony
            ? Pair("-uuid", $"00000000-0000-4000-8000-0000{d.Id[5..]}") &&
                Pair("-qmp", $"tcp:127.0.0.1:{d.ConsolePort+1},server=on,wait=off")
            : Pair("-avd", d.Id) && Pair("-ports", $"{d.ConsolePort},{d.ConsolePort+1}");
    }

    // Read launch arguments only for a local engine under this installation.
    // This works even when the controller never started or all ports are gone.
    private static string[]? LaunchArguments(Process process)
    {
        using var query = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId={process.Id}");
        query.Options.Timeout = TimeSpan.FromSeconds(3);
        using var rows = query.Get();
        foreach (ManagementObject row in rows) using (row) {
            if (row["CommandLine"] is string command && !string.IsNullOrWhiteSpace(command)) return Arguments(command);
        }
        return null;
    }

    internal IEnumerable<Process> InstanceProcesses(Device d) => InstanceProcesses(d, Root, NativeRoot);

    internal static IEnumerable<Process> InstanceProcesses(Device d, string root, string nativeRoot)
    {
        string runtime = Path.Combine(nativeRoot, "运行时");
        string[] images = d.IsHarmony ? [HarmonyQemu] : [
            Path.Combine(runtime, "emulator", "emulator.exe"),
            Path.Combine(runtime, "emulator", "qemu", "windows-x86_64", "qemu-system-x86_64-headless.exe")];
        foreach (string image in images) {
            var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(image));
            try {
                foreach (var candidate in candidates) {
                    // Pin this exact Windows process before inspecting it. Never kill by PID alone.
                    bool matches;
                    try {
                        if (candidate.HasExited) continue;
                        string? path = candidate.MainModule?.FileName;
                        if (path == null || !(path.Equals(image, StringComparison.OrdinalIgnoreCase) ||
                            !d.IsHarmony && path.Equals(Path.Combine(root, Path.GetRelativePath(nativeRoot, image)), StringComparison.OrdinalIgnoreCase))) continue;
                        _ = candidate.Handle;
                        if (candidate.HasExited) continue;
                        var args = LaunchArguments(candidate);
                        if (candidate.HasExited) continue;
                        if (args == null) throw new AppFault("OWNER_UNKNOWN", "无法读取引擎的启动参数，已保留进程。");
                        matches = MatchesPowerOff(d, args);
                    } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or COMException or ManagementException) {
                        if (candidate.HasExited) continue;
                        throw new AppFault("OWNER_UNKNOWN", "无法核实启动进程，已停止强制关机。" + ex.Message);
                    }
                    if (matches) yield return candidate;
                }
            } finally { foreach (var p in candidates) p.Dispose(); }
        }
    }

    private async Task PowerOffLockedAsync(Device d)
    {
        Stage(d, "强制关机 · 核对实例并退出引擎和启动器");
        int count = 0;
        // The launcher may spawn its child just as shutdown begins. Stop the
        // launcher first, then rescan. Never kill shared ADB/HDC or netsimd.
        for (int pass = 0; pass < 3; pass++) {
            bool found = false;
            foreach (var process in InstanceProcesses(d)) {
                if (process.HasExited) continue;
                found = true;
                Log(d, $"AI_ANDROID_POWER_OFF image={process.ProcessName} pid={process.Id}");
                try { process.Kill(); } catch (Exception) when (process.HasExited) { }
                if (!await WaitExitedAsync(process, 3500))
                    throw new AppFault("CLOSE_FAILED", $"进程 {process.Id} 尚未退出，请再检查。");
                count++;
            }
            if (!found && pass > 0) break;
            await Task.Delay(150);
        }
        Stage(d, "强制关机 · 检查进程和端口");
        if (HasOwnedProcess(d) || d.Launcher is { HasExited: false } || InstanceProcesses(d).Any())
            throw new AppFault("OWNER_UNKNOWN", "仍有进程未退出，无法确认归属的进程已保留。");
        bool busy = PortsBusy(d);
        bool grpcBusy = !d.IsHarmony && d.GrpcPort > 0 && !PortFree(d.GrpcPort);
        if (busy && count == 0) throw PortConflict(d);
        // An explicitly powered-off device must cold boot, even when the latest
        // session was frozen or a save was cut short. Keep the snapshot files.
        if (d.PendingSnapshot != null) Log(d, $"AI_ANDROID_POWER_OFF uncommitted={d.PendingSnapshot}");
        d.PendingSnapshot = null; d.PendingExitCode = null;
        d.RestoreSnapshotOnStart = false;
        d.KeepAwakeUntil = null; d.PortConflict = false; d.WatchEngineUntil = default;
        ResetDisconnected(d);
        d.PortConflict = busy;
        d.Error = busy ? PortConflict(d).Message : null;
        d.Notice = grpcBusy ? $"原控制端口 {d.GrpcPort} 已被占用，下次开机会另选端口。" : "已关机，下次从磁盘启动。";
        Notify(d);
        Log(d, $"AI_ANDROID_POWER_OFF complete processes={count} consoleBusy={busy} grpcBusy={grpcBusy}");
        if (busy) throw PortConflict(d);
    }
}
