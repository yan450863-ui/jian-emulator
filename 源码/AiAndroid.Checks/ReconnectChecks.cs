using AiAndroid.Core;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

internal static class ReconnectChecks
{
    public static async Task RunAsync(string root, string? project)
    {
        // Optional live probe only reads the current engine. No second manager on production data.
        if (project != null) {
            var devices = JsonSerializer.Deserialize<Device[]>(File.ReadAllText(Path.Combine(root, "数据", "instances.json")), JsonDefaults.Options)!;
            Device target = devices.Single(d => d.ProjectName == project);
            string native = Path.Combine(root, "运行时", "native-path.txt");
            string path = File.Exists(native) ? File.ReadAllText(native).Trim() : root;
            var found = DeviceManager.DiscoverConnection(target, root, path);
            using var connection = found.connection;
            int[] ids = DeviceManager.InstanceProcesses(target, root, path).Select(p => p.Id).ToArray();
            if (!ids.Contains(found.pid) || devices.Any(x => x.Id != target.Id && x.ProcessId is int pid && ids.Contains(pid)))
                throw new Exception("power-off process selection mismatch");
            Console.WriteLine($"Read-only selection for {target.ProjectName}: {string.Join(", ",ids)}");
            if (EngineOwnership.OwnsListeners(Environment.ProcessId, target.ConsolePort, target.GrpcPort)) throw new Exception("wrong owner");
            Console.WriteLine($"Matched {target.ProjectName} PID {found.pid}, verified AVD and three listeners");
            await connection.StatusAsync(seconds: 4);
            var frame = await connection.PreviewAsync(128, 284, default);
            if (frame.Image_.IsEmpty) throw new Exception("missing frame");
            Console.WriteLine($"Controller and display OK ({frame.Format.Width}x{frame.Format.Height})");
            return;
        }
        string isolated = Path.Combine(root, "work", "reconnect023", Guid.NewGuid().ToString("N"));
        string emulator = Path.Combine(isolated, "运行时", "emulator");
        string qemu = Path.Combine(emulator, "qemu", "windows-x86_64");
        string image = Path.Combine(isolated, "运行时", "system-images", "android-35", "google_apis", "x86_64");
        Directory.CreateDirectory(qemu);
        Directory.CreateDirectory(image);
        File.WriteAllText(Path.Combine(emulator, "source.properties"), "fixture");
        File.WriteAllText(Path.Combine(image, "source.properties"), "fixture");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var fixture = new Device { ConsolePort = port, GrpcPort = 61000, Snapshot = "freeze_1", PreviousSnapshot = "freeze_0", State = DeviceState.Frozen };
        var snapshot = Path.Combine(isolated, "数据", "avd", fixture.Id + ".avd", "snapshots", fixture.Snapshot);
        Directory.CreateDirectory(snapshot);
        File.WriteAllText(Path.Combine(snapshot, "hardware.ini"), "hw.ramSize = 4096");
        JsonDefaults.WriteAtomic(Path.Combine(isolated, "数据", "instances.json"), new[] { fixture });
        using var manager = new DeviceManager(isolated);
        var d = manager.Get(fixture.Id);
        if (!d.PortConflict || d.ConnectionState != "port_conflict") throw new Exception("missing conflict");
        try { await manager.CheckConnectionAsync(d); throw new Exception("foreign port accepted"); }
        catch (AppFault e) when (e.Code == "PORT_IN_USE") { }
        try { await manager.BackupAsync(d); throw new Exception("backup allowed while busy"); }
        catch (AppFault e) when (e.Code == "PORT_IN_USE") { }
        static Task<bool> NeverForce(string message) => throw new Exception("unexpected force prompt: " + message);
        try { await manager.ResetAsync(d, NeverForce); throw new Exception("reset accepted a foreign listener"); }
        catch (AppFault e) when (e.Code == "PORT_IN_USE") { }
        try { await manager.PowerOffAsync(d); throw new Exception("forced shutdown accepted an unrelated listener"); }
        catch (AppFault e) when (e.Code == "PORT_IN_USE") { }
        if (!listener.Server.IsBound || d.ProcessId != null) throw new Exception("unrelated process affected");
        listener.Stop();
        await manager.CheckConnectionAsync(d);
        if (d.Error != null || d.PortConflict || d.State != DeviceState.Frozen || d.ProcessId != null || d.Snapshot != "freeze_1")
            throw new Exception("offline status incorrect");
        Console.WriteLine("Foreign listener rejected, backup blocked, frozen session unchanged after recheck.");
        var activity = d.LastActivity;
        d.Error = "obsolete"; d.ConnectionError = "offline"; d.KeepAwakeUntil = activity.AddMinutes(15);
        if (!await manager.ResetAsync(d, NeverForce) || d.IsBusy || d.Error != null || d.ConnectionError != null ||
            d.KeepAwakeUntil != null || d.LastActivity != activity || d.Snapshot != "freeze_1" || d.PreviousSnapshot != "freeze_0" ||
            d.EngineMemoryMb != 4096 || d.MemoryMb != 2048 || d.State != DeviceState.Frozen || d.AutoFreezeAt != null)
            throw new Exception("offline reset changed data or failed to clear stale state");
        var active = new Device { State = DeviceState.Running, LastActivity = activity, LastHealthCheck = activity };
        if (active.AutoFreezeAt != activity.AddSeconds(300)) throw new Exception("incorrect idle timeout");
        active.KeepAwakeUntil = activity.AddMinutes(15);
        if (active.AutoFreezeAt != active.KeepAwakeUntil) throw new Exception("incorrect lease expiry");
        active.LastActivity = activity.AddMinutes(14);
        if (active.AutoFreezeAt != activity.AddMinutes(19)) throw new Exception("recent activity ignored");
        active.HealthFailures = 1;
        if (active.AutoFreezeAt != null) throw new Exception("unhealthy engine scheduled for freezing");
        Console.WriteLine("Offline reset preserved both snapshots. Engine RAM, activity, lease and health checks passed.");
        // Dormant test apphosts under the isolated runtime. No AVD, controller or VM is started.
        Process StandIn(string folder, string name, string id) {
            foreach (string source in Directory.GetFiles(AppContext.BaseDirectory))
                if ((Path.GetExtension(source) is ".dll" or ".json") && !File.Exists(Path.Combine(folder, Path.GetFileName(source))))
                    File.Copy(source, Path.Combine(folder, Path.GetFileName(source)), true);
            string file = Path.Combine(folder, name + ".exe");
            if (!File.Exists(file)) File.Copy(Path.Combine(AppContext.BaseDirectory, "AiAndroid.Checks.exe"), file);
            var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
            info.Environment["DOTNET_ROLL_FORWARD"] = "Major";
            foreach (string arg in new[] { "--engine-fixture", "-avd", id, "-ports", $"{d.ConsolePort},{d.ConsolePort + 1}" })
                info.ArgumentList.Add(arg);
            return Process.Start(info)!;
        }
        using var launcher = StandIn(emulator, "emulator", d.Id);
        using var other = StandIn(qemu, "qemu-system-x86_64-headless", d.Id + "0");
        using var child = StandIn(qemu, "qemu-system-x86_64-headless", d.Id);
        try {
            await Task.Delay(300);
            if (launcher.HasExited || child.HasExited || other.HasExited || manager.InstanceProcesses(d).Count() != 2)
                throw new Exception("process identity check failed");
            d.KeepAwakeUntil = DateTimeOffset.UtcNow.AddMinutes(1);
            d.GrpcPort = 0;
            await manager.PowerOffAsync(d);
            if (!launcher.HasExited || !child.HasExited || other.HasExited || d.State != DeviceState.Stopped ||
                d.ProcessId != null || d.KeepAwakeUntil != null || d.RestoreSnapshotOnStart || d.IsBusy ||
                d.Snapshot != "freeze_1" || !File.Exists(Path.Combine(snapshot, "hardware.ini")))
                throw new Exception("forced shutdown isolation or disk boot failed");
            Console.WriteLine("Power off stopped exactly the matching launcher and engine despite missing PID/ports. Other instance untouched.");
        } finally {
            foreach (var p in new[] { launcher, child, other }) if (!p.HasExited) { p.Kill(); await p.WaitForExitAsync(); }
        }
    }
}
