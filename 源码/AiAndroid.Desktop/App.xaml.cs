using AiAndroid.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Forms = System.Windows.Forms;

namespace AiAndroid.Desktop;

public partial class App : Application
{
    public DeviceManager Manager { get; private set; } = null!;
    private Mutex? mutex;
    private WebApplication? api;
    private Forms.NotifyIcon? tray;
    private ManagerWindow? managerWindow;
    private readonly Dictionary<string, PhoneWindow> phones = new();
    private bool exiting;
    private bool exitConfirmationPending;
    private int reclaimScheduled;
    public string ApiAddress { get; private set; } = "";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try {
            string root = ProjectPaths.FindRoot();
            string normalizedRoot = ProjectPaths.NormalizeRoot(root);
            string mutexName = "Local\\AiAndroid_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedRoot)))[..16];
            mutex = new Mutex(true, mutexName, out bool first);
            if (!first) { await BringExistingAsync(root); Shutdown(); return; }
            Manager = new DeviceManager(root);
            Manager.Changed += _ => ScheduleIdleReclaim();
            await StartApiAsync();
            managerWindow = new ManagerWindow(this);
            tray = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "简模拟器", Visible = true };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("打开实例管理", null, (_, _) => Dispatcher.Invoke(ShowManager));
            menu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(async () => await ExitSafelyAsync()));
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowManager);
            if (!e.Args.Contains("--tray")) ShowManager();
        } catch (Exception ex) {
            MessageBox.Show(ex.Message, "简模拟器启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task StartApiAsync()
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        api = builder.Build();
        api.Use(async (context, next) => {
            string supplied = context.Request.Headers.Authorization.ToString();
            bool valid = CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),
                SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + token)));
            if (!valid) { context.Response.StatusCode = 401; await context.Response.WriteAsJsonAsync(new { ok = false, error = new { code = "UNAUTHORIZED", message = "需要本机访问令牌。" } }); return; }
            await next();
        });
        api.MapPost("/ui/show", async () => { await Dispatcher.InvokeAsync(ShowManager); return Results.Json(new { ok = true }); });
        api.MapPost("/v1/{action}", async (string action, HttpContext context) => {
            try {
                if (exiting) throw new AppFault("EXITING", "程序正在退出。");
                var args = await JsonNode.ParseAsync(context.Request.Body) as JsonObject ?? new JsonObject();
                var result = await Manager.DispatchAsync(action, args);
                return Results.Json(new { ok = true, data = result }, JsonDefaults.Options);
            } catch (Exception ex) {
                var fault = ex as AppFault;
                return Results.Json(new { ok = false, error = new {
                    code = ex is OperationCanceledException ? "CANCELLED" : fault?.Code ?? "OPERATION_FAILED",
                    message = ex is OperationCanceledException ? "操作已取消。" : ex.Message,
                    install = fault?.Install } },
                    JsonDefaults.Options, statusCode: 400);
            }
        });
        await api.StartAsync();
        ApiAddress = api.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        JsonDefaults.WriteAtomic(Path.Combine(Manager.DataRoot, "connection.json"), new {
            url = ApiAddress, token, pid = Environment.ProcessId, protocolVersion = 1,
            executable = Environment.ProcessPath });
    }

    private static async Task BringExistingAsync(string root)
    {
        string path = Path.Combine(root, "数据", "connection.json");
        using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
        long deadline = Environment.TickCount64 + 8000;
        while (Environment.TickCount64 < deadline) {
            try {
                var json = JsonNode.Parse(await File.ReadAllTextAsync(path)) as JsonObject;
                using var process = Process.GetProcessById(json!["pid"]!.GetValue<int>());
                if (!process.HasExited && string.Equals(Path.GetFullPath(process.MainModule!.FileName), Path.GetFullPath(json["executable"]!.GetValue<string>()), StringComparison.OrdinalIgnoreCase)) {
                    client.DefaultRequestHeaders.Authorization = new("Bearer", json["token"]!.GetValue<string>());
                    using var response = await client.PostAsync(json["url"]!.GetValue<string>() + "/ui/show", new StringContent("{}"));
                    response.EnsureSuccessStatusCode();
                    return;
                }
            } catch { }
            await Task.Delay(200);
        }
        MessageBox.Show("管理器接口尚未就绪，请稍后重试。", "简模拟器", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    public void ShowManager() { managerWindow!.Show(); managerWindow.WindowState = WindowState.Normal; managerWindow.Activate(); }
    private void ScheduleIdleReclaim()
    {
        if (Manager.List().Any(d => d.State == DeviceState.Running || d.IsBusy)
            || Interlocked.Exchange(ref reclaimScheduled, 1) != 0) return;
        _ = Task.Run(async () => {
            try {
                // Allow canceled frame readers and WPF dispatcher callbacks to release their last frame first.
                await Task.Delay(1200);
                if (!Manager.List().Any(d => d.State == DeviceState.Running || d.IsBusy))
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            } finally { Interlocked.Exchange(ref reclaimScheduled, 0); }
        });
    }
    public void ShowPhone(Device d)
    {
        if (!phones.TryGetValue(d.Id, out var window)) { window = new PhoneWindow(this, d); phones[d.Id] = window; }
        window.Show(); window.WindowState = WindowState.Normal; window.Activate();
    }
    public Task StartPhoneAsync(Device d)
    {
        ShowPhone(d);
        return Manager.ResumeAsync(d);
    }
    public Task ClosePhoneAsync(Device d)
    {
        if (phones.TryGetValue(d.Id, out var phone)) phone.Hide();
        return Manager.StopAsync(d);
    }
    public async Task<bool> PowerOffDeviceAsync(Window owner, Device d)
    {
        string held = d.KeepAwakeUntil > DateTimeOffset.UtcNow ? "\n这台设备有保持运行任务，关机会中断任务。" : "";
        if (MessageBox.Show(owner, $"强制关闭“{d.Name}”？\n{d.Id}{held}\n\n立即取消这台设备的操作，结束它的引擎和启动器。不会关闭其他实例。\n\n不保存内存现场，下次从磁盘开机。保留已有快照文件和已落盘数据，未保存的内容可能丢失，正在写入的数据可能受损。",
            "强制关机", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
        await Manager.PowerOffAsync(d);
        if (phones.TryGetValue(d.Id, out var phone)) phone.Hide();
        return true;
    }

    public async Task<bool> ResetDeviceAsync(Window owner, Device d)
    {
        var target = (d.ProcessId, d.ProcessStartedAt, d.Snapshot, d.LastActivity, d.KeepAwakeUntil);
        string lease = d.KeepAwakeUntil > DateTimeOffset.UtcNow
            ? $"\n此设备已要求保持运行到 {d.KeepAwakeUntil.Value.ToLocalTime():HH:mm:ss}，重置会中断当前任务。" : "";
        string action = d.IsHarmony ? "运行中的鸿蒙会同步磁盘并关闭，未保存的内容可能丢失。" :
            "找到运行中的安卓时，会先保存现场再退出。已冻结或关闭的设备不会开机。";
        if (MessageBox.Show(owner, $"重置“{d.Name}”的连接和运行状态？\n\n{action}{lease}\n\n保留应用、磁盘数据和已有快照。无法确认归属的进程不会被关闭。",
            "重置实例", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
        if (target != (d.ProcessId, d.ProcessStartedAt, d.Snapshot, d.LastActivity, d.KeepAwakeUntil))
            throw new AppFault("INSTANCE_CHANGED", "设备刚有新操作或状态变化，请重新确认重置。");
        return await Manager.ResetAsync(d, message => Dispatcher.InvokeAsync(() => owner.IsVisible &&
            MessageBox.Show(owner, message, "确认强制关闭", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                == MessageBoxResult.Yes).Task);
    }
    public async Task ExitSafelyAsync()
    {
        if (exiting || exitConfirmationPending) return;
        if (Manager.List().Any(d => d.Resetting)) {
            MessageBox.Show("有实例正在重置，完成后即可退出。", "简模拟器", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        exitConfirmationPending = true;
        MessageBoxResult answer;
        try {
            var owner = Windows.Cast<Window>().FirstOrDefault(window => window.IsActive);
            answer = owner == null
                ? MessageBox.Show("关闭全部运行中的模拟器并退出？", "退出", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(owner, "关闭全部运行中的模拟器并退出？", "退出", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        } finally { exitConfirmationPending = false; }
        if (answer != MessageBoxResult.Yes) return;
        exiting = true;
        try {
            Manager.PrepareExit();
            if (managerWindow != null) managerWindow.IsEnabled = false;
            foreach (var phone in phones.Values) phone.IsEnabled = false;
            await Task.WhenAll(Manager.List().Select(d => Manager.StopAsync(d, forExit: true)));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try {
                await Task.WhenAll(Manager.StopBuildDaemonsAsync(timeout.Token),
                    ProcessRunner.RunAsync(Manager.AdbPath, ["-P", Manager.AdbPort.ToString(), "kill-server"], timeoutSeconds: 2),
                    api?.StopAsync(timeout.Token) ?? Task.CompletedTask);
            } catch (Exception ex) { Trace.TraceWarning("退出后台服务：" + ex.Message); }
            tray?.Dispose(); Manager.Dispose();
            File.Delete(Path.Combine(Manager.DataRoot, "connection.json"));
            foreach (var phone in phones.Values) phone.PermitClose = true;
            if (managerWindow != null) managerWindow.PermitClose = true;
            Shutdown();
        } catch (Exception ex) {
            exiting = false;
            Manager.CancelExit();
            if (managerWindow != null) managerWindow.IsEnabled = true;
            foreach (var phone in phones.Values) phone.IsEnabled = true;
            MessageBox.Show(ex.Message, "尚未退出", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    protected override void OnExit(ExitEventArgs e) { tray?.Dispose(); mutex?.Dispose(); base.OnExit(e); }
}
