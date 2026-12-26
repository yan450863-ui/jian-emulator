using System.Diagnostics;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AiAndroid.Core;

public sealed partial class DeviceManager
{
    private static string LocalTools => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiAndroid");
    private static string HarmonyQemu => Path.Combine(LocalTools, "openharmony-runtime", "qemu", "qemu-system-x86_64.exe");
    private static string Hdc => Path.Combine(LocalTools, "openharmony-sdk", "toolchains", "hdc.exe");
    private string HarmonyImages => Path.Combine(RuntimeRoot, "openharmony", "image", "images");
    private static readonly string[] Partitions = ["updater", "system", "vendor", "sys_prod", "chip_prod", "userdata"];
    private static string Target(Device d) => $"127.0.0.1:{d.ConsolePort}";

    private void RequireHarmonyRuntime()
    {
        foreach (string file in Partitions.Select(p => Path.Combine(HarmonyImages, p + ".img"))
            .Concat([HarmonyQemu, Hdc, Path.Combine(HarmonyImages, "bzImage"), Path.Combine(HarmonyImages, "ramdisk.img")]))
            if (!File.Exists(file)) throw new AppFault("RUNTIME_MISSING", "OpenHarmony 7.0 缺少文件：" + file);
    }

    private async Task BootHarmonyAsync(Device d, CancellationToken ct)
    {
        RequireHarmonyRuntime();
        string dir = DevicePath(d);
        // Relative drive names keep non-ASCII workspace paths out of QEMU's arguments.
        if (!HasOwnedProcess(d)) {
            d.State = DeviceState.Stopped;
            var args = new List<string> { "-machine", "q35", "-global", "ICH9-LPC.disable_s3=1", "-global", "ICH9-LPC.disable_s4=1",
                "-accel", "whpx,kernel-irqchip=off", "-cpu", "max", "-smp", d.Cores.ToString(), "-m", d.MemoryMb.ToString(),
                "-kernel", "bzImage", "-initrd", "ramdisk.img", "-device", $"virtio-gpu-pci,xres={d.Width},yres={d.Height}",
                "-display", "none", "-serial", "null", "-audiodev", "none,id=ohos_audio", "-device", "ES1370,audiodev=ohos_audio",
                "-uuid", $"00000000-0000-4000-8000-0000{d.Id[5..]}", "-device", "virtio-rng-pci,id=rng0", "-rtc", "base=utc,clock=host",
                "-device", "virtio-multitouch-pci", "-device", "virtio-tablet-pci", "-device", "virtio-keyboard-pci",
                "-netdev", $"user,id=net0,hostfwd=tcp:{Target(d)}-:5555", "-device", $"virtio-net-pci,netdev=net0,mac=52:54:00:{d.Id[5..7]}:{d.Id[7..9]}:{d.Id[9..11]}" };
            foreach (string file in Partitions.Select(p => p + ".img").Concat(["bzImage", "ramdisk.img"])) {
                string dest = Path.Combine(dir, file);
                if (File.Exists(dest)) continue;
                ct.ThrowIfCancellationRequested();
                await using (var source = File.OpenRead(Path.Combine(HarmonyImages, file)))
                await using (var target = File.Create(dest + ".partial"))
                    await source.CopyToAsync(target, ct);
                File.Move(dest + ".partial", dest);
            }
            foreach (string p in Partitions) args.AddRange(["-drive", $"if=none,file={p}.img,format=raw,id={p}", "-device", $"virtio-blk-pci,drive={p},serial={p}"]);
            args.AddRange(["-append", $"oemmode=rd snd-ens1370.index=0 snd-aloop.index=1 snd-aloop.id=QemuCapture snd-aloop.pcm_substreams=1 loglevel=4 buildvariant=eng developer_mode=1 console=ttyS0,115200 sn={d.Id[5..]} init=/bin/init hardware=virt root=/dev/ram0 rw ip=dhcp ohos.boot.hardware=virt ohos.required_mount.system=/dev/block/vdb@/usr@ext4@ro,barrier=1@wait,required ohos.required_mount.vendor=/dev/block/vdc@/vendor@ext4@ro,barrier=1@wait,required ohos.required_mount.sys_prod=/dev/block/vdd@/sys_prod@ext4@rw,barrier=1@wait,required ohos.required_mount.chip_prod=/dev/block/vde@/chip_prod@ext4@rw,barrier=1@wait,required ohos.required_mount.data=/dev/block/vdf@/data@f2fs@nosuid,nodev,noatime,usrquota,grpquota,prjquota@wait,required,reservedsize=104857600 ohos.boot.qemu.wifi=auto", "-qmp", $"tcp:127.0.0.1:{d.ConsolePort+1},server=on,wait=off"]);
            await bootGate.WaitAsync(ct);
            try {
                if (List().Count(HasOwnedProcess) >= 3) throw new AppFault("CAPACITY_REACHED", "最多同时运行 3 个实例。");
                if (!PortFree(d.ConsolePort) || !PortFree(d.ConsolePort+1)) throw new AppFault("PORT_UNAVAILABLE", "鸿蒙端口被占用。");
                var process = Process.Start(ProcessRunner.Info(HarmonyQemu, args, workingDirectory: dir))!;
                d.ProcessId = process.Id; d.ProcessStartedAt = process.StartTime.ToUniversalTime();
                process.ErrorDataReceived += (_, e) => { if (e.Data != null) Log(d, e.Data); };
                process.BeginErrorReadLine(); process.BeginOutputReadLine();
                _ = RecordExitAsync(d, process, "openharmony"); Save();
            } finally { bootGate.Release(); }
        }
        Stage(d, "启动 · 等待鸿蒙控制连接与画面");
        var timer = Stopwatch.StartNew();
        string last = "";
        TimeSpan? firstFrame = null;
        while (timer.Elapsed.TotalSeconds < 100) {
            await Task.Delay(1200, ct);
            if (!HasOwnedProcess(d)) break;
            try {
                if (firstFrame == null) await ProcessRunner.RunAsync(Hdc, ["tconn", Target(d)], timeoutSeconds: 4, ct: ct);
                if ((await HdcAsync(d, ["shell", "param get bootevent.boot.completed"], 4)).Trim() != "true") continue;
                var png = await CaptureLockedAsync(d);
                // The guest can report boot completed while SceneBoard still returns a blank PNG.
                firstFrame ??= timer.Elapsed;
                if (png.Length < 12000L * d.Width * d.Height / 400000 && timer.Elapsed - firstFrame.Value < TimeSpan.FromSeconds(45)) continue;
                d.State = DeviceState.Running; d.LastHealthCheck = d.LastActivity = DateTimeOffset.UtcNow;
                d.EngineMemoryMb = d.MemoryMb;
                d.ConnectionError = null; d.HealthFailures = 0; d.Error = null; return;
            } catch (Exception ex) when (!ct.IsCancellationRequested) { last = ex.Message; }
        }
        throw new AppFault("BOOT_FAILED", "OpenHarmony 未就绪，请检查实例日志。" + last);
    }

