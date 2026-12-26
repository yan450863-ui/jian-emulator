using System.Diagnostics;

namespace AiAndroid.Core;

public sealed partial class DeviceManager
{
    // Queue the stop before publishing the next session. Old input, builds and
    // queued wakes are cancelled. A new Start immediately after Stop waits for cleanup.
    private sealed class DeviceLease(Device device, CancellationTokenSource? superseded = null) : IDisposable
    {
        public void Dispose() { device.ActiveToken = default; superseded?.Dispose(); device.Gate.Release(); }
    }

    private static async Task<DeviceLease> EnterAsync(Device d)
    {
        CancellationToken token;
        Task wait;
        lock (d.QueueLock) {
            if (d.Resetting) throw new AppFault("RESET_IN_PROGRESS", "正在重置此实例，请稍后重试。");
            token = d.Session.Token;
            wait = d.Gate.WaitAsync(token);
        }
        await wait;
        if (token.IsCancellationRequested) { d.Gate.Release(); throw new OperationCanceledException(token); }
        d.ActiveToken = token;
        return new DeviceLease(d);
    }

    // A freeze is a lifecycle boundary. Cancel work that was queued before the
    // freeze request so an old wake or input cannot resume the VM afterwards.
    private static async Task<DeviceLease> EnterExclusiveAsync(Device d)
    {
        Task wait;
        CancellationTokenSource previous;
        lock (d.QueueLock) {
            if (d.Resetting) throw new AppFault("RESET_IN_PROGRESS", "正在重置此实例，请稍后重试。");
            wait = d.Gate.WaitAsync();
            previous = d.Session;
            d.Session = new();
        }
        var cancellation = previous.CancelAsync();
        try {
            await wait.ConfigureAwait(false);
            await cancellation.ConfigureAwait(false);
            d.ActiveToken = d.Session.Token;
            return new DeviceLease(d, previous);
        } catch {
            previous.Dispose();
            if (wait.IsCompleted) d.Gate.Release();
            throw;
        }
    }

    public async Task StopAsync(Device d, bool ai = false, bool forExit = false)
    {
        var sw = Stopwatch.StartNew();
        Task wait;
        CancellationTokenSource previous;
        lock (d.QueueLock) {
            if (!forExit) RequireControl(d, ai);
            if (d.Resetting) throw new AppFault("RESET_IN_PROGRESS", "请等此实例重置完成后再关闭。");
            wait = d.Gate.WaitAsync();
            previous = d.Session;
            d.Session = new();
        }
        var cancellation = previous.CancelAsync();
        await wait.ConfigureAwait(false);
        try {
            await cancellation.ConfigureAwait(false);
            await Task.Run(async () => {
                // A lost launcher can leave a live QEMU behind.
                if (RecoverEngine(d)) Notify(d);
                // Closing an already frozen window must not throw away the saved session.
                if (d.State == DeviceState.Frozen && !HasOwnedProcess(d) && d.Launcher == null) return;
                Stage(d, "关闭 · 同步磁盘");
                d.KeepAwakeUntil = null;
                if (HasOwnedProcess(d) && d.Connection != null && d.State == DeviceState.Running) {
                    try { await AdbAsync(d, ["shell", "sync"], 1); }
                    catch (Exception ex) { Log(d, "sync: " + ex.Message); }
                }
                Stage(d, "关闭 · 等待虚拟机退出");
                await ReleaseVmAsync(d);
                d.ConnectionError = null; d.HealthFailures = 0; d.LastHealthCheck = default;
                if (d.PendingSnapshot != null) {
                    RecoverPending(d);
                    if (d.State == DeviceState.Frozen) { d.Error = null; Notify(d); return; }
                }
                d.RestoreSnapshotOnStart = false;
                d.State = DeviceState.Stopped;
                d.EngineMemoryMb = null;
                d.Error = null;
                Notify(d);
                Log(d, $"AI_ANDROID_STOP elapsedMs={sw.ElapsedMilliseconds}");
            }).ConfigureAwait(false);
        } catch (Exception ex) {
            d.Error = "关闭失败：" + ex.Message; throw;
        } finally { previous.Dispose(); d.Stage = null; d.Gate.Release(); Changed?.Invoke(d); }
    }

    private static async Task<bool> WaitExitedAsync(Process p, int milliseconds)
    {
        using var limit = new CancellationTokenSource(milliseconds);
        try { await p.WaitForExitAsync(limit.Token); return true; }
        catch (OperationCanceledException) { return p.HasExited; }
    }

