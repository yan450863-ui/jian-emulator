using AiAndroid.Core;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AiAndroid.Tools;

public static class Bridge
{
    private static readonly SemaphoreSlim startup = new(1, 1);
    public static async Task<JsonObject> CallAsync(string action, JsonObject args)
    {
        try { return await SendAsync(action, args); }
        catch (Exception ex) when (action is "build_install" or "install_apk" or "install_and_start") {
            // A lost response does not tell us whether Android completed the install.
            return new JsonObject { ["ok"] = false, ["error"] = new JsonObject {
                ["code"] = ex is AppFault fault ? fault.Code : "CONNECTION_FAILED", ["message"] = ex.Message,
                ["install"] = new JsonObject { ["operation"] = action, ["stage"] = "connection", ["installState"] = "unknown",
                    ["nextAction"] = "未取得管理器结果。先查 instance_status（CLI 用 status）的 lastInstall，核对时间和应用版本，不要直接重发。" }
            } };
        }
    }

    private static async Task<JsonObject> SendAsync(string action, JsonObject args)
    {
        // Older managers ignore osVersion and would silently create an Android device.
        if (args["osVersion"] != null) action = action switch { "create" => "create_for_version", "find_instance" => "find_version", _ => action };
        if (new[] { "preset", "renderer", "frameLimit", "backgroundSaver" }.Any(key => args[key] != null))
            action = action switch { "create" or "create_for_version" => "create_performance", "configure" => "configure_performance", _ => action };
        // Older managers must never silently fall back to coordinates for a reference.
        if (!string.IsNullOrEmpty(args["elementRef"]?.GetValue<string>()))
            action = action switch { "act" => "act_element", "act_with_screenshot" => "act_element_with_screenshot", _ => action };
        var connection = await GetConnectionAsync();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(25) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection["token"]!.GetValue<string>());
        using var result = await client.PostAsync(connection["url"]!.GetValue<string>() + "/v1/" + Uri.EscapeDataString(action),
            new StringContent(args.ToJsonString(), Encoding.UTF8, "application/json"));
        return JsonNode.Parse(await result.Content.ReadAsStringAsync()) as JsonObject
            ?? throw new AppFault("INVALID_RESPONSE", "管理器返回无效响应。");
    }
    private static async Task<JsonObject> GetConnectionAsync()
    {
        await startup.WaitAsync();
        try { return await Task.Run(() => GetConnectionWithProcessLock(ProjectPaths.FindRoot())); }
        finally { startup.Release(); }
    }

    private static JsonObject GetConnectionWithProcessLock(string root)
    {
        string normalizedRoot = ProjectPaths.NormalizeRoot(root);
        string mutexName = "Local\\AiAndroid_ToolStart_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedRoot)))[..16];
        using var gate = new Mutex(false, mutexName);
        bool ownsGate = false;
        try {
            try { ownsGate = gate.WaitOne(TimeSpan.FromSeconds(60)); }
            catch (AbandonedMutexException) { ownsGate = true; }
            if (!ownsGate) throw new AppFault("MANAGER_START_TIMEOUT", "另一请求正在启动管理器，等待超时；请稍后重试。");

            string path = Path.Combine(root, "数据", "connection.json");
            JsonObject? Read()
            {
                if (!File.Exists(path)) return null;
                try {
                    var json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                    using var process = Process.GetProcessById(json!["pid"]!.GetValue<int>());
                    if (process.HasExited || !string.Equals(Path.GetFullPath(process.MainModule!.FileName), Path.GetFullPath(json["executable"]!.GetValue<string>()), StringComparison.OrdinalIgnoreCase)) return null;
                    return json;
                } catch { return null; }
            }

            var existing = Read(); if (existing != null) return existing;
            string executable = Path.Combine(root, "程序", "AiAndroid.exe");
            if (!File.Exists(executable)) throw new AppFault("APP_MISSING", "未找到桌面程序，请先运行构建脚本。");
            // Do not let the long-lived GUI inherit an MCP client's stdout pipe.
            var info = new ProcessStartInfo(executable) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
            info.ArgumentList.Add("--tray");
            using (Process.Start(info)) { }
            for (int i = 0; i < 150; i++) { Thread.Sleep(200); var ready = Read(); if (ready != null) return ready; }
            throw new AppFault("MANAGER_TIMEOUT", "管理器尚未就绪，请先双击启动入口查看原因。");
        } finally {
            if (ownsGate) gate.ReleaseMutex();
        }
    }
}
