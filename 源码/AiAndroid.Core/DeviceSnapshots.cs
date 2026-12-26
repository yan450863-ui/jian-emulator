using System.Text.RegularExpressions;

namespace AiAndroid.Core;

public sealed partial class DeviceManager
{
    private void Stage(Device d, string? stage)
    {
        d.Stage = stage;
        Changed?.Invoke(d);
    }

    private string SnapshotDirectory(Device d, string name)
    {
        if (!Regex.IsMatch(name, @"^freeze_[0-9]+$")) throw new AppFault("SNAPSHOT_INVALID", "快照名称无效。");
        return Path.Combine(DevicePath(d), "snapshots", name);
    }

    private string ValidateSavedSession(Device d, string name)
    {
        string dir = SnapshotDirectory(d, name);
        SnapshotSafety.RequireComplete(dir);
        string Read(string file) => File.ReadAllText(Path.Combine(dir, file)).Trim();
        string mode = Read("ai-android-graphics.txt");
        if (mode is not ("host" or "swiftshader") || !Guid.TryParse(Read("ai-android-boot-id.txt"), out _))
            throw new AppFault("SNAPSHOT_INVALID", "无法校验快照的启动标识或渲染模式。");
        string marker = Path.Combine(dir, "ai-android-runtime.txt");
        if ((File.Exists(marker) ? File.ReadAllText(marker).Trim() : d.SnapshotFingerprint) != Fingerprint)
            throw new AppFault("SNAPSHOT_INCOMPATIBLE", "快照运行环境无法确认或已变化。");
        return mode;
    }

    // Older managers logged the real QEMU exit but did not expose it to the UI.
    // Match the freeze timing to the exact snapshot, never an earlier VM session.
    internal static int? ReadFreezeExit(string logPath, string snapshot)
    {
        if (!snapshot.StartsWith("freeze_", StringComparison.Ordinal) || !long.TryParse(snapshot.AsSpan(7), out var start)) return null;
        try {
            using var file = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            file.Position = Math.Max(0, file.Length - 65536);
            using var reader = new StreamReader(file);
            int? code = null;
            while (reader.ReadLine() is { } line) {
                int split = line.IndexOf(' ');
                if (split <= 0 || !DateTimeOffset.TryParse(line.AsSpan(0, split), out var date)) continue;
                long offset = date.ToUnixTimeMilliseconds() - start;
                if (offset is < 0 or > 180000) continue;
                string record = line[(split + 1)..];
                if (record.StartsWith("AI_ANDROID_START ", StringComparison.Ordinal)) break;
                var exit = Regex.Match(record, @"^AI_ANDROID_EXIT role=qemu pid=\d+ code=0x([0-9A-F]{8}) ");
                if (exit.Success) code = Convert.ToInt32(exit.Groups[1].Value, 16);
                var saved = Regex.Match(record, @"^AI_ANDROID_FREEZE elapsedMs=(\d+)$");
                if (saved.Success && int.TryParse(saved.Groups[1].Value, out int ms) && Math.Abs(offset - ms) < 1000)
                    return code;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private void CommitPending(Device d)
    {
        string name = d.PendingSnapshot!;
        string mode = ValidateSavedSession(d, name);
        d.PreviousSnapshot = d.Snapshot;
        d.SnapshotExitCode = d.PendingExitCode; d.PendingExitCode = null;
        d.Snapshot = name; d.SnapshotFingerprint = Fingerprint; d.SnapshotGraphicsMode = mode;
        d.RestoreSnapshotOnStart = true; d.PendingSnapshot = null; d.State = DeviceState.Frozen;
    }

    private void RecoverPending(Device d)
    {
        if (d.PendingSnapshot == null) return;
        try { CommitPending(d); }
        catch (Exception ex) {
            d.Notice = "未完成的快照未通过检查，保留原记录和文件。" + ex.Message;
            d.PendingSnapshot = null;
        }
    }

    // Only the desktop may request a rollback, after confirming the exact snapshot shown.
    public async Task RestorePreviousAsync(Device d, string expected)
    {
        using var lease = await EnterAsync(d);
        RequireControl(d, false);
        RequireOffline(d);
        if (d.IsHarmony || d.State != DeviceState.Frozen || HasOwnedProcess(d) || d.PendingSnapshot != null ||
            d.PreviousSnapshot != expected || d.Snapshot == null)
            throw new AppFault("SNAPSHOT_CHANGED", "快照或设备状态已变化，请刷新后重试。");
        string mode = ValidateSavedSession(d, expected);
        var latest = d.Snapshot;
        var latestExit = d.SnapshotExitCode;
        string originalMode = d.SnapshotGraphicsMode;
        d.Snapshot = expected; d.PreviousSnapshot = latest; d.SnapshotGraphicsMode = mode;
        d.SnapshotExitCode = ReadFreezeExit(LogPath(d), expected);
        d.RestoreSnapshotOnStart = true;
        try {
            await Task.Run(() => StartLockedAsync(d, rollback: true), d.ActiveToken);
        } catch {
            if (!HasOwnedProcess(d) && d.State == DeviceState.Frozen) {
                d.Snapshot = latest; d.PreviousSnapshot = expected; d.SnapshotExitCode = latestExit; d.SnapshotGraphicsMode = originalMode; Notify(d);
            }
            throw;
        }
    }
}
