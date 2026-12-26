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
        foreach (string name in new[] { "snapshot.pb", "ram.bin", "hardware.ini", "textures.bin" }) {
            var file = new FileInfo(Path.Combine(directory, name));
            if (!file.Exists || file.Length == 0)
                throw new AppFault("SNAPSHOT_SAVE_FAILED", $"快照文件 {name} 缺失或为空，未提交此次快照。");
        }
    }
}
