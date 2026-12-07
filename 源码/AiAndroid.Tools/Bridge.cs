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
