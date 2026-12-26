# 简模拟器

简模拟器是一款运行在 Windows x64 上的本地移动应用测试工具，面向应用开发、自动化回归和 AI Agent 操作。它提供桌面手机窗口、MCP、命令行和本机 HTTP 接口，让开发者和模型可以使用同一台持久测试机完成安装、启动、截图、控件定位、输入操作、日志查看和现场恢复。

项目基于官方 Android Emulator、Android 15、OpenHarmony 7.0 和 .NET 10 WPF。当前版本 **0.1.25**，源码采用 **[Apache License 2.0](LICENSE)**。

## 它能做什么

- 管理 1～3 台并行 Android 测试机，保存每台设备的应用数据、项目归属、用途、别名和测试架构。
- 启动、关闭、冻结和恢复 Android 实例。冻结会保存完整内存现场并退出虚拟机，默认闲置 5 分钟自动冻结，下一次使用时恢复上次页面。
- 通过 MCP、CLI、HTTP 或桌面窗口安装 APK，覆盖安装时保留应用数据，并可从已配置的 Gradle 工程构建、选择 APK、安装和启动。
- 读取实时截图和前台页面，按需读取语义控件树，通过控件引用或坐标执行点击、长按、滑动、中文输入、按键、旋转和截图操作。
- 读取 Android Logcat，在 Android 的 `/sdcard/` 与本机之间传输文件，并提供端口、进程、连接、内存和磁盘占用诊断。
- 使用轻量、均衡和高性能预设，调整 CPU、内存、分辨率、DPI、渲染方式、预览帧率和后台节能。
- 为 OpenHarmony 7.0 提供 HAP 预检、覆盖安装、启动截图、控件操作和 HDC 文件传输。

## 平台与边界

- Android 使用 Android 15 Google APIs x86_64 镜像，普通 ARM64 应用能否运行取决于镜像内的转译能力和应用自身行为。
- OpenHarmony 支持仍处于实验阶段。它需要单独的 QEMU、系统镜像和 HDC 环境，当前不支持内存冻结、Gradle 构建、Android 文件传输和调整 DPI。
- PRoot、Linux 子进程、游戏、DRM、防检测和特定硬件能力需要单独验证。安装成功不能推断这些场景完全兼容。
- 仓库只发布源码、构建脚本、配置示例和公开截图。Android SDK、模拟器、系统镜像、OpenHarmony 运行时和本机实例数据需要使用者自行准备，相关组件遵循各自许可。

**让 AI 接得上，让开发改得快，让测试机闲得省。**

![简模拟器实例管理](docs/images/instances.png)

| 更适合开发和 AI 的地方 | 如何使用 |
| --- | --- |
| 三种接入方式 | 24 个 MCP 工具、CLI、本机 HTTP，共用同一套设备控制 |
| 换对话也找得到 | 持久保存项目、别名和用途；同项目同版本重复创建返回原机 |
| 修改后一步更新 | 增量构建 → 保数据安装 → 自动打开 → 等待前台和画面可取 |
| 闲置释放内存 | 默认 5 分钟保存完整快照，退出对应虚拟机；恢复上次现场 |
| 操作简单 | 启动直接打开手机；关闭可取消尚未完成的启动；冻结保留现场 |
| 看多少，取多少 | AI 默认轻量截图，按需读取控件树；隐藏窗口停止取帧 |
| 鸿蒙基础测试 | HAP 预检、覆盖安装后启动截图、HDC 文件传输和控件操作 |
| 测试过程可控 | 保持运行租约、人工接管、固定测试架构、退出二次确认 |

<table>
  <tr>
    <td align="center"><img src="docs/images/ai-settings.png" width="440" alt="为测试机保存项目、用途、别名和架构"><br>项目与用途，随设备保存</td>
    <td align="center"><img src="docs/images/phone-frozen.png" width="310" alt="冻结窗口保留画面并提示点击恢复"><br>现场保留，闲时释放</td>
  </tr>
</table>

**设备卡住时**

在实例列表按项目搜索，或点“需处理”查看端口占用、断连和冻结未完成的设备。展开详情可核对实例编号、进程、端口和最近操作。

| 操作 | 会发生什么 |
| --- | --- |
| 检查连接 | 核对原机的目录、进程和端口，尝试接回运行现场。不会开机或关闭进程。 |
| 重置 | 清理失效连接。安卓正在运行时先尝试保存现场并退出，保存失败或超时会另行确认。鸿蒙同步磁盘后关闭。 |
| 强制关机 | 确认后取消本机在途及排队操作，只结束匹配该实例的引擎和启动器。下次从磁盘启动，包括原先已冻结的实例。保留已有快照文件，未保存的内容可能丢失，正在写入的数据可能受损。 |

“重置”和“强制关机”也在手机窗口右侧。端口被其他进程占用时，管理器会提示冲突并保留无关进程。强制关机仅在桌面提供。

**查看内存与自动冻结**

