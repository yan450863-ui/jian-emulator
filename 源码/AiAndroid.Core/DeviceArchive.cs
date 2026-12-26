using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiAndroid.Core;

public sealed partial class DeviceManager
{
    public async Task<string> BackupAsync(Device d)
    {
        using var lease = await EnterAsync(d);
        RequireOffline(d);
        if (Get(d.Id) != d || d.State == DeviceState.Running || d.IsBusy || d.PendingSnapshot != null || HasOwnedProcess(d))
            throw new AppFault("BACKUP_BUSY", "请等实例完全停止或冻结后再备份。");
        try {
            Stage(d, "正在备份…");
            return await Task.Run(() => DeviceArchive.Save(d, DevicePath(d), Path.Combine(DataRoot, "备份"), Fingerprint, d.ActiveToken));
        } finally { Stage(d, null); }
    }
}

public static class DeviceArchive
{
    private sealed record Index(int Version, Dictionary<string,string> Files);

    private static IEnumerable<string> Walk(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("备份不支持链接目录或文件。");
        if (File.Exists(path)) { yield return path; yield break; }
        foreach (var child in Directory.EnumerateFileSystemEntries(path))
            foreach (var file in Walk(child)) yield return file;
    }

    private static string Copy(Stream input, Stream output, CancellationToken token, long expected)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[131072];
        int count;
        while ((count = input.Read(buffer)) > 0) {
            token.ThrowIfCancellationRequested();
            if ((expected -= count) < 0) throw new IOException("文件长度发生变化。");
            hash.AppendData(buffer, 0, count);
            output.Write(buffer, 0, count);
        }
        if (expected != 0) throw new IOException("文件长度不符。");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string Save(Device d, string source, string folder, string runtime, CancellationToken token)
    {
        if (!Regex.IsMatch(d.Id, @"^(android|ohos)-[a-f0-9]{8}\z")) throw new IOException("无效设备编号。");
        var files = Walk(source).ToList();
        if (files.Count == 0) throw new IOException("实例尚无磁盘文件。");
        if (!d.IsHarmony) files.Add(source[..^4] + ".ini");
        Directory.CreateDirectory(folder);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("请使用本地备份目录。");
        if (new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < files.Sum(f => new FileInfo(f).Length) + 268435456L)
            throw new IOException("备份空间不足，按文件逻辑大小预留空间。");
        string path = Path.Combine(folder, $"{d.Id}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip");
        string temp = path + ".partial";
        var hashes = new Dictionary<string,string>();
        try {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create)) {
                void Add(string name, Stream input) {
                    using var output = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                    hashes.Add(name, Copy(input, output, token, input.Length));
                }
                using var info = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { device = d, runtime }, JsonDefaults.Options));
                Add("device.json", info);
                foreach (string file in files) {
                    if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("不支持链接文件。");
                    using var input = File.OpenRead(file);
                    Add("disk/" + Path.GetRelativePath(Path.GetDirectoryName(source)!, file).Replace('\\', '/'), input);
                }
                using var manifest = zip.CreateEntry("manifest.json").Open();
                JsonSerializer.Serialize(manifest, new Index(1, hashes));
            }
            File.Move(temp, path);
            return path;
        } catch { if (File.Exists(temp)) File.Delete(temp); throw; }
    }

    public static string Extract(string path, string folder)
    {
        using var zip = ZipFile.OpenRead(path);
        var manifest = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("缺少备份清单。");
        if (manifest.Length > 16777216) throw new InvalidDataException("清单过大。");
        using var stream = manifest.Open();
        var index = JsonSerializer.Deserialize<Index>(stream);
        if (index is not { Version: 1, Files: not null } || !index.Files.ContainsKey("device.json") || index.Files.Count < 2 || zip.Entries.Count != index.Files.Count + 1)
            throw new InvalidDataException("备份清单或版本错误。");
        string destination = Path.Combine(Path.GetFullPath(folder), "恢复-" + Guid.NewGuid().ToString("N"));
        string staging = destination + ".partial";
        var entries = zip.Entries.Where(e => e != manifest).ToArray();
        foreach (var entry in entries) {
            string name = entry.FullName;
            if (!index.Files.ContainsKey(name) || (name != "device.json" && !name.StartsWith("disk/", StringComparison.Ordinal)) ||
                name.Split('/').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException("备份路径错误。");
        }
        if (new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace < entries.Sum(e => e.Length) + 268435456L)
            throw new IOException("恢复空间不足。");
        Directory.CreateDirectory(folder);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) || Path.Exists(staging)) throw new IOException("请使用本地独立目录。");
        Directory.CreateDirectory(staging);
        var created = new List<string>();
        try {
            foreach (var entry in entries) {
                string target = Path.Combine(staging, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = entry.Open();
                using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write);
                created.Add(target);
                if (!index.Files.Remove(entry.FullName, out var hash) || Copy(input, output, default, entry.Length) != hash)
                    throw new InvalidDataException("备份校验失败。");
            }
            Directory.Move(staging, destination);
            return destination;
        } catch {
            foreach (string file in created) File.Delete(file);
            foreach (string dir in Directory.EnumerateDirectories(staging, "*", SearchOption.AllDirectories).OrderByDescending(s => s.Length))
                Directory.Delete(dir);
            Directory.Delete(staging);
            throw;
        }
    }
}
