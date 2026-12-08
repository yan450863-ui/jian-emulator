# 简模拟器

**让 AI 接得上，让开发改得快，让测试机闲得省。**

面向 AI Agent 和安卓开发者的 Windows 安卓测试机。通过 MCP、命令行或本机 HTTP 操作应用；按项目找回同一台设备，闲置后保存现场并释放虚拟机内存，用时恢复。

基于官方 Android Emulator、Android 15 和 .NET 10 WPF。当前版本 **0.1.11**，项目源码采用 **[Apache License 2.0](LICENSE)**。

![简模拟器实例管理](docs/images/instances.png)

| 更适合开发和 AI 的地方 | 如何使用 |
| --- | --- |
| 三种接入方式 | 19 个 MCP 工具、CLI、本机 HTTP，共用同一套设备控制 |
| 换对话也找得到 | 持久保存项目、别名和用途；同项目重复创建返回原机 |
| 修改后一步更新 | 增量构建 → 保数据安装 → 自动打开 → 等待前台和画面可取 |
| 闲置释放内存 | 默认 5 分钟保存完整快照，退出对应虚拟机；恢复上次现场 |
| 看多少，取多少 | AI 默认轻量截图，按需读取控件树；隐藏窗口停止取帧 |
| 测试过程可控 | 保持运行租约、人工接管、固定测试架构、退出二次确认 |

<table>
  <tr>
    <td align="center"><img src="docs/images/ai-settings.png" width="440" alt="为测试机保存项目、用途、别名和架构"><br>项目与用途，随设备保存</td>
    <td align="center"><img src="docs/images/phone-frozen.png" width="310" alt="冻结窗口保留画面并提示点击恢复"><br>现场保留，闲时释放</td>
  </tr>
</table>

**快速开始**

需要 Windows 11 x64、已开启硬件虚拟化与 Windows Hypervisor Platform、[PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows)、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，以及 Visual Studio Build Tools 的“使用 C++ 的桌面开发”组件。

1. 克隆项目。

   ```powershell
   git clone https://github.com/yan450863-ui/jian-emulator.git
   cd jian-emulator
   ```

2. 使用 Android Studio 或官方 [sdkmanager](https://developer.android.com/tools/sdkmanager) 安装组件，并按提示阅读、接受相关许可。

   ```powershell
   sdkmanager "emulator" "platform-tools" "system-images;android-35;google_apis;x86_64"
   ```

3. 从你已安装的 Android SDK 复制并固定运行时，然后构建。

   ```powershell
   pwsh -File .\开发工具\配置运行时.ps1 -SdkRoot "$env:LOCALAPPDATA\Android\Sdk"
   pwsh -File .\开发工具\构建.ps1
   .\启动.cmd
   ```

   SDK 位于其他位置时修改 `-SdkRoot`。已有运行时无需再次配置；脚本拒绝覆盖已有运行时，避免破坏快照。仅编译源码可使用 `构建.ps1 -SkipRuntime`。

4. 新建实例，让模型用 `set_ai_project` 填写项目和用途，也可在“AI 设置”编辑；需要从源码更新时，再点“设置源码”选择 Gradle 项目与 assemble 任务。

默认新机：**2 核 / 2GB / 540×1200 / 5 分钟闲置冻结**。每台实例独立保存应用和数据。手机窗口支持 APK 拖入、鼠标触控、中文输入、滑动、导航键、截图、文件传输与日志。

**接入 AI**

将 [MCP 配置示例](examples/mcp.json) 中的启动器路径改为实际绝对路径，添加到支持 stdio MCP 的客户端。Codex 配置见 [examples/codex.toml](examples/codex.toml)。

```json
{
  "mcpServers": {
    "ai-android": {
      "command": "D:\\tools\\jian-emulator\\程序\\工具\\0.1.11\\AiAndroid.Launcher.exe",
      "args": ["mcp"]
    }
  }
}
```

模型的新对话从 `find_instance(projectName)` 开始。未绑定时先查看实例列表，再直接用 `set_ai_project` 为已有目标保存项目、用途、别名和架构，无需用户手填。查找与设置不唤醒设备；需要截图或实际操作时自动恢复。只有确需新机时才调用 `create_instance`，并填写具体 `purpose`。

```text
查找项目测试机 → 构建更新 → 观察画面 → 操作 → 观察结果
find_instance     build_install  observe    act    observe

长任务：keep_awake 申请并续期；任务结束：seconds=0 释放。
需要定位控件：observe(instanceId, includeTree=true)。
```

完整参数与错误处理见 [AI 接入说明](AI接入说明.md)，可复用的模型提示见 [AI测试提示.txt](examples/AI测试提示.txt)。启动器沿用 `AiAndroid` 文件名与 `ai-android` 服务名，保持既有接入兼容。

**适用范围**

- 以 Windows x64 的应用开发、回归测试和日常应用为主，建议同时运行 1～3 台。
- 安卓系统为 x86_64；部分镜像内置 ARM64 转译，按设备实测能力安装。PRoot、Linux 子进程、DRM 和手游兼容性需要单独验证，不能由安装成功推断。
- 冻结会暂停安卓内部任务、下载和通知，网络恢复时可能重连。释放的是对应虚拟机进程内存，管理器仍会常驻。
- 快照依赖运行时版本、图形模式与配置。冻结失败保留运行现场；恢复失败明确报错，由用户选择下一步。
- 本机历史定向验收中，2GB / 540×1200 实例恢复约 **4.77 秒**，释放虚拟机工作集约 **3.53 GiB**。这是单机测量，详见 [验证范围](docs/验证范围.md)。

**源码导航**

| 位置 | 内容 |
| --- | --- |
| `源码/AiAndroid.Core` | 生命周期、快照、ADB/gRPC、项目归属、Gradle 更新 |
| `源码/AiAndroid.Desktop` | Windows 界面、本机 HTTP、手机画面 |
| `源码/AiAndroid.Tools` | MCP 与 CLI |
| `源码/AiAndroid.Launcher` | Windows 原生启动器 |
| `源码/AiAndroid.Checks` | 定向检查 |
| `开发工具` | 运行时配置与构建脚本 |
| `examples` | AI 客户端配置及操作提示 |

本仓库发布项目源码与截图。Android Emulator、SDK 工具和 Google APIs 镜像由使用者从官方渠道安装，遵循各自许可；它们不属于本项目 Apache-2.0 授权范围。详见 [第三方组件](第三方组件.md) 与 [NOTICE](NOTICE)。