实例行的“3 → 4 GB”表示请求 3 GB，引擎实际配置 4 GB。冻结时显示快照中的内存配置，虚拟机已退出。Windows 工作集包含渲染、设备模拟等开销。底栏显示所有虚拟机的工作集总和及整机可用内存，低于总量 10% 时提示。其他项目的编译进程单独计入系统占用。

安卓实例显示冻结倒计时或保持运行期限。最近操作加空闲时长、保持运行期限，二者都到期后才会自动冻结。操作或安装中、连接异常或正在退出时可能推迟。展开详情可查看预计时间。手机窗口可取消保持运行。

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

默认新机：**2 核 / 2GB / 1220×2712 / 520 DPI / 5 分钟闲置冻结**。每台实例独立保存应用和数据。手机窗口支持 APK 多选安装、APK 或文件批量拖入、中文输入、滑动、导航键、截图、文件传输与日志。APK 和文件导入会自动处理中文本地路径。

**安卓性能设置**

新建实例或关闭后进入“设置”，点击预设会填入下表参数，保存前仍可修改。未选预设时保留原配置，新安卓机默认软件兼容和 30 FPS。

| 预设 | CPU | 内存 | 分辨率 | DPI | 帧率上限 | 渲染 |
| --- | --- | --- | --- | --- | --- | --- |
| 轻量 | 2 核 | 2 GB | 720×1600 | 320 | 15 | 软件兼容 |
| 均衡 | 2 核 | 3 GB | 1080×2400 | 440 | 30 | 软件兼容 |
| 高性能 | 4 核 | 4 GB | 1220×2712 | 520 | 60 | 自动选择 |

自动选择优先尝试 GPU，遇到引擎退出或启动超时会尝试软件渲染并记住失败。切换渲染器后会重置该记录。指定 GPU 时每次冷启动都会尝试硬件。恢复冻结现场沿用保存时的渲染器。部分驱动可能在恢复后卡住，重要会话建议使用软件兼容。

预览上限即时生效，系统刷新率在下次从磁盘启动时更新。前台窗口按实际尺寸连续取帧，画面流不可用时退回单帧请求。空闲 15 秒或失焦降至 2 FPS，隐藏、最小化停止预览。开启“AI 后台节能”后失焦暂停预览，不影响原尺寸截图、AI 操作和冻结计时。开源鸿蒙也支持该开关，预览上限仍为 2 FPS。

**接入 AI**

将 [MCP 配置示例](examples/mcp.json) 中的启动器路径改为实际绝对路径，添加到支持 stdio MCP 的客户端。Codex 配置见 [examples/codex.toml](examples/codex.toml)。

```json
{
  "mcpServers": {
    "ai-android": {
      "command": "D:\\tools\\jian-emulator\\程序\\工具\\0.1.25\\AiAndroid.Launcher.exe",
      "args": ["mcp"]
    }
  }
}
```

模型的新对话从 `find_instance(projectName, osVersion?)` 开始。未绑定时先查看实例列表，再直接用 `set_ai_project` 为已有目标保存项目、用途、别名和架构，无需用户手填。查找与设置不唤醒设备；需要截图或实际操作时自动恢复。只有确需新机时才调用 `create_instance`，并填写具体 `purpose`。

```text
已有 APK  find_instance → install_and_start → act_with_screenshot
源码更新  find_instance → check_install → 核对工程和任务 → build_install → observe

长任务：keep_awake 申请并续期；任务结束：seconds=0 释放。
定位控件优先用 elements，操作时传入 elementRef。端口占用时先用 check_connection。
```

项目绑定和源码设置分开保存。安装失败先读 `error.install.nextAction`，超时查 `instance_status` 的 `lastInstall`，确认结果后再决定下一步。完整参数与错误处理见 [AI 接入说明](AI接入说明.md)，可复用的模型提示见 [AI测试提示.txt](examples/AI测试提示.txt)。启动器沿用 `AiAndroid` 文件名与 `ai-android` 服务名，保持既有接入兼容。

**适用范围**

- 以 Windows x64 的应用开发、回归测试和日常应用为主，建议同时运行 1～3 台。
- 安卓系统为 x86_64；部分镜像内置 ARM64 转译，按设备实测能力安装。PRoot、Linux 子进程、DRM 和手游兼容性需要单独验证，不能由安装成功推断。
- 冻结会暂停安卓内部任务、下载和通知，网络恢复时可能重连。释放的是对应虚拟机进程内存，管理器仍会常驻。
- 手机窗口 × 和“关闭”结束对应安卓，保留已写入磁盘的数据，下次从磁盘开机。管理器退出经确认后并行关闭各台安卓，已冻结的实例保留现场。需要接着当前页面工作，请先点“冻结”。
- 快照依赖运行时版本、图形模式与配置。快照缺失、不兼容或恢复失败时可自动从原盘启动，内存现场可能丢失。若引擎尚未建立控制连接就启动失败，则保留快照等待重试。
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