    private async Task ReleaseVmAsync(Device d, bool freezing = false)
    {
        // The launcher and the VM are different Windows processes. Before gRPC
        // discovery only the launcher PID is known, so stop its verified tree.
        using var process = OwnedProcess(d);
        if (process != null) {
            bool launcher = process.ProcessName.Equals("emulator", StringComparison.OrdinalIgnoreCase);
            if (d.IsHarmony) await QuitHarmonyAsync(d, process);
            else if (!launcher && d.Connection != null) {
                // Observe the shutdown request before waiting for QEMU. The RPC
                // acknowledgement only schedules shutdown, so the process wait
                // below is still required for disk and snapshot cleanup.
                try { await d.Connection.ShutdownAsync(); }
                catch (Exception ex) { Log(d, "shutdown: " + ex.Message); }
                int waitMs = Math.Clamp(6000 + Math.Max(d.MemoryMb, d.EngineMemoryMb ?? 0) * 2, 9000, 22000);
                if (!await WaitExitedAsync(process, waitMs) && freezing) {
                    Log(d, $"AI_ANDROID_FREEZE_PENDING pid={process.Id} timeoutMs={waitMs}");
                    throw new AppFault("FREEZE_PENDING", "快照已写入，仍在等待进程退出。可继续等待，或点关闭完成退出。");
                }
            }
            if (!process.HasExited) {
                if (freezing) throw new AppFault("FREEZE_PENDING", "正在等待引擎退出，请稍后查看。");
                d.Notice = "引擎未及时响应，已请求强制关闭。请在下次启动后检查数据。";
                Log(d, $"AI_ANDROID_FORCE_EXIT pid={process.Id} launcher={launcher}");
                try { process.Kill(entireProcessTree: launcher); } catch (Exception) when (process.HasExited) { }
                if (!await WaitExitedAsync(process, 2500)) throw new AppFault("CLOSE_FAILED", "安卓进程仍在运行，请再次关闭。");
            }
            if (!launcher && d.PendingSnapshot != null && process.HasExited) d.PendingExitCode = process.ExitCode;
        }
        d.Connection?.Dispose(); d.Connection = null;
        d.ProcessId = null; d.ProcessStartedAt = null;
        // A launcher can linger long after the AVD lock has been released.
        using var parent = d.Launcher; d.Launcher = null;
        if (parent != null && !d.Resetting && !await WaitExitedAsync(parent, 150)) {
            try { parent.Kill(); } catch (Exception) when (parent.HasExited) { }
            await WaitExitedAsync(parent, 500);
        }
    }

    private void ResetDisconnected(Device d)
    {
        d.Connection?.Dispose(); d.Connection = null;
        d.ProcessId = null; d.ProcessStartedAt = null;
        d.Launcher?.Dispose(); d.Launcher = null;
        d.LastHealthCheck = default; d.ConnectionError = null; d.HealthFailures = 0;
        d.RecoveredAt = null;
        d.State = d.Snapshot != null && d.RestoreSnapshotOnStart ? DeviceState.Frozen : DeviceState.Stopped;
        d.EngineMemoryMb = ReadEngineMemory(d);
    }

