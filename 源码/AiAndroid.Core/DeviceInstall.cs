using System.Text.Json.Nodes;

namespace AiAndroid.Core;

public sealed partial class DeviceManager
{
    private static string InspectApk(Device d, string path, out string[] abis)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !Path.GetExtension(path).Equals(".apk", StringComparison.OrdinalIgnoreCase))
            throw new AppFault("APK_MISSING", "需要本机存在的 .apk 文件绝对路径。");
        abis = ApkAbi.Read(path);
        if (d.PreferredAbi != "auto" && abis.Length > 0 && !abis.Contains(d.PreferredAbi, StringComparer.Ordinal))
            throw new AppFault("APK_ABI_MISMATCH", $"该实例固定使用 {d.PreferredAbi}，所选 APK 为 {ApkAbi.Describe(abis)}。");
        return Path.GetFullPath(path);
    }

    private async Task<object> CheckInstallAsync(Device d, string? path)
    {
        var settings = GetBuildProject(d.Id);
        var check = new InstallProgress("check_install", path == null ? "build_config" : "apk", DateTimeOffset.UtcNow);
        try {
            if (path == null) {
                if (settings == null) throw MissingBuildProject();
                GradleApkBuilder.CheckBuildEnvironment(settings);
                return new { instanceId = d.Id, d.ProjectName, d.PreferredAbi, settings.ProjectDirectory, settings.Task,
                    nextAction = "核对目录和任务。若与本轮源码一致且无进行中的更新，调用 build_install。", d.LastInstall };
            }
            check = check with { ApkName = Path.GetFileName(path) };
            var apk = InspectApk(d, path, out var abis);
            if (d.SupportedAbis is { Length: > 0 }) ApkAbi.RequireCompatible(abis, d.SupportedAbis);
            check = check with { Stage = "package" };
            var packageName = await GradleApkBuilder.ReadPackageNameAsync(apk, projectDirectory: settings?.ProjectDirectory);
            return new { instanceId = d.Id, d.ProjectName, d.PreferredAbi, apkPath = apk, packageName, apkAbis = abis,
                cachedAbis = d.SupportedAbis, d.AbiCheckedAt, d.LastInstall,
                nextAction = "核对包名和架构。安装并打开用 install_and_start，仅安装用 install_apk。签名和版本由安卓安装时确认。" };
        } catch (Exception ex) { throw check.Failure(ex); }
    }

    private static AppFault MissingBuildProject() => new("BUILD_PROJECT_NOT_SET", "该实例未设置源码目录和 Gradle 任务。已有 APK 可直接调用 install_and_start。");

    // Hold one instance lease through install and launch. Keep the latest result in
    // memory so a client timeout can be investigated without repeating the request.
    private async Task<object> RunInstallAsync(Device d, bool ai, string operation, JsonObject args)
    {
        var progress = new InstallProgress(operation, "queue", DateTimeOffset.UtcNow);
        DeviceLease? lease = null;
        bool building = operation == "build_install";
        bool active = false;
        void Report(InstallProgress value) => d.LastInstall = progress = value;
        void Stage(string name) => Report(progress with { Stage = name });
        try {
            lease = await EnterAsync(d);
            progress = progress with { Stage = "control" };
            lock (sync) {
                RequireControl(d, ai);
                active = true;
                d.IsBuilding = building;
            }
            Stage(building ? "build_config" : "apk");
            if (building) Changed?.Invoke(d);
            var result = building ? await BuildAndInstallLockedAsync() : await InstallLockedAsync(Text(args, "path"), null, null);
            Report(progress with { Stage = "done", InProgress = false });
            return result;
        } catch (Exception ex) {
            var fault = progress.Failure(ex, lease != null && d.ActiveToken.IsCancellationRequested);
            if (active) Report(fault.Install!);
            throw fault;
        } finally {
            try {
                if (active) {
                    d.IsBuilding = false;
                    if (d.State == DeviceState.Running) d.LastActivity = DateTimeOffset.UtcNow;
                    if (building) Changed?.Invoke(d);
                }
            } finally { lease?.Dispose(); }
        }

        async Task<object> BuildAndInstallLockedAsync()
        {
            var settings = GetBuildProject(d.Id) ?? throw MissingBuildProject();
            settings = GradleApkBuilder.Validate(settings.ProjectDirectory, settings.Task, settings.PreferredAbi);
            var key = ProjectPaths.NormalizeRoot(settings.ProjectDirectory);
            var buildGate = buildLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            Stage("build_queue");
            await buildGate.WaitAsync(d.ActiveToken);
            try {
                string output;
                Stage("build_config");
                try {
                    output = await GradleApkBuilder.BuildAsync(settings, d.ActiveToken, GradleHome, () => {
                        buildSessions[key] = settings;
                        Stage("build");
                    });
                } catch (Exception ex) {
                    try { Report(progress with { LogPath = WriteBuildLog(d, ex.Message) }); }
                    catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning(logError.Message); }
                    throw;
                }
                Report(progress with { LogPath = WriteBuildLog(d, output), Stage = "wake" });
                await StartLockedAsync(d);
                Stage("abi");
                var supported = await ReadSupportedAbisLockedAsync(d);
                Stage("select");
                var artifact = GradleApkBuilder.SelectApk(settings.ProjectDirectory, settings.Task, supported, output, settings.PreferredAbi);
                return await InstallLockedAsync(artifact.ApkPath, settings, supported);
            } finally { buildGate.Release(); }
        }

        async Task<object> InstallLockedAsync(string path, BuildProjectSettings? settings, string[]? supported)
        {
            bool grant = building || (args["grantPermissions"]?.GetValue<bool>() ?? true);
            Report(progress with { Stage = "apk", ApkName = Path.GetFileName(path) });
            string apk = InspectApk(d, path, out var abis);
            string? package = null;
            if (operation != "install_apk") {
                Stage("package");
                package = await GradleApkBuilder.ReadPackageNameAsync(apk, d.ActiveToken, (settings ?? GetBuildProject(d.Id))?.ProjectDirectory);
                Report(progress with { PackageName = package });
            }
            if (supported == null) {
                Stage("wake");
                await StartLockedAsync(d);
                Stage("abi");
                supported = await ReadSupportedAbisLockedAsync(d);
            }
            else Stage("abi");
            ApkAbi.RequireCompatible(abis, supported);
            Stage("stage_apk");
            Directory.CreateDirectory(TransferRoot);
            string staging = Path.Combine(TransferRoot, Guid.NewGuid().ToString("N") + ".apk");
            CommandResult result;
            try {
                await using (var source = File.OpenRead(apk))
                await using (var target = File.Open(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await source.CopyToAsync(target, d.ActiveToken);
                var installArgs = new List<string> { "install", "-r", "-d" };
                if (grant) installArgs.Add("-g");
                installArgs.Add(staging);
                d.ActiveToken.ThrowIfCancellationRequested();
                Report(progress with { Stage = "install", InstallState = "unknown" });
                result = await AdbAsync(d, installArgs, 180);
                if (!result.Output.Contains("Success", StringComparison.OrdinalIgnoreCase))
                    throw new AppFault("INSTALL_FAILED", result.Output + result.Error);
                Report(progress with { InstallState = "installed" });
            } finally { try { File.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            string installOutput = result.Output.Trim();
            if (package == null) return installOutput;
            Stage("launch");
            var launched = await LaunchAndWaitLockedAsync(d, package, () => Stage("wait_foreground"));
            if (settings != null)
                return new { task = settings.Task, apkPath = apk, abi = ApkAbi.Describe(abis), preferredAbi = settings.PreferredAbi,
                    supportedAbis = supported, nativeBridge = d.NativeBridge, logPath = progress.LogPath, installOutput,
                    packageName = package, launchOutput = launched.Output, foregroundActivity = launched.Activity, ready = true };
            Stage("screenshot");
            byte[] screenshot = await d.Connection!.ScreenshotAsync(d.ActiveToken);
            return new { packageName = package, installOutput, launchOutput = launched.Output, foregroundActivity = launched.Activity,
                ready = true, mimeType = "image/png", imageBase64 = Convert.ToBase64String(screenshot) };
        }
    }
}
