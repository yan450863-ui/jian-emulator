using System.IO.Compression;

namespace AiAndroid.Core;

public static class ApkAbi
{
    public static string[] Read(string apk)
    {
        using var archive = ZipFile.OpenRead(apk);
        return archive.Entries.Where(entry => entry.FullName.StartsWith("lib/", StringComparison.Ordinal))
            .Select(entry => entry.FullName.Split('/')).Where(parts => parts.Length > 2 && parts[^1].Length > 0)
            .Select(parts => parts[1]).Distinct(StringComparer.Ordinal).ToArray();
    }

    public static string[] ParseSupported(string value)
    {
        var abis = value.Trim().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (abis.Length == 0 || abis.Any(abi => abi.Length > 32 || abi.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))))
            throw new AppFault("ABI_UNAVAILABLE", "无法确认安卓支持的架构，请稍后重试。");
        return abis;
    }

    public static bool IsCompatible(IReadOnlyCollection<string> apkAbis, IReadOnlyCollection<string> supportedAbis) =>
        apkAbis.Count == 0 || apkAbis.Intersect(supportedAbis, StringComparer.Ordinal).Any();

    public static void RequireCompatible(IReadOnlyCollection<string> apkAbis, IReadOnlyCollection<string> supportedAbis)
    {
        if (!IsCompatible(apkAbis, supportedAbis))
            throw new AppFault("APK_ABI_UNSUPPORTED", $"APK 架构为 {string.Join(", ", apkAbis)}；当前安卓支持 {string.Join(", ", supportedAbis)}。");
    }

    public static string Describe(IReadOnlyCollection<string> abis) => abis.Count == 0 ? "通用" : string.Join(",", abis);
}