    private async Task QuitHarmonyAsync(Device d, Process process)
    {
        try { await ProcessRunner.RunAsync(Hdc, ["-t", Target(d), "shell", "sync"], timeoutSeconds: 3); }
        catch (Exception ex) { Log(d, ex.Message); }
        try {
            using var timeout = new CancellationTokenSource(2500);
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", d.ConsolePort + 1, timeout.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            await reader.ReadLineAsync(timeout.Token);
            await writer.WriteLineAsync("{\"execute\":\"qmp_capabilities\"}");
            await reader.ReadLineAsync(timeout.Token);
            await writer.WriteLineAsync("{\"execute\":\"quit\"}");
            await WaitExitedAsync(process, 3500);
        } catch (Exception ex) { Log(d, "QMP: " + ex.Message); }
    }

    private static async Task ReconnectHarmonyAsync(Device d)
    {
        var r = await ProcessRunner.RunAsync(Hdc, ["tconn", Target(d)], timeoutSeconds: 4, ct: d.ActiveToken);
        if (r.ExitCode != 0 || r.Output.Contains("[Fail]", StringComparison.OrdinalIgnoreCase))
            throw new AppFault("HDC_NOT_READY", (r.Error + r.Output).Trim());
    }

    private static async Task<string> HdcAsync(Device d, string[] command, int seconds = 10)
    {
        for (int attempt = 0; ; attempt++) {
            try {
                var r = await ProcessRunner.RunAsync(Hdc, ["-t", Target(d), ..command], timeoutSeconds: seconds, ct: d.ActiveToken);
                if (r.ExitCode != 0 || r.Output.Contains("[Fail]", StringComparison.OrdinalIgnoreCase))
                    throw new AppFault("HDC_FAILED", (r.Error + r.Output).Trim());
                return r.Output;
            } catch (AppFault ex) when (attempt == 0 && ex.Code == "HDC_FAILED" &&
                ex.Message.Contains("Not match target", StringComparison.OrdinalIgnoreCase)) {
                // hdc keeps a separate client/server connection. Reconnect once when
                // the server lost this target, then retry the read-only or control call.
                await ReconnectHarmonyAsync(d);
            }
        }
    }