    private async Task StartLockedAsync(Device d, bool rollback = false)
    {
        var ct = d.ActiveToken;
        ct.ThrowIfCancellationRequested();
        if (RecoverEngine(d)) Notify(d);
        if (d.PendingSnapshot != null) {
            if (HasOwnedProcess(d)) throw new AppFault("FREEZE_PENDING", "冻结尚未完成，请等待进程退出或点关闭。");
            if (PortsBusy(d)) { d.PortConflict = true; d.Error = PortConflict(d).Message; Notify(d); throw PortConflict(d); }
            RecoverPending(d); ResetDisconnected(d); Notify(d);
        }
        if (d.State == DeviceState.Running && HasOwnedProcess(d)) {
            if (d.HealthFailures == 0 && d.LastHealthCheck != default && (d.IsHarmony || d.Connection != null)) return;
            Stage(d, "正在重新连接");
            try { await ProbeAsync(d, true); }
            finally { Stage(d, null); }
            return;
        }
        d.Booting = true;
        if (d.Notice is "GPU 启动失败，本次已切换到软件兼容模式。" or "已关机，下次从磁盘启动。" ||
            d.Notice?.StartsWith("原控制端口 ", StringComparison.Ordinal) == true) d.Notice = null;
        try {
            d.Error = null; d.PortConflict = false;
            Stage(d, d.IsHarmony ? "启动 · 准备系统镜像" : d.RestoreSnapshotOnStart && d.Snapshot != null ? "恢复 · 检查快照" : "启动 · 准备虚拟机");
            if (d.IsHarmony) { await BootHarmonyAsync(d, ct); return; }
            if (HasOwnedProcess(d)) {
                throw new AppFault("INSTANCE_UNRESPONSIVE", "安卓无响应，请关闭后重新启动。");
            }
            ResetDisconnected(d);
            var watch = Stopwatch.StartNew();
            bool failedHostRestore = false;
            if (d.RestoreSnapshotOnStart && d.Snapshot != null) {
                try {
                    await BootAsync(d, true, watch, ct);
                    return;
                } catch (Exception ex) when (!rollback && !ct.IsCancellationRequested &&
                    d.State != DeviceState.Running && (d.Connection != null || ex is AppFault { Code: "SNAPSHOT_INCOMPATIBLE" or "INVALID_GRAPHICS" } ||
                     d.SnapshotGraphicsMode == "host" && IsBootFailure(ex))) {
                    failedHostRestore = d.SnapshotGraphicsMode == "host";
                    d.Notice = "未能恢复快照，已改为从磁盘启动。" + ex.Message;
                    Stage(d, "恢复失败 · 正在从磁盘启动");
                    Log(d, $"AI_ANDROID_RESTORE_FALLBACK elapsedMs={watch.ElapsedMilliseconds} reason={ex.Message}");
                    await ReleaseVmAsync(d);
                    ct.ThrowIfCancellationRequested();
                    d.RestoreSnapshotOnStart = false;
                    d.State = DeviceState.Stopped;
                    Save();
                }
            }
            if (failedHostRestore && d.Renderer == "auto") d.AutoGpuFailed = true;
            bool useHost = !failedHostRestore && (d.Renderer == "host" || d.Renderer == "auto" && !d.AutoGpuFailed);
            try { await BootAsync(d, false, watch, ct, useHost); }
            catch (Exception ex) when (useHost && !ct.IsCancellationRequested && IsBootFailure(ex)) {
                Log(d, $"AI_ANDROID_GPU_FALLBACK reason={ex.Message}");
                Stage(d, "GPU 启动失败 · 切换软件渲染");
                await ReleaseVmAsync(d);
                ct.ThrowIfCancellationRequested();
                if (d.Renderer == "auto") d.AutoGpuFailed = true;
                d.Notice = "GPU 启动失败，本次已切换到软件兼容模式。";
                await BootAsync(d, false, watch, ct);
            }
        } catch (Exception ex) {
            if (!ct.IsCancellationRequested) {
                if (ex is AppFault { Code: "PORT_IN_USE" }) d.PortConflict = true;
                if (!d.IsHarmony && !HasOwnedProcess(d)) d.WatchEngineUntil = DateTimeOffset.UtcNow.AddSeconds(30);
                Log(d, $"AI_ANDROID_START_FAILED stage={d.Stage} reason={ex.Message}");
            }
            // StopAsync owns teardown after cancellation. A boot error must not
            // leave a half-booted process that the next Start would mistake for ready.
            if (!ct.IsCancellationRequested && d.State != DeviceState.Running) await ReleaseVmAsync(d);
            if (!ct.IsCancellationRequested && !HasOwnedProcess(d)) ResetDisconnected(d);
            d.Error = ct.IsCancellationRequested ? null : ex.Message;
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw;
        } finally { d.Booting = false; d.Stage = null; Notify(d); }
    }

    private async Task ConnectAdbAsync(Device d, CancellationToken ct)
    {
        await ProcessRunner.RunAsync(AdbPath, ["-P", AdbPort.ToString(), "connect", $"127.0.0.1:{d.ConsolePort + 1}"], EnvironmentForTools(), 3, ct);
    }

    private static bool IsBootFailure(Exception ex) => ex is AppFault { Code: "BOOT_FAILED" or "BOOT_TIMEOUT" or "ENGINE_TIMEOUT" };

