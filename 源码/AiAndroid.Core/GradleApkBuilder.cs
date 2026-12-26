using System.Text;
using System.Text.RegularExpressions;
using System.IO.Compression;

namespace AiAndroid.Core;

public sealed record BuildProjectSettings(string ProjectDirectory, string Task, string PreferredAbi = "auto");
public sealed record BuildArtifact(string ApkPath, string Abi, string Output);

public static class GradleApkBuilder
{
    private const int BuildTimeoutSeconds = 900;
    private const int ToolTimeoutSeconds = 60;
    private const string AutoAbi = "auto";
    private const string GradleIdleTimeout = "120000";
    private static readonly HashSet<string> PreferredAbis = new(StringComparer.OrdinalIgnoreCase) {
        AutoAbi, "x86_64", "arm64-v8a", "x86", "armeabi-v7a"
    };
    private static readonly Regex TaskPattern = new(@"^:?(?:[A-Za-z0-9_.-]+:)*assemble(?:[A-Z][A-Za-z0-9_]*)?$", RegexOptions.Compiled);
    private static readonly Regex UniversalApkPattern = new(@"(^|[-_])universal([-_.]|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PackageLinePattern = new(@"^\s*package:\s+name='([^']+)'", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex PackageNamePattern = new(@"^[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)*$", RegexOptions.Compiled);

    public static BuildProjectSettings Validate(string projectDirectory, string task, string preferredAbi = "auto")
    {
        if (string.IsNullOrWhiteSpace(projectDirectory)) throw new AppFault("BUILD_PROJECT_MISSING", "请选择源码项目目录。");
        string root = Path.GetFullPath(projectDirectory.Trim());
        if (!Directory.Exists(root)) throw new AppFault("BUILD_PROJECT_MISSING", "源码项目目录不存在。");
        if (root.Contains('%') || root.Contains('\r') || root.Contains('\n'))
            throw new AppFault("BUILD_PROJECT_PATH_UNSUPPORTED", "源码项目路径不能包含 % 或换行符。");
        if (!File.Exists(Path.Combine(root, "gradlew.bat")))
            throw new AppFault("GRADLE_WRAPPER_MISSING", "该目录没有 gradlew.bat，请选择包含 Gradle Wrapper 的项目根目录。");
        string normalizedTask = (task ?? string.Empty).Trim();
        if (!TaskPattern.IsMatch(normalizedTask))
            throw new AppFault("INVALID_BUILD_TASK", "仅支持单个 APK assemble 任务，例如 assembleDebug 或 :app:assembleDebug。");
        if (normalizedTask.EndsWith("assemble", StringComparison.OrdinalIgnoreCase))
            throw new AppFault("INVALID_BUILD_TASK", "请指定具体构建变体，例如 assembleDebug 或 :app:assembleRelease。");
        return new(root, normalizedTask, NormalizePreferredAbi(preferredAbi));
    }

    public static async Task<string> BuildAsync(BuildProjectSettings settings, CancellationToken cancellationToken = default,
        string? gradleUserHome = null, Action? onBuildStarting = null)
    {
        settings = Validate(settings.ProjectDirectory, settings.Task, settings.PreferredAbi);
        string sdk = FindAndroidSdk(settings.ProjectDirectory);
        string? java = FindJavaHome(settings.ProjectDirectory);
        string userHome = ResolveGradleUserHome(gradleUserHome);
        var environment = CreateGradleEnvironment(sdk, java, userHome);
        string arguments = $"--daemon --console=plain -Dorg.gradle.daemon.idletimeout={GradleIdleTimeout} {settings.Task}";
        onBuildStarting?.Invoke();
        var result = await RunGradleCommandAsync(settings.ProjectDirectory, arguments, environment,
            BuildTimeoutSeconds, cancellationToken);
        string output = JoinOutput(result.Output, result.Error);
        if (result.ExitCode != 0)
            throw new AppFault("BUILD_FAILED", $"Gradle 构建失败（退出码 {result.ExitCode}）。\n{Tail(output)}");

        return output;
    }

    public static async Task<string> StopDaemonsAsync(BuildProjectSettings settings, string gradleUserHome,
        CancellationToken cancellationToken = default)
    {
        settings = Validate(settings.ProjectDirectory, settings.Task, settings.PreferredAbi);
        if (string.IsNullOrWhiteSpace(gradleUserHome))
            throw new AppFault("GRADLE_HOME_MISSING", "停止 Gradle 后台进程时必须指定专用 GRADLE_USER_HOME。");
        string userHome = ResolveGradleUserHome(gradleUserHome);
        string? java = FindJavaHome(settings.ProjectDirectory);
        var environment = CreateGradleEnvironment(null, java, userHome);
        var result = await RunGradleCommandAsync(settings.ProjectDirectory, "--stop", environment,
            ToolTimeoutSeconds, cancellationToken);
        string output = JoinOutput(result.Output, result.Error);
        if (result.ExitCode != 0)
            throw new AppFault("GRADLE_STOP_FAILED", $"停止专用 Gradle 后台进程失败（退出码 {result.ExitCode}）。\n{Tail(output)}");
        return output;
    }

    public static void CheckBuildEnvironment(BuildProjectSettings settings)
    {
        settings = Validate(settings.ProjectDirectory, settings.Task, settings.PreferredAbi);
        FindAndroidSdk(settings.ProjectDirectory);
        FindJavaHome(settings.ProjectDirectory);
    }

    public static Task<string> ReadPackageNameAsync(BuildProjectSettings settings, string apkPath,
        CancellationToken cancellationToken = default) => ReadPackageNameAsync(apkPath, cancellationToken, settings.ProjectDirectory);

    public static Task<string> ReadPackageNameAsync(string apkPath, CancellationToken cancellationToken = default,
        string? projectDirectory = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath)) throw new AppFault("APK_NOT_FOUND", "要读取包名的 APK 不存在。");
        string apk = Path.GetFullPath(apkPath);
        string? manifestPackage = TryReadPackageNameFromManifest(apk);
        if (manifestPackage != null) return Task.FromResult(manifestPackage);
        // An existing APK does not depend on the source project's wrapper or build task.
        if (!Directory.Exists(projectDirectory)) projectDirectory = null;
        return ReadPackageNameCoreAsync(FindAndroidSdk(projectDirectory), apk, projectDirectory, cancellationToken);
    }

    private static string? TryReadPackageNameFromManifest(string apkPath)
    {
        try {
            using ZipArchive archive = ZipFile.OpenRead(apkPath);
            ZipArchiveEntry? entry = archive.GetEntry("AndroidManifest.xml");
            if (entry == null || entry.Length is <= 0 or > 16 * 1024 * 1024) return null;
            using Stream stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            byte[] data = memory.ToArray();
            return ReadBinaryManifestPackage(data);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or IndexOutOfRangeException) {
            return null;
        }
    }

    private static string? ReadBinaryManifestPackage(byte[] data)
    {
        if (data.Length < 8 || ReadUInt16(data, 0) != 0x0003) return null;
        int cursor = ReadUInt16(data, 2);
        int stringPoolStart = FindChunk(data, cursor, 0x0001);
        if (stringPoolStart < 0) return null;
        var strings = ReadStringPool(data, stringPoolStart);
        if (strings.Count == 0) return null;
        cursor = stringPoolStart + ReadInt32(data, stringPoolStart + 4);
        while (cursor + 8 <= data.Length) {
            int type = ReadUInt16(data, cursor);
            int size = ReadInt32(data, cursor + 4);
            if (size < 8 || cursor + size > data.Length) break;
            if (type == 0x0102 && cursor + 40 <= data.Length) {
                int nameIndex = ReadInt32(data, cursor + 20);
                if (nameIndex >= 0 && nameIndex < strings.Count && strings[nameIndex] == "manifest") {
                    int attributeStart = ReadUInt16(data, cursor + 24);
                    int attributeSize = ReadUInt16(data, cursor + 26);
                    int attributeCount = ReadUInt16(data, cursor + 28);
                    int attributes = cursor + 16 + attributeStart;
                    for (int i = 0; i < attributeCount; i++) {
                        int a = attributes + i * attributeSize;
                        if (a + 20 > data.Length) break;
                        int attrName = ReadInt32(data, a + 4);
                        if (attrName < 0 || attrName >= strings.Count || strings[attrName] != "package") continue;
                        int raw = ReadInt32(data, a + 8);
                        int valueType = data[a + 15] & 0xff;
                        int valueData = ReadInt32(data, a + 16);
                        string? value = raw >= 0 && raw < strings.Count ? strings[raw] :
                            valueType == 0x03 && valueData >= 0 && valueData < strings.Count ? strings[valueData] : null;
                        if (value != null && PackageNamePattern.IsMatch(value)) return value;
                    }
                }
            }
            cursor += size;
        }
        return null;
    }

    private static int FindChunk(byte[] data, int start, int type)
    {
        int cursor = start;
        while (cursor + 8 <= data.Length) {
            if (ReadUInt16(data, cursor) == type) return cursor;
            int size = ReadInt32(data, cursor + 4);
            if (size < 8) break;
            cursor += size;
        }
        return -1;
    }

    private static List<string> ReadStringPool(byte[] data, int chunk)
    {
        var result = new List<string>();
        if (chunk + 28 > data.Length) return result;
        int header = ReadUInt16(data, chunk + 2);
        int count = ReadInt32(data, chunk + 8);
        int flags = ReadInt32(data, chunk + 16);
        int stringsStart = ReadInt32(data, chunk + 20);
        bool utf8 = (flags & 0x100) != 0;
        int offsets = chunk + header;
        int stringData = chunk + stringsStart;
        for (int i = 0; i < count; i++) {
            int offsetAt = offsets + i * 4;
            if (offsetAt + 4 > data.Length) break;
            int start = stringData + ReadInt32(data, offsetAt);
            if (start < 0 || start >= data.Length) { result.Add(string.Empty); continue; }
            result.Add(utf8 ? ReadUtf8String(data, start) : ReadUtf16String(data, start));
        }
        return result;
    }

    private static string ReadUtf8String(byte[] data, int start)
    {
        int cursor = start;
        ReadLength8(data, ref cursor); ReadLength8(data, ref cursor);
        int end = cursor; while (end < data.Length && data[end] != 0) end++;
        return Encoding.UTF8.GetString(data, cursor, Math.Max(0, end - cursor));
    }

    private static string ReadUtf16String(byte[] data, int start)
    {
        if (start + 2 > data.Length) return string.Empty;
        int length = ReadUInt16(data, start); int begin = start + 2;
        if ((length & 0x8000) != 0 && begin + 2 <= data.Length) { length = ((length & 0x7fff) << 16) | ReadUInt16(data, begin); begin += 2; }
        int bytes = Math.Min(length * 2, Math.Max(0, data.Length - begin));
        return Encoding.Unicode.GetString(data, begin, bytes);
    }

    private static int ReadLength8(byte[] data, ref int cursor)
    {
        if (cursor >= data.Length) return 0;
        int value = data[cursor++];
        if ((value & 0x80) != 0 && cursor < data.Length) value = ((value & 0x7f) << 8) | data[cursor++];
        return value;
    }

    private static int ReadInt32(byte[] data, int offset) => BitConverter.ToInt32(data, offset);
    private static int ReadUInt16(byte[] data, int offset) => BitConverter.ToUInt16(data, offset);

    private static async Task<string> ReadPackageNameCoreAsync(string sdk, string apkPath, string? workingDirectory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apkPath)) throw new AppFault("APK_NOT_FOUND", "没有指定要读取包名的 APK。");
        string apk = Path.GetFullPath(apkPath.Trim());
        if (!File.Exists(apk)) throw new AppFault("APK_NOT_FOUND", "要读取包名的 APK 不存在。");
        string[] tools = FindBadgingTools(sdk);
        if (tools.Length == 0) throw new AppFault("ANDROID_BUILD_TOOLS_MISSING", "Android SDK 的 build-tools 中没有 aapt2.exe 或 aapt.exe。");
        string? lastFailure = null;
        foreach (string tool in tools) {
            CommandResult result;
            try { result = await ProcessRunner.RunAsync(tool, ["dump", "badging", apk], timeoutSeconds: ToolTimeoutSeconds, ct: cancellationToken, workingDirectory: workingDirectory); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { lastFailure = $"{Path.GetFileName(tool)} 无法运行：{ex.Message}"; continue; }
            catch (AppFault ex) when (ex.Code == "PROCESS_FAILED") { lastFailure = $"{Path.GetFileName(tool)} 无法运行：{ex.Message}"; continue; }
            string output = JoinOutput(result.Output, result.Error);
            if (result.ExitCode != 0) { lastFailure = $"{Path.GetFileName(tool)} 退出码 {result.ExitCode}。\n{output}"; continue; }
            Match match = PackageLinePattern.Match(output);
            if (!match.Success) { lastFailure = $"{Path.GetFileName(tool)} 未返回 package 信息。\n{output}"; continue; }
            string packageName = match.Groups[1].Value;
            if (!PackageNamePattern.IsMatch(packageName)) throw new AppFault("PACKAGE_NAME_INVALID", $"APK 返回了无效包名：{packageName}");
            return packageName;
        }
        throw new AppFault("PACKAGE_NAME_FAILED", $"无法从 APK 读取有效包名。\n{Tail(lastFailure ?? string.Empty)}");
    }

    private static async Task<CommandResult> RunGradleCommandAsync(string projectDirectory, string arguments,
        Dictionary<string, string> environment, int timeoutSeconds, CancellationToken cancellationToken)
    {
        string wrapper = Path.Combine(projectDirectory, "gradlew.bat");
        string command = $"\"\"{wrapper}\" {arguments}\"";
        string commandProcessor = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var startInfo = ProcessRunner.Info(commandProcessor, [], environment, projectDirectory);
        // cmd parses its own quoting; ArgumentList would escape these quotes as literal backslashes.
        startInfo.Arguments = "/d /s /c " + command;
        return await ProcessRunner.RunAsync(startInfo, timeoutSeconds, cancellationToken);
    }

    private static Dictionary<string, string> CreateGradleEnvironment(string? sdk, string? java, string gradleUserHome)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["GRADLE_USER_HOME"] = gradleUserHome,
        };
        if (sdk != null) {
            environment["ANDROID_HOME"] = sdk;
            environment["ANDROID_SDK_ROOT"] = sdk;
        }
        if (java != null) {
            environment["JAVA_HOME"] = java;
            string inheritedPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            environment["PATH"] = Path.Combine(java, "bin") + Path.PathSeparator + inheritedPath;
        }
        return environment;
    }

    private static string ResolveGradleUserHome(string? requestedHome)
    {
        string path = string.IsNullOrWhiteSpace(requestedHome)
            ? Path.Combine(ProjectPaths.FindRoot(), "数据", "user", "gradle")
            : Path.GetFullPath(requestedHome.Trim());
        try {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            throw new AppFault("GRADLE_HOME_UNAVAILABLE", $"无法使用专用 Gradle 目录：{path}\n{ex.Message}");
        }
        return path;
    }

    private static string FindAndroidSdk(string? projectDirectory)
    {
        var candidates = new List<string>();
        string localProperties = projectDirectory == null ? string.Empty : Path.Combine(projectDirectory, "local.properties");
        if (localProperties.Length > 0 && File.Exists(localProperties)) {
            foreach (string line in File.ReadLines(localProperties)) {
                var match = Regex.Match(line, @"^\s*sdk\.dir\s*[:=]\s*(.*?)\s*$");
                if (match.Success) candidates.Add(DecodeJavaProperty(match.Groups[1].Value));
            }
        }
        Add(Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"));
        Add(Environment.GetEnvironmentVariable("ANDROID_HOME"));
        string? local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local)) candidates.Add(Path.Combine(local, "Android", "Sdk"));

        foreach (string candidate in candidates.Where(x => !string.IsNullOrWhiteSpace(x))) {
            string path = Path.GetFullPath(candidate.Trim().Trim('"'));
            if (Directory.Exists(Path.Combine(path, "platforms")) && Directory.Exists(Path.Combine(path, "build-tools"))) return path;
        }
        throw new AppFault("ANDROID_SDK_MISSING", "找不到可用于构建的 Android SDK。请在源码项目的 local.properties 中设置 sdk.dir，或配置 ANDROID_HOME / ANDROID_SDK_ROOT；SDK 需包含 platforms 和 build-tools。模拟器自带运行时不含 Android 构建工具。");

        void Add(string? value) { if (!string.IsNullOrWhiteSpace(value)) candidates.Add(value); }
    }

    private static string? FindJavaHome(string projectDirectory)
    {
        var candidates = new List<string>();
        string gradleProperties = Path.Combine(projectDirectory, "gradle.properties");
        if (File.Exists(gradleProperties)) {
            foreach (string line in File.ReadLines(gradleProperties)) {
                var match = Regex.Match(line, @"^\s*org\.gradle\.java\.home\s*[:=]\s*(.*?)\s*$");
                if (match.Success) candidates.Add(DecodeJavaProperty(match.Groups[1].Value));
            }
        }
        Add(Environment.GetEnvironmentVariable("JAVA_HOME"));
        string? programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string? local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(programFiles)) candidates.Add(Path.Combine(programFiles, "Android", "Android Studio", "jbr"));
        if (!string.IsNullOrWhiteSpace(local)) candidates.Add(Path.Combine(local, "Programs", "Android Studio", "jbr"));
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
            string path = entry.Trim().Trim('"');
            if (File.Exists(Path.Combine(path, "java.exe"))) candidates.Add(Directory.GetParent(path)?.FullName ?? path);
        }

        foreach (string candidate in candidates.Where(x => !string.IsNullOrWhiteSpace(x))) {
            string path = Path.GetFullPath(candidate.Trim().Trim('"'));
            if (File.Exists(Path.Combine(path, "bin", "java.exe"))) return path;
        }
        if ((Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(entry => File.Exists(Path.Combine(entry.Trim().Trim('"'), "java.exe")))) return null;
        throw new AppFault("JAVA_MISSING", "找不到 JDK。请配置 JAVA_HOME，或在项目 gradle.properties 中设置 org.gradle.java.home。");

        void Add(string? value) { if (!string.IsNullOrWhiteSpace(value)) candidates.Add(value); }
    }

    private static string[] FindBadgingTools(string sdk)
    {
        var buildTools = Directory.EnumerateDirectories(Path.Combine(sdk, "build-tools"))
            .Select(path => new { Path = path, Version = ParseBuildToolsVersion(Path.GetFileName(path)) })
            .OrderByDescending(x => x.Version)
            .ThenByDescending(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Path)
            .ToArray();
        var tools = new List<string>();
        foreach (string executable in new[] { "aapt2.exe", "aapt.exe" }) {
            foreach (string directory in buildTools) {
                string path = Path.Combine(directory, executable);
                if (File.Exists(path)) tools.Add(path);
            }
        }
        return tools.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static Version ParseBuildToolsVersion(string value)
    {
        string numeric = value.Split('-', 2)[0];
        if (Version.TryParse(numeric, out Version? version) && version != null) return version;
        return new Version(0, 0);
    }

    public static BuildArtifact SelectApk(string projectDirectory, string task, IReadOnlyCollection<string> supportedAbis,
        string output, string preferredAbi = "auto")
    {
        preferredAbi = NormalizePreferredAbi(preferredAbi);
        string taskName = task[(task.LastIndexOf(':') + 1)..];
        string variant = taskName.StartsWith("assemble", StringComparison.OrdinalIgnoreCase) ? taskName["assemble".Length..] : string.Empty;
        string normalizedVariant = Normalize(variant);
        var matches = new List<string>();
        foreach (string file in Directory.EnumerateFiles(projectDirectory, "*.apk", SearchOption.AllDirectories)) {
            string relative = Path.GetRelativePath(projectDirectory, file);
            string[] parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            int outputs = -1;
            for (int i = 0; i + 2 < parts.Length; i++) {
                if (parts[i].Equals("build", StringComparison.OrdinalIgnoreCase) &&
                    parts[i + 1].Equals("outputs", StringComparison.OrdinalIgnoreCase) &&
                    parts[i + 2].Equals("apk", StringComparison.OrdinalIgnoreCase)) { outputs = i + 3; break; }
            }
            if (outputs < 0) continue;
            string outputVariant = Normalize(string.Concat(parts.Skip(outputs).Take(parts.Length - outputs - 1)));
            if (outputVariant.Equals(normalizedVariant, StringComparison.Ordinal)) matches.Add(file);
        }

        var compatible = new List<(string Path, string[] Abis)>();
        foreach (string file in matches) {
            string[] abis = ApkAbi.Read(file);
            bool isCompatible = preferredAbi == AutoAbi
                ? ApkAbi.IsCompatible(abis, supportedAbis)
                : abis.Length == 0 || supportedAbis.Contains(preferredAbi, StringComparer.Ordinal) && abis.Contains(preferredAbi, StringComparer.Ordinal);
            if (isCompatible) compatible.Add((file, abis));
        }
        BuildArtifact Artifact((string Path, string[] Abis) candidate) => new(candidate.Path, ApkAbi.Describe(candidate.Abis), output);

        if (preferredAbi != AutoAbi) {
            var matchingAbi = compatible.Where(x => x.Abis.Contains(preferredAbi, StringComparer.Ordinal)).ToArray();
            if (matchingAbi.Length == 1) return Artifact(matchingAbi[0]);
            if (matchingAbi.Length > 1)
                throw new AppFault("APK_AMBIGUOUS", $"找到多个 {preferredAbi} APK，无法安全判断目标包。请调整构建任务以只生成一个安装包。");
            var neutral = compatible.Where(x => x.Abis.Length == 0).ToArray();
            if (neutral.Length == 1) return Artifact(neutral[0]);
            if (neutral.Length > 1)
                throw new AppFault("APK_AMBIGUOUS", "找到多个无原生库 APK，无法安全判断目标包。请调整构建任务以只生成一个安装包。");
        }
        else {
            var universal = compatible.Where(x => x.Abis.Length == 0 || x.Abis.Length > 1 ||
                UniversalApkPattern.IsMatch(Path.GetFileName(x.Path))).ToArray();
            if (universal.Length == 1) return Artifact(universal[0]);
            if (universal.Length > 1)
                throw new AppFault("APK_AMBIGUOUS", "找到多个通用 APK，请调整构建任务以只生成一个安装包。");
        }

        foreach (string abi in supportedAbis.Distinct(StringComparer.Ordinal)) {
            var matching = compatible.Where(x => x.Abis.Contains(abi)).ToArray();
            if (matching.Length == 1) return Artifact(matching[0]);
            if (matching.Length > 1) throw new AppFault("APK_AMBIGUOUS", $"找到多个 {abi} APK，无法安全判断目标包。请调整构建任务以只生成一个安装包。");
        }
        if (matches.Count == 0) throw new AppFault("APK_NOT_FOUND", "构建成功，但没有找到与该 assemble 任务对应的 APK。");
        if (compatible.Count == 0) {
            string target = preferredAbi == AutoAbi
                ? $"安卓支持 {string.Join(", ", supportedAbis)}"
                : $"指定架构 {preferredAbi}";
            throw new AppFault("APK_ABI_UNSUPPORTED", $"构建产物与目标架构不兼容；{target}。");
        }
        throw new AppFault("APK_AMBIGUOUS", $"找到 {compatible.Count} 个可安装 APK，无法安全判断目标包。请选用只生成单个 APK 的 assemble 任务。");
    }

    private static string NormalizePreferredAbi(string? preferredAbi)
    {
        string normalized = (preferredAbi ?? string.Empty).Trim().ToLowerInvariant();
        if (!PreferredAbis.Contains(normalized))
            throw new AppFault("INVALID_ABI", "构建架构仅支持 auto、x86_64、arm64-v8a、x86 或 armeabi-v7a。");
        return normalized;
    }

    private static string DecodeJavaProperty(string value) => value.Replace("\\:", ":", StringComparison.Ordinal)
        .Replace("\\\\", "\\", StringComparison.Ordinal).Replace("\\ ", " ", StringComparison.Ordinal).Trim();

    private static string Normalize(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    private static string JoinOutput(string output, string error) => string.Join(Environment.NewLine,
        new[] { output.Trim(), error.Trim() }.Where(x => x.Length > 0));
    private static string Tail(string output) => output.Length <= 16000 ? output : "…\n" + output[^16000..];
}
