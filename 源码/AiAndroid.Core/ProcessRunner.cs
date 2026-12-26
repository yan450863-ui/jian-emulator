using System.Diagnostics;

namespace AiAndroid.Core;

public sealed record CommandResult(int ExitCode, string Output, string Error);

public static class ProcessRunner
{
    public static ProcessStartInfo Info(string executable, IEnumerable<string> arguments, Dictionary<string,string>? environment = null,
        string? workingDirectory = null)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        if (!string.IsNullOrWhiteSpace(workingDirectory)) info.WorkingDirectory = workingDirectory;
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        if (environment != null) foreach (var item in environment) info.Environment[item.Key] = item.Value;
        return info;
    }

    public static Task<CommandResult> RunAsync(string executable, IEnumerable<string> arguments,
        Dictionary<string,string>? environment = null, int timeoutSeconds = 60, CancellationToken ct = default,
        string? workingDirectory = null) =>
        RunAsync(Info(executable, arguments, environment, workingDirectory), timeoutSeconds, ct);

    public static async Task<CommandResult> RunAsync(ProcessStartInfo startInfo, int timeoutSeconds = 60, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var process = Process.Start(startInfo)
            ?? throw new AppFault("PROCESS_FAILED", "无法启动工具：" + startInfo.FileName);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try {
            await process.WaitForExitAsync(timeout.Token);
            return new(process.ExitCode, await output.WaitAsync(timeout.Token), await error.WaitAsync(timeout.Token));
        }
        catch (OperationCanceledException) {
            try {
                if (!process.HasExited) process.Kill(true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1));
            } catch { }
            string capturedOutput = "";
            string capturedError = "";
            if (output.IsCompletedSuccessfully) capturedOutput = output.Result;
            if (error.IsCompletedSuccessfully) capturedError = error.Result;
            if (ct.IsCancellationRequested) throw;
            string details = string.Join(Environment.NewLine, new[] { capturedOutput.Trim(), capturedError.Trim() }.Where(x => x.Length > 0));
            if (details.Length > 12000) details = "…\n" + details[^12000..];
            throw new AppFault("COMMAND_TIMEOUT", $"操作超过 {timeoutSeconds} 秒。" + (details.Length == 0 ? "" : "\n" + details));
        }
    }
}