    // Never rewrite display hardware while loading a frozen session.
    private void ApplyColdDisplay(Device d)
    {
        var path = Path.Combine(DevicePath(d), "config.ini");
        var lines = File.ReadAllLines(path).ToList();
        bool changed = false;
        void Set(string key, string value) {
            int index = lines.FindIndex(line => line.StartsWith(key + "=", StringComparison.Ordinal));
            string setting = key + "=" + value;
            if (index < 0) lines.Add(setting);
            else if (lines[index] != setting) lines[index] = setting;
            else return;
            changed = true;
        }
        Set("hw.gpu.mode", d.GraphicsMode);
        Set("hw.lcd.vsync", d.FrameLimit.ToString());
        if (!changed) return;
        File.WriteAllLines(path + ".new", lines);
        File.Move(path + ".new", path, true);
    }

    private async Task BootAsync(Device d, bool load, Stopwatch watch, CancellationToken ct, bool useHost = false)
    {
        string directory = Path.Combine(DevicePath(d), "snapshots", d.Snapshot ?? "");
        if (load) {
            try { d.SnapshotGraphicsMode = ValidateSavedSession(d, d.Snapshot!); }
            catch (Exception ex) when (ex is AppFault or IOException or UnauthorizedAccessException) {
                throw new AppFault("SNAPSHOT_INCOMPATIBLE", ex.Message);
            }
        }
        Stage(d, load ? "恢复 · 加载保存的现场" : "启动 · 从磁盘开机");
        d.GraphicsMode = load ? d.SnapshotGraphicsMode : useHost ? "host" : "swiftshader";
        if (d.GraphicsMode is not ("host" or "swiftshader")) throw new AppFault("INVALID_GRAPHICS", "快照图形模式无效。");
        var ports = Stopwatch.StartNew();
        while (PortsBusy(d)) {
            if (RecoverEngine(d)) { await ProbeAsync(d, true); return; }
            if (ports.ElapsedMilliseconds >= 2500) throw PortConflict(d);
            await Task.Delay(100, ct);
        }
        // Serialize only capacity reservation and launch. Other VMs can boot in parallel.
        await bootGate.WaitAsync(ct);
        try {
            if (List().Count(x => x.Id != d.Id && HasOwnedProcess(x)) >= 3)
                throw new AppFault("CAPACITY_REACHED", "最多同时运行 3 个实例，请先冻结一个实例。");
            if (!load) ApplyColdDisplay(d);
            do { d.GrpcPort = FreePort(); } while (List().Any(x => x != d && x.GrpcPort == d.GrpcPort));
            d.Error = null;
            Log(d, $"AI_ANDROID_START mode={d.GraphicsMode} restore={load} snapshot={(load ? d.Snapshot : "none")}");
            d.WatchEngineUntil = DateTimeOffset.UtcNow.AddSeconds(30);
            var args = new List<string> { "-avd", d.Id, "-ports", $"{d.ConsolePort},{d.ConsolePort + 1}",
                "-grpc", d.GrpcPort.ToString(), "-grpc-use-token", "-no-window", "-no-snapshot-save",
                "-gpu", d.GraphicsMode, "-feature", "-Vulkan", "-no-boot-anim", "-no-metrics",
                "-crash-report-mode", "disabled", "-memory", d.MemoryMb.ToString() };
            if (load) { args.Add("-snapshot"); args.Add(d.Snapshot!); args.Add("-force-snapshot-load"); } else args.Add("-no-snapshot-load");
            ct.ThrowIfCancellationRequested();
            var process = Process.Start(ProcessRunner.Info(Path.Combine(RuntimeRoot, "emulator", "emulator.exe"), args, EnvironmentForTools(), NativeRoot))!;
            d.ProcessId = process.Id; d.ProcessStartedAt = process.StartTime.ToUniversalTime();
            d.Launcher = Process.GetProcessById(process.Id);
            process.OutputDataReceived += (_, e) => { if (e.Data != null) Log(d, e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) Log(d, e.Data); };
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            _ = RecordExitAsync(d, process, "launcher");
            Save();
        } finally { bootGate.Release(); }
        var discoveryTimer = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(load ? 18 : 75));
        var token = limit.Token;
        string? last = null;
        string bootFile = Path.Combine(directory, "ai-android-boot-id.txt");
        string? expectedBoot = load && File.Exists(bootFile) ? File.ReadAllText(bootFile).Trim() : null;
        bool connected = false, adbReady = false;
        try {
            // Start the dedicated ADB service concurrently with emulator initialization.
            if (PortFree(AdbPort)) {
                try { await ProcessRunner.RunAsync(AdbPath, ["-P", AdbPort.ToString(), "start-server"], EnvironmentForTools(), 8, token); }
                catch (AppFault ex) { Log(d, "adb server: " + ex.Message); }
            }
            while (true) {
                token.ThrowIfCancellationRequested();
                try {
                    if (d.Connection == null) {
                        var discovered = DiscoverConnection(d);
                        Process actual;
                        try {
                            actual = Process.GetProcessById(discovered.pid);
                            if (actual.HasExited || actual.StartTime.ToUniversalTime() != discovered.started) {
                                actual.Dispose();
                                throw new AppFault("GRPC_NOT_READY", "引擎进程正在切换。");
                            }
                        } catch { discovered.connection.Dispose(); throw; }
                        d.Connection = discovered.connection;
                        d.ProcessId = actual.Id; d.ProcessStartedAt = discovered.started; Save();
                        _ = RecordExitAsync(d, actual, "qemu");
                        Stage(d, load ? "恢复 · 检查连接与画面" : "启动 · 等待系统和画面就绪");
                        Log(d, $"AI_ANDROID_DISCOVER elapsedMs={watch.ElapsedMilliseconds} pid={d.ProcessId}");
                    }
                    if (!connected) { await ConnectAdbAsync(d, token); connected = true; }
                    var probe = await AdbAsync(d, ["shell", "getprop sys.boot_completed; getprop sys.user.0.ce_available; cat /proc/sys/kernel/random/boot_id"], 3, token);
                    if (!adbReady) {
                        Log(d, $"AI_ANDROID_ADB elapsedMs={watch.ElapsedMilliseconds}"); adbReady = true;
                        if (!load) {
                            // First boot may spend over a minute preparing the user profile after ADB comes online.
                            limit.CancelAfter(TimeSpan.FromSeconds(105));
                            Stage(d, "启动 · 正在初始化安卓用户环境");
                        }
                    }
                    last = "ADB 已连接，等待系统启动、用户存储和画面就绪。";
                    var lines = probe.Output.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (lines is ["1", "true", var bootId]) {
                        if (expectedBoot != null && bootId != expectedBoot) {
                            // The engine itself took the disk-boot path. Keep this usable VM.
                            d.Notice = "引擎已从磁盘重新开机，未恢复原内存现场。";
                            Log(d, "AI_ANDROID_RESTORE_FALLBACK engine=disk");
                            load = false;
                        }
                        var image = await d.Connection.PreviewAsync(128, 284, token);
                        if (!image.Image_.IsEmpty) break;
                    }
                } catch (Exception ex) when (!token.IsCancellationRequested) {
                    last = ex.Message;
                    if (ex is AppFault { Code: "ADB_FAILED" or "COMMAND_TIMEOUT" }) connected = false;
                }
                // Immediately after Process.Start the launcher module can be unavailable.
                // Give the child time to register even if the launcher exited early.
                if (!HasOwnedProcess(d) && (d.Connection != null ||
                    d.Launcher?.HasExited != false && discoveryTimer.Elapsed.TotalSeconds >= 3))
                    throw new AppFault("BOOT_FAILED", "安卓进程已退出，详见实例日志。" + last);
                if (d.Connection == null && discoveryTimer.Elapsed.TotalSeconds > 10)
                    throw new AppFault("ENGINE_TIMEOUT", "安卓引擎未响应，已取消启动，可直接重试。");
                await Task.Delay(250, token);
            }
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            throw new AppFault("BOOT_TIMEOUT", "安卓启动超时。" + last);
        }
        ct.ThrowIfCancellationRequested();
        // After the first successful boot the live disk is authoritative. Never
        // roll back to the old snapshot on an unexpected process exit.
        d.RestoreSnapshotOnStart = false;
        d.LastResumeSeconds = watch.Elapsed.TotalSeconds;
        d.LastHealthCheck = d.LastActivity = DateTimeOffset.UtcNow;
        d.HealthFailures = 0; d.ConnectionError = null;
        d.State = DeviceState.Running;
        d.EngineMemoryMb = ReadEngineMemory(d);
        Log(d, $"AI_ANDROID_READY restored={load} elapsedMs={watch.ElapsedMilliseconds}");
    }
}