    public async Task<byte[]?> HarmonyPreviewAsync(Device d, CancellationToken ct)
    {
        if (!d.IsHarmony || !await d.Gate.WaitAsync(0, ct)) return null;
        using var lease = new DeviceLease(d);
        if (d.State != DeviceState.Running) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, d.Session.Token);
        d.ActiveToken = linked.Token;
        return await CaptureLockedAsync(d);
    }

    private static async Task<byte[]> CaptureLockedAsync(Device d)
    {
        if (!d.IsHarmony) return await d.Connection!.ScreenshotAsync(d.ActiveToken);
        string data = await HdcAsync(d, ["shell", "rm -f /data/local/tmp/jian.png; uitest screenCap -p /data/local/tmp/jian.png >/dev/null && base64 /data/local/tmp/jian.png"]);
        if (!data.TrimStart().StartsWith("iVBOR")) throw new AppFault("SCREEN_NOT_READY", "OpenHarmony 截图尚未就绪。" + data[..Math.Min(data.Length, 120)]);
        return Convert.FromBase64String(data);
    }

    private static Task<string> HarmonyInputAsync(Device d, JsonObject a)
    {
        int Coord(string key) => Number(a, key, -1) is >= 0 and <= 4096 and var n ? n : throw new AppFault("INVALID_COORDINATES", "请使用截图像素坐标。");
        string cmd = Text(a, "kind", "tap") switch {
            "tap" => $"click {Coord("x")} {Coord("y")}",
            "longPress" => $"longClick {Coord("x")} {Coord("y")}",
            "swipe" => $"swipe {Coord("x")} {Coord("y")} {Coord("endX")} {Coord("endY")}",
            "key" => "keyEvent " + (Number(a, "keyCode", 4) switch { 3 => "Home", 4 => "Back", 26 => "Power", _ => throw new AppFault("UNSUPPORTED", "仅支持主页、返回和电源键。") }),
            "text" => "text '" + Text(a, "text").Replace("'", "'\"'\"'") + "'",
            _ => throw new AppFault("UNSUPPORTED", "OpenHarmony 暂不支持此操作。")
        };
        return HdcAsync(d, ["shell", "uitest uiInput " + cmd]);
    }

    private static string? ReadHapEntry(ZipArchive archive, string name)
    {
        var entry = archive.Entries.FirstOrDefault(e => e.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (entry == null || entry.Length > 4 * 1024 * 1024) return null;
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static string? JsonString(string text, string key)
    {
        var match = Regex.Match(text, $"\\\"{Regex.Escape(key)}\\\"\\s*:\\s*\\\"(?<value>(?:\\\\.|[^\\\"])*)\\\"",
            RegexOptions.Singleline);
        return match.Success ? Regex.Unescape(match.Groups["value"].Value) : null;
    }

    internal static (string BundleName, string AbilityName)? ReadHapLaunchTarget(string path)
    {
        try {
            using var archive = ZipFile.OpenRead(path);
            string combined = string.Join('\n', archive.Entries
                .Where(e => e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                            e.FullName.EndsWith(".json5", StringComparison.OrdinalIgnoreCase))
                .Select(e => ReadHapEntry(archive, e.FullName) ?? ""));
            string? bundle = JsonString(combined, "bundleName");
            string? ability = JsonString(combined, "mainElement");
            if (ability == null) {
                var abilities = Regex.Match(combined, @"""abilities""\s*:\s*\[\s*\{(?<body>.*?)\}", RegexOptions.Singleline);
                if (abilities.Success) ability = JsonString(abilities.Groups["body"].Value, "name");
            }
            if (bundle is not { Length: > 0 } || ability is not { Length: > 0 }) return null;
            return (bundle, ability);
        } catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return null; }
    }

    internal static object CheckHap(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !path.EndsWith(".hap", StringComparison.OrdinalIgnoreCase))
            throw new AppFault("INVALID_HAP", "请选择本机 HAP 安装包的绝对路径。");
        var target = ReadHapLaunchTarget(path) ?? throw new AppFault("HAP_METADATA_MISSING", "HAP 中缺少可识别的 bundleName 或 Ability。安装后可用 start_app 传 bundle/Ability 启动。");
        var info = new FileInfo(path);
        return new { path = Path.GetFullPath(path), packageName = target.BundleName + "/" + target.AbilityName,
            bundleName = target.BundleName, abilityName = target.AbilityName, fileBytes = info.Length, format = "hap" };
    }

    private static string HarmonyRemote(JsonObject args, string action)
    {
        string local = Path.GetFullPath(Text(args, "localPath"));
        string remote = Text(args, "remotePath");
        if (remote.Length == 0 && action == "push") remote = "/sdcard/Download/" + Path.GetFileName(local);
        if (!(remote.StartsWith("/sdcard/", StringComparison.Ordinal) || remote.StartsWith("/data/local/tmp/", StringComparison.Ordinal)) ||
            remote.Contains("..", StringComparison.Ordinal) || !Regex.IsMatch(remote, @"^/(?:sdcard|data/local/tmp)/[\p{L}\p{N} _./()\-]+$"))
            throw new AppFault("INVALID_REMOTE_PATH", "鸿蒙文件传输仅支持 /sdcard/ 或 /data/local/tmp/ 下的普通路径。");
        if (action == "push" && !File.Exists(local)) throw new AppFault("FILE_MISSING", "本地文件不存在。");
        if (action == "pull" && File.Exists(local)) throw new AppFault("FILE_EXISTS", "目标文件已存在，请选择其他文件名。");
        return remote;
    }

    private async Task<string> HarmonyTransferAsync(Device d, string action, JsonObject args)
    {
        string local = Path.GetFullPath(Text(args, "localPath"));
        string remote = HarmonyRemote(args, action);
        Directory.CreateDirectory(TransferRoot);
        string staging = Path.Combine(TransferRoot, Guid.NewGuid().ToString("N"));
        try {
            if (action == "push") File.Copy(local, staging);
            string result = await HdcAsync(d, action == "push"
                ? ["file", "send", staging, remote]
                : ["file", "recv", remote, staging], 180);
            if (action == "pull") File.Copy(staging, local, false);
            return result;
        } finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    private async Task<object> HarmonyToolAsync(Device d, string action, JsonObject args)
    {
        if (action == "logs") return await HdcAsync(d, ["shell", $"hilog -z {Math.Clamp(Number(args, "lines", 200), 1, 3000)}"]);
        if (action == "start_app") {
            string[] parts = Text(args, "package").Split('/');
            if (parts.Length != 2 || parts.Any(x => !Regex.IsMatch(x, "^[a-zA-Z0-9_.]+$"))) throw new AppFault("INVALID_PACKAGE", "请填写 bundle/Ability。");
            return await HdcAsync(d, ["shell", $"aa start -b {parts[0]} -a {parts[1]}"]);
        }
        string path = Text(args, "path");
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !path.EndsWith(".hap", StringComparison.OrdinalIgnoreCase)) throw new AppFault("INVALID_HAP", "请选择本机 HAP 安装包。");
        Directory.CreateDirectory(TransferRoot);
        string staging = Path.Combine(TransferRoot, Guid.NewGuid().ToString("N") + ".hap");
        try {
            // hdc's Windows installer can mishandle Unicode source paths. Keep the
            // local staging name ASCII while preserving the caller's original path.
            File.Copy(path, staging, false);
            string result = await HdcAsync(d, ["install", "-r", staging], 120);
            if (!result.Contains("success", StringComparison.OrdinalIgnoreCase)) throw new AppFault("HAP_INSTALL_FAILED", result);
            if (action == "install_and_start") {
                var target = ReadHapLaunchTarget(path);
                if (args["package"]?.GetValue<string>() is string explicitTarget && explicitTarget.Length > 0) {
                    string[] parts = explicitTarget.Split('/');
                    if (parts.Length == 2 && parts.All(x => Regex.IsMatch(x, "^[a-zA-Z0-9_.]+$"))) target = (parts[0], parts[1]);
                }
                if (target == null) throw new AppFault("HAP_LAUNCH_TARGET_MISSING", "HAP 已安装，但无法自动识别启动页面。请用 start_app 传 bundle/Ability。");
                string launch = await HdcAsync(d, ["shell", $"aa start -b {target.Value.BundleName} -a {target.Value.AbilityName}"], 30);
                byte[] image = [];
                string foreground = "";
                var until = DateTimeOffset.UtcNow.AddSeconds(20);
                while (DateTimeOffset.UtcNow < until) {
                    d.ActiveToken.ThrowIfCancellationRequested();
                    try {
                        image = await CaptureLockedAsync(d);
                        foreground = await ForegroundLockedAsync(d);
                        if (image.Length > 1024) break;
                    } catch (AppFault) { }
                    await Task.Delay(500, d.ActiveToken);
                }
                if (image.Length <= 1024) throw new AppFault("HAP_SCREEN_NOT_READY", "HAP 已安装并启动，但暂时无法取得画面。");
                return new { installOutput = result.Trim(), launchOutput = launch.Trim(),
                    packageName = target.Value.BundleName + "/" + target.Value.AbilityName, foregroundActivity = foreground,
                    ready = true, mimeType = "image/png", imageBase64 = Convert.ToBase64String(image) };
            }
            return result;
        } finally { try { File.Delete(staging); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
