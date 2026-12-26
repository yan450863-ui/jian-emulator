using System.Diagnostics;

namespace AiAndroid.Core;

public sealed partial class DeviceManager
{
    // Desktop only. Keep this device's gate across the second confirmation so that
    // a queued wake cannot replace the engine the user was asked about.
    public Task<bool> ResetAsync(Device d, Func<string, Task<bool>> confirmForce) =>
        EndSessionAsync(d, confirmForce ?? throw new ArgumentNullException(nameof(confirmForce)), powerOff: false);

    public Task PowerOffAsync(Device d) => EndSessionAsync(d, null, powerOff: true);

    private async Task<bool> EndSessionAsync(Device d, Func<string, Task<bool>>? confirmForce, bool powerOff)
    {
        Task wait;
        CancellationTokenSource previous;
        lock (d.QueueLock) {
            RequireAcceptingOperations();
            if (d.Resetting) throw new AppFault("RESET_IN_PROGRESS", "此实例已在重置或关机，请稍候。");
            if (!powerOff && (d.IsBusy || d.LastInstall?.InProgress == true))
                throw new AppFault("INSTANCE_BUSY", "请等当前启动、保存或安装完成后再重置。");
            d.Resetting = true;
            wait = d.Gate.WaitAsync();
            previous = d.Session;
            d.Session = new();
        }
        var cancellation = previous.CancelAsync();
        if (powerOff && !wait.IsCompleted) Stage(d, "强制关机 · 正在取消本机操作");
        await wait.ConfigureAwait(false);
        try {
            await cancellation.ConfigureAwait(false);
            RequireAcceptingOperations();
            if (Get(d.Id) != d) throw new AppFault("INSTANCE_CHANGED", "实例已变化，请刷新后重试。");
            d.ActiveToken = d.Session.Token;
            if (powerOff) {
                await Task.Run(() => PowerOffLockedAsync(d)).ConfigureAwait(false);
                return true;
            }
            return await Task.Run(() => ResetLockedAsync(d, confirmForce!)).ConfigureAwait(false);
        } catch (AppFault ex) when (ex.Code is "PORT_IN_USE" or "OWNER_UNKNOWN" or "CLOSE_FAILED") {
            d.PortConflict = ex.Code == "PORT_IN_USE";
            d.Error = ex.Message;
            if (d.State == DeviceState.Running) d.ConnectionError = ex.Message;
            throw;
        } finally {
            previous.Dispose();
            d.ActiveToken = default; d.Stage = null;
            lock (d.QueueLock) { d.Resetting = false; d.Gate.Release(); }
            Changed?.Invoke(d);
        }
    }

    private void VerifyResetTarget(Device d, Process engine)
    {
        if (!engine.HasExited && engine.Id == d.ProcessId && engine.StartTime.ToUniversalTime() == d.ProcessStartedAt?.UtcDateTime &&
            EngineOwnership.OwnsListeners(engine.Id, d.ConsolePort, d.IsHarmony ? null : d.GrpcPort)) {
            if (d.IsHarmony && LaunchArguments(engine) is { } args && MatchesPowerOff(d, args)) return;
            try {
                var found = DiscoverConnection(d);
                using var connection = found.connection;
                if (found.pid == engine.Id && found.started == engine.StartTime.ToUniversalTime()) return;
            } catch (AppFault e) when (e.Code == "GRPC_NOT_READY") { }
        }
        throw new AppFault("OWNER_UNKNOWN", "无法确认仍是这台实例的进程，已停止重置。请检查连接。");
    }

    private async Task<bool> ResetLockedAsync(Device d, Func<string, Task<bool>> confirmForce)
    {
        Stage(d, "重置 · 核对进程与端口");
        if (RecoverEngine(d)) Notify(d);
        using var engine = OwnedProcess(d);
        bool forced = false;
        if (engine != null) {
            VerifyResetTarget(d, engine);
            bool save = !d.IsHarmony && d.PendingSnapshot == null;
            try {
                if (save) {
                    if (!TryReattachRunningProcess(d)) throw new AppFault("OWNER_UNKNOWN", "无法核对原机，已取消重置。");
                    await ConnectAdbAsync(d, d.ActiveToken);
                    await FreezeLockedAsync(d);
                } else {
                    Stage(d, "重置 · 等待虚拟机正常退出");
                    await ReleaseVmAsync(d, freezing: true);
                }
            } catch (Exception ex) when (ex is not (OperationCanceledException or AppFault { Code: "OWNER_UNKNOWN" })) {
                if (!engine.HasExited) {
                    VerifyResetTarget(d, engine);
                    bool unsaved = save && d.PendingSnapshot == null;
                    string reason = unsaved ? "无法保存当前现场。" : "引擎未能正常退出。";
                    Stage(d, "重置 · 等待确认");
                    if (!await confirmForce($"{reason}{ex.Message}\n\n仅关闭“{d.Name}”的进程（PID {engine.Id}）。" +
                        (unsaved ? "将先请求正常退出，超时后强制关闭。" : "将强制关闭。") +
                        "未保存的内容可能丢失，也可能影响正在写入的数据。\n\n继续关闭吗？")) return false;
                    if (!engine.HasExited && unsaved) {
                        VerifyResetTarget(d, engine);
                        Stage(d, "重置 · 尝试正常退出");
                        try { await ReleaseVmAsync(d, freezing: true); }
                        catch (AppFault e) when (e.Code == "FREEZE_PENDING") { }
                    }
                    if (!engine.HasExited) {
                        VerifyResetTarget(d, engine);
                        Stage(d, "重置 · 强制关闭已确认的进程");
                        Log(d, $"AI_ANDROID_RESET_FORCE pid={engine.Id}");
                        try { engine.Kill(); } catch (InvalidOperationException) when (engine.HasExited) { }
                        if (!await WaitExitedAsync(engine, 4000)) throw new AppFault("CLOSE_FAILED", "进程尚未退出，已保留原记录。");
                        if (d.PendingSnapshot != null) d.PendingExitCode = engine.ExitCode;
                        forced = true;
                    }
                }
            }
        }

        Stage(d, "重置 · 检查端口释放与快照");
        if (d.Launcher is { HasExited: false } parent) await WaitExitedAsync(parent, 1200);
        if (d.Launcher is { HasExited: false } || HasOwnedProcess(d))
            throw new AppFault("OWNER_UNKNOWN", "引擎仍在退出，请稍后重新检查连接。");
        if (PortsBusy(d)) throw PortConflict(d);
        if (engine == null && InstanceProcesses(d).Any())
            throw new AppFault("OWNER_UNKNOWN", "找到了尚未建立连接的引擎或启动器。可稍后重试，或选择强制关机。");
        // A missing live engine must never silently roll the disk back to an older snapshot.
        if (engine != null && d.State == DeviceState.Running) d.RestoreSnapshotOnStart = false;
        if (d.PendingSnapshot != null) CommitPending(d);
        ResetDisconnected(d);
        d.Error = null; d.PortConflict = false; d.KeepAwakeUntil = null;
        d.WatchEngineUntil = default;
        d.Notice = forced ? "已强制关闭，请在下次启动后检查应用数据。" : null;
        Notify(d);
        Log(d, $"AI_ANDROID_RESET state={d.State} forced={forced} snapshot={d.Snapshot}");
        return true;
    }
}
