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
                return Results.Json(new { ok = false, error = new { code = ex is AppFault fault ? fault.Code : "OPERATION_FAILED", message = ex.Message } },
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
    public async Task ResumeFromUiAsync(Window owner, Device d)
    {
        if (d.RecoveryRequired) {
            string hint = d.RestoreSnapshotOnStart && d.Snapshot != null
                ? "上次运行异常。恢复已有快照会回到该快照保存的时刻，是否继续？"
                : "上次运行异常。将从现有磁盘数据重新开机，是否继续？";
            if (MessageBox.Show(owner, hint, "启动 / 恢复", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        }
        await Manager.ResumeAsync(d);
    }
    public async Task ExitSafelyAsync()
    {
        if (exiting || exitConfirmationPending) return;
        exitConfirmationPending = true;
        MessageBoxResult answer;
        try {
            var owner = Windows.Cast<Window>().FirstOrDefault(window => window.IsActive);
            answer = owner == null
                ? MessageBox.Show("保存现场并退出全部模拟器？", "退出", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(owner, "保存现场并退出全部模拟器？", "退出", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        } finally { exitConfirmationPending = false; }
        if (answer != MessageBoxResult.Yes) return;
        exiting = true;
        try {
            Manager.PrepareExit();
            if (managerWindow != null) managerWindow.IsEnabled = false;
            foreach (var phone in phones.Values) phone.IsEnabled = false;
            await Manager.StopBuildDaemonsAsync();
            foreach (var d in Manager.List()) if (d.State == DeviceState.Running) await Manager.FreezeAsync(d, forExit: true);
            if (Manager.List().Any(d => d.IsBusy || Manager.WorkingMemory(d) > 0))
                throw new AppFault("EXIT_BLOCKED", "仍有实例未能保存退出，请处理后重试。管理器继续运行。");
            if (api != null) await api.StopAsync();
            await ProcessRunner.RunAsync(Manager.AdbPath, ["-P", Manager.AdbPort.ToString(), "kill-server"], timeoutSeconds: 5);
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
