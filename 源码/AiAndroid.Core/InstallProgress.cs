using System.Text.RegularExpressions;

namespace AiAndroid.Core;

// One attempt on this instance, not an inventory of installed packages.
public sealed record InstallProgress(string Operation, string Stage, DateTimeOffset StartedAt,
    string? ApkName = null, string? PackageName = null, string? LogPath = null,
    string InstallState = "not_started", bool InProgress = true, string? Code = null,
    string? AndroidCode = null, string? NextAction = null)
{
    public AppFault Failure(Exception error, bool cancelled = false)
    {
        string code = cancelled || error is OperationCanceledException ? "CANCELLED" : error switch {
            AppFault fault => fault.Code,
            InvalidDataException => "APK_INVALID",
            _ => "OPERATION_FAILED"
        };
        string? androidCode = null;
        if (Stage == "install" && code is "ADB_FAILED" or "INSTALL_FAILED") {
            var match = Regex.Match(error.Message, @"\bINSTALL_(?:FAILED|PARSE_FAILED)_[A-Z0-9_]+\b");
            if (match.Success) androidCode = match.Value;
        }
        var state = androidCode != null ? "failed" : InstallState;
        string next = code switch {
            "CANCELLED" when state == "installed" => "安装已成功，后续操作取消。不要重装或自动唤醒。",
            "CANCELLED" when state == "unknown" => "已取消等待，安装结果未知。先核实应用版本，不自动重发或唤醒。",
            "CANCELLED" => "请求已取消，不自动重发或唤醒。",
            "MANUAL_CONTROL" => "等待用户交回 AI 控制。",
            "APP_NOT_LAUNCHABLE" when state == "installed" => "本次已安装，但没有桌面启动入口。请检查包名和启动 Activity，不要重装。",
            _ when state == "installed" => "本次已安装，不要重装。用 observe 查看当前页面，必要时用 get_logs 查启动日志。",
            _ when state == "unknown" => "安装结果未知。先查 instance_status 和应用版本，核实前不要重装或卸载。",
            "BUILD_PROJECT_NOT_SET" or "BUILD_PROJECT_MISSING" or "BUILD_PROJECT_PATH_UNSUPPORTED" or "GRADLE_WRAPPER_MISSING" or "INVALID_BUILD_TASK" =>
                "已有 APK 请用 install_and_start。源码更新需在该实例的「设置源码」选择含 gradlew.bat 的目录及具体 assemble 任务，项目名绑定不包含此设置。",
            "ANDROID_SDK_MISSING" or "ANDROID_BUILD_TOOLS_MISSING" when Stage == "package" =>
                "未能直读 APK 包名。核对安装包，或配置含 aapt2/aapt 的 SDK。已知正确包名时可用 install_apk 再 start_app。",
            "ANDROID_SDK_MISSING" => "检查源码根目录 local.properties 的 sdk.dir 或管理器环境 ANDROID_HOME / ANDROID_SDK_ROOT，需包含 platforms 和 build-tools。已有本轮 APK 可用 install_and_start。",
            "JAVA_MISSING" => "检查项目 gradle.properties 的 org.gradle.java.home 或管理器环境 JAVA_HOME。",
            "BUILD_FAILED" or "COMMAND_TIMEOUT" when Stage == "build" => LogPath == null
                ? "检查错误消息中的 Gradle 输出，修复后再构建。" : "查看 logPath 中的 Gradle 错误，修复构建后再更新。",
            "APK_AMBIGUOUS" or "APK_NOT_FOUND" when Stage == "select" => "核对构建变体和输出目录，确认本轮正确 APK 后用 install_and_start 指定绝对路径。",
            "APK_ABI_MISMATCH" or "APK_ABI_UNSUPPORTED" => "按 preferredAbi 和 supportedAbis 选择匹配的 APK 或兼容通用包，不要自动修改架构或换机。",
            _ when Stage == "wake" => "尚未安装。用 instance_status 检查原机启动状态和错误，再查看对应实例日志，不要换机。",
            _ when Stage == "stage_apk" => "尚未提交安装。检查 APK 是否仍可读取，以及电脑传输目录是否可写、磁盘空间是否足够。",
            "APK_INVALID" or "APK_MISSING" or "APK_NOT_FOUND" or "PACKAGE_NAME_FAILED" or "PACKAGE_NAME_INVALID" => "指定本机已生成的完整单个 APK 绝对路径，检查文件是否可读。",
            _ => androidCode switch {
                "INSTALL_FAILED_UPDATE_INCOMPATIBLE" or "INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES" => "签名不兼容。使用与已装版本相同签名的包，不要卸载或清数据。",
                "INSTALL_FAILED_VERSION_DOWNGRADE" => "安卓拒绝降级。改用版本号 versionCode 不低于已装版本的同签名包。",
                "INSTALL_FAILED_NO_MATCHING_ABIS" or "INSTALL_FAILED_CPU_ABI_INCOMPATIBLE" => "检查 APK 原生库与实例架构，换用兼容 APK。",
                "INSTALL_FAILED_INSUFFICIENT_STORAGE" => "检查安卓数据盘剩余空间，不自动清除应用数据。",
                "INSTALL_FAILED_MISSING_SPLIT" or "INSTALL_FAILED_INVALID_APK" => "检查是否缺少分包，提供完整的独立 APK。",
                "INSTALL_FAILED_TEST_ONLY" => "改用未标记 testOnly 的应用 APK。",
                _ when androidCode != null => "按 androidCode 排查系统拒绝原因，保留原应用及数据。",
                _ => "先查 instance_status 和本次错误，保留原测试机，不自动重试。"
            }
        };
        return new AppFault(code, code == "CANCELLED" ? "操作已取消。" : error.Message) {
            Install = this with { InProgress = false, Code = code, AndroidCode = androidCode, InstallState = state, NextAction = next }
        };
    }
}
