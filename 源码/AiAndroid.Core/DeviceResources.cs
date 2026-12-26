using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AiAndroid.Core;

public sealed record ResourceSample(double? CpuPercent, long WorkingSetBytes, double DisplayFps,
    long? AllocatedBytes, DateTimeOffset SampledAt);

public sealed partial class DeviceManager
{
    // The engine can raise the requested RAM on launch.
    internal int? ReadEngineMemory(Device d)
    {
        if (d.IsHarmony) return d.State == DeviceState.Running ? d.MemoryMb : null;
        try {
            string file;
            if (d.State == DeviceState.Running) file = Path.Combine(DevicePath(d), "hardware-qemu.ini");
            else if (d.State == DeviceState.Frozen && d.Snapshot != null)
                file = Path.Combine(SnapshotDirectory(d, d.Snapshot), "hardware.ini");
            else return null;
            if (!File.Exists(file)) return null;
            foreach (var line in File.ReadLines(file)) {
                var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (pair is ["hw.ramSize", var value] && int.TryParse(value, out int mb) && mb > 0) return mb;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AppFault) { }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    // Physical file allocation, including sparse virtual disks. Never follow directory junctions.
    private long? DiskUsage(Device d, CancellationToken token)
    {
        try {
            long sum = 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            foreach (string file in Directory.EnumerateFiles(DevicePath(d), "*", options)) {
                token.ThrowIfCancellationRequested();
                uint low = GetCompressedFileSizeW(file, out uint high);
                if (low == uint.MaxValue && Marshal.GetLastWin32Error() != 0) return null;
                sum += ((long)high << 32) + low;
            }
            return sum;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task SampleResourcesAsync(CancellationToken token)
    {
        var prior = new Dictionary<string, (int? pid, long ticks, double cpu, long frames, long diskTime, long? disk, DeviceState state)>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try {
            do {
                foreach (var d in List()) {
                    token.ThrowIfCancellationRequested();
                    prior.TryGetValue(d.Id, out var old);
                    long now = Stopwatch.GetTimestamp();
                    if (old.ticks != 0 && old.state == d.State && d.State != DeviceState.Running && !d.IsBusy &&
                        Stopwatch.GetElapsedTime(old.diskTime).TotalSeconds < 120) continue;
                    double seconds = Stopwatch.GetElapsedTime(old.ticks, now).TotalSeconds;
                    long frames = Interlocked.Read(ref d.RenderedFrames);
                    long memory = 0; double cpu = 0; int? pid = null;
                    try {
                        using var process = OwnedProcess(d);
                        if (process != null) {
                            memory = process.WorkingSet64; cpu = process.TotalProcessorTime.TotalSeconds; pid = process.Id;
                        }
                    } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    bool comparable = old.pid == pid && old.ticks > 0 && seconds > 0;
                    double? percent = pid == null ? 0 : comparable ? Math.Round(Math.Clamp(100 * (cpu - old.cpu) / seconds / Environment.ProcessorCount, 0, 100), 1) : null;
                    double fps = comparable && d.PreviewFps > 0 ? Math.Round((frames - old.frames) / seconds, 1) : 0;
                    if (old.ticks == 0 || old.state != d.State || old.pid != pid || Stopwatch.GetElapsedTime(old.diskTime).TotalSeconds >= (d.Booting ? 10 : 60)) {
                        old.disk = DiskUsage(d, token); old.diskTime = now;
                    }
                    prior[d.Id] = (pid, now, cpu, frames, old.diskTime, old.disk, d.State);
                    d.Resources = new(percent, memory, fps, old.disk, DateTimeOffset.UtcNow);
                }
                foreach (var key in prior.Keys.Except(List().Select(d => d.Id)).ToArray()) prior.Remove(key);
            } while (await timer.WaitForNextTickAsync(token));
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
