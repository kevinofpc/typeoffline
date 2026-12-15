# 安全与隐私说明（SECURITY）

本文档供企业信息安全部门、合规审计人员及 IT 管理员查阅，说明 **typeoffline** 的离线保障机制、数据存储边界与所需系统权限。

---

## 1. 无联网保证与验证方法

**设计原则**：`typeoffline` 运行时代码（`typeoffline.exe`、`VoiceInput.Core.dll`、`VoiceInput.Platform.dll`、`VoiceInput.Text.dll`、`NAudio.dll`、`sherpa-onnx.dll` 以及原生推理 DLL：`onnxruntime.dll`、`sherpa-onnx-c-api.dll`、`llama.dll`、`ggml*.dll`）**不包含任何网络通信代码**，不调用 `HttpClient`、`WebRequest`、`Socket`、`WebSocket`、`Dns` 等网络 API，不含自动更新、遥测上报、崩溃上传或账号系统。本地轻度润色采用 `llama.cpp` 纯 CPU 进程内调用（构建产物中显式排除 `ggml-rpc.dll` 与 `llama-server`，PE 导入表不含 `ws2_32.dll` / `winhttp.dll` / `wininet.dll`），绝不启动本地 HTTP 服务或监听任何端口。企业词库同步仅通过 Windows 文件系统 API 读取本地路径或内网 UNC 共享路径。

安全团队可通过以下三种方式独立验证：

### 方法 A：自动化程序集静态引用扫描（CI / 构建期验证）
运行自动化测试套件中的 `NoNetworkTests.HC1_NoNetworkReferences`（源码见 `tests/VoiceInput.Core.Tests/CoreTests.cs`）：
```powershell
$env:OVI_PUBLISH_DIR = "dist\typeoffline"
dotnet run --project tests\VoiceInput.Core.Tests\VoiceInput.Core.Tests.csproj -c Release -- HC1_NoNetworkReferences
```
该测试使用 `System.Reflection.PortableExecutable` 直接解析编译后所有自有及内置第三方程序集（`typeoffline.dll`、`VoiceInput.*.dll`、`NAudio.dll`、`sherpa-onnx.dll`）的元数据表（AssemblyRef 与 TypeRef），一旦检测到任何对 `System.Net.Http`、`System.Net.Sockets`、`System.Net.WebSockets`、`System.Net.Mail`、`System.Net.NetworkInformation`、`System.Net.Quic`、`System.Net.Requests`、`System.Net.WebClient`、`System.Net.Dns` 等网络命名空间或类型的引用即报错失败。

### 方法 B：物理断网 / 防火墙完全阻断验证
1. 为 `C:\Program Files\typeoffline\typeoffline.exe` 添加 Windows 防火墙出站与入站**全部阻止**规则（或直接拔掉网线/断开 Wi-Fi）。
2. 启动程序，执行首次向导、性能自检、按住说话、连续输入、热词编辑、模型切换。
3. 所有功能应 100% 正常可用，日志中无任何网络超时或连接失败错误。

### 方法 C：运行时系统监控验证
在运行程序并进行多轮语音识别期间，使用 Sysinternals `Process Monitor`（过滤 `Process Name is typeoffline.exe` 且 `Operation begins with TCP/UDP`）或 `netstat -ano` 观察对应 PID，确认无任何对外 TCP/UDP 套接字建立（注：若管理员配置了 UNC 路径同步企业词库，仅会产生访问该内网文件服务器的 SMB 文件读写）。

---

## 2. 数据存放位置与隐私边界

### 2.1 默认不落盘的数据（纯内存处理）
- **麦克风音频**：录音 PCM 仅保存在进程内存缓冲（`AudioBuffer`）中，识别完成或取消后即释放，绝不写入磁盘。
- **识别文字与未润色原稿兜底（FR-51）**：默认状态下识别结果直接输入到目标焦点窗口（或无焦点时放入剪贴板），**不写入磁盘**。为支持“复制最近一次未润色原稿”，程序仅在进程内存中保留最近 1 次纯规则原稿（下次识别自动覆盖、退出进程清零、永不落盘），用户主动点击复制时同样写入剪贴板历史排除标记。
- **光标前上下文**：开启 `contextFromCursor` 时，按下快捷键通过 UI Automation 读取光标前最多 50 个字符，**自动跳过密码框和本程序窗口**，仅在内存中作为本次识别提示使用，绝不写日志、不存盘。
- **剪贴板历史隔离**：使用剪贴板粘贴上屏时，除在 300ms 后恢复用户原有剪贴板外，还同时写入以下 Windows 剪贴板排除标记，防止语音识别内容被记录到 Windows 剪贴板历史（Win+V）或云剪贴板：
  - `ExcludeClipboardContentFromMonitorProcessing`
  - `CanIncludeInClipboardHistory = 0`
  - `CanUploadToCloudClipboard = 0`

