namespace AiAndroid.Core;

public static class SnapshotSafety
{
    public static void RequireSpace(long availableBytes, int memoryMb)
    {
        long required = checked((long)memoryMb * 1024 * 1024 + 512L * 1024 * 1024);
        if (availableBytes < required)
            throw new AppFault("DISK_FULL", "磁盘空间不足以安全保存现场；实例继续运行，请先释放空间。");
    }

    public static void RequireComplete(string directory)
    {
        string metadata = Path.Combine(directory, "snapshot.pb");
        if (!File.Exists(metadata) || new FileInfo(metadata).Length == 0)
            throw new AppFault("SNAPSHOT_SAVE_FAILED", "引擎未生成完整快照；实例继续运行。");
    }
}