### 2.2 本地文件存放清单

标准安装版路径如下（免安装便携版在程序目录存在 `portable.txt` 时，以下三类目录统一收拢到 `<程序目录>\data\Roaming\typeoffline`、`data\Local\typeoffline`、`data\ProgramData\typeoffline`）：

| 数据项 | 标准路径 | 读写属性 | 内容说明与隐私控制 |
| --- | --- | --- | --- |
| 程序与模型文件 | `C:\Program Files\typeoffline\` | 管理员写 / 用户只读 | 可执行文件、运行库、离线 ONNX 与 GGUF 模型、许可证 |
| 管理员策略文件 | `%ProgramData%\typeoffline\policy.json` | 管理员写 / 用户只读 | 策略锁定项、默认值覆盖、企业词库路径 |
| 用户配置 | `%AppData%\typeoffline\config.json` | 用户读写 | 快捷键、模型、整理选项、自检耗时数据，不含语音或文字 |
| 个人热词与规则 | `%AppData%\typeoffline\hotwords.txt`<br>`%AppData%\typeoffline\rules.txt` | 用户读写 | 用户主动录入的热词和替换规则（UTF-8） |
| 企业词库缓存 | `%LocalAppData%\typeoffline\cache\` | 程序读写 | 从内网共享路径同步的只读企业热词/规则缓存 |
| 诊断日志 | `%LocalAppData%\typeoffline\logs\YYYY-MM-DD.log` | 程序读写 | 按天滚动、自动保留 7 天；**仅记录事件、耗时、进程名与异常类型，严禁记录识别文字和音频** |
| 历史记录（**默认关闭**） | `%LocalAppData%\typeoffline\history.json` | 用户开启后读写 | 默认不创建；手动开启后最多保留 200 条；关闭开关或点击清空时**立即删除文件**；管理员可通过策略锁定 `historyEnabled: false` 强制禁用 |

> 说明：程序提供从历史旧目录名称 `OfflineVoiceInput` 到 `typeoffline` 的一次性只读迁移（不迁移旧日志）。

---

## 3. 所需权限与系统行为说明

| 项目 | 实现方式 | 权限要求与安全说明 |
| --- | --- | --- |
| **日常运行** | 清单声明 `requestedExecutionLevel level="asInvoker"` | **无需管理员权限**，仅以当前登录员工的普通用户权限运行。 |
| **全局快捷键检测** | 后台线程每 15ms 轮询 `user32.dll!GetAsyncKeyState` | **不安装 `WH_KEYBOARD_LL` 底层键盘钩子**，不拦截也不记录其他按键输入，规避安全软件误报为键盘记录器。 |
| **文字上屏** | `user32.dll!SendInput` 发送 `Ctrl+V` 或 `KEYEVENTF_UNICODE` | 遵循 Windows UIPI 隔离机制：当目标窗口以管理员权限运行时，系统会阻止输入，本程序检测提权状态后自动回退到剪贴板并提示用户手动粘贴，**绝不尝试提权或绕过 UIPI**。 |
| **浮窗定位与上下文** | `GetGUIThreadInfo` 获取插入点坐标；UI Automation（`TextPattern`/`ValuePattern`）读取光标前文本 | 只读接口，限时 300ms 后台执行，显式跳过 `IsPassword == true` 的密码控件。 |
| **开机自启动** | 写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | 仅限当前用户，无需管理员权限（若 MSI 安装时指定 `AUTOSTART=1`，由安装程序写入 `HKLM` Run，卸载时自动清除）。 |
| **安装与卸载** | WiX MSI 机器级安装（`InstallScope="perMachine"`） | 仅安装/升级/卸载阶段需要管理员权限；安装时可通过 `POLICYFILE` 以系统权限部署策略文件到 `%ProgramData%\typeoffline\policy.json`。 |

---

## 4. 安全事件与合规建议

- **对高敏岗位**：建议通过 `policy.json` 将 `historyEnabled` 锁定为 `false`，视保密要求决定是否将 `contextFromCursor` 设为 `false`。
- **代码签名**：发布脚本已预留 SHA-256 代码签名步骤，建议企业内网分发前使用内部 PKI 或可信 EV 证书对可执行文件与 MSI 签名。
- **第三方组件合规**：全部随包分发的组件、开源库与模型均已登记在 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)，许可证原文存放在安装目录 `licenses\` 下。
