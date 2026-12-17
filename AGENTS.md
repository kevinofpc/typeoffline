# AGENTS.md — typeoffline 工程协作与架构护栏

本文档供开发者与 AI 编程助手（Agent）在修改 `typeoffline` 代码库前必读。

---

## 1. 产品定位与三大不可违背红线（Hard Constraints）

`typeoffline` 是面向高隐私与内网办公场景的 **100% 纯本地离线 Windows（x64）语音输入工具**。以下三条红线由自动化测试强制把关，任何改动不得触碰：

1. **HC-1 物理零联网**：
   - 自研托管程序集严禁引用 `System.Net.*`、`HttpClient`、Socket 或任何外联网络库（由 `NoNetworkTests.HC1_NoNetworkReferences` 反射扫描把关）；
   - 发布产物严禁包含 `ggml-rpc.dll` 等远程推理库。
2. **HC-3 零底层键盘钩子**：
   - 严禁安装 `WH_KEYBOARD_LL` / `SetWindowsHookEx`（由 `NoNetworkTests` 扫描把关）；全局快捷键一律走 `HotkeyPoller` 的 `GetAsyncKeyState` 轮询方案。
3. **HC-4 隐私默认不落盘**：
   - 默认不保存原始录音音频与识别原文；
   - `Log.Info/Warn/Error` **绝对禁止写入用户说出的任何文本内容**（仅记录事件、耗时、状态码和异常类型，由 `FR42_PipelineLogsNoContent` 把关）；
   - 内存暂存（`_lastRuleDraft`、`_lastFinalText`、`SessionContextMemory`）退出时必须清零。

---

## 2. 仓库架构与零 NuGet 离线构建约定

- **所有托管第三方依赖均以源码内置于 `third_party/`**（`NAudio`、`SherpaOnnx`），`src/` 禁止引入外部 NuGet 包，确保完全断网可编译。
- **核心模块**：
  - `src/VoiceInput.Text`：纯函数文本后处理、热词、中文数字、标点、分段、护栏（无平台/模型依赖）。
  - `src/VoiceInput.Core`：在线音频前级（GTCRN + 流式 VAD）、Direct ONNX SenseVoice、CAM++ 声纹门控、llama.cpp 离线语义润色、配置与词库、`RefCounted<T>` 与 `RecordingStateMachine`。
  - `src/VoiceInput.Platform`：Win32 P/Invoke（快捷键轮询、WASAPI/WaveIn 录音、无损剪贴板异步恢复、光标上文、上屏）。
  - `src/VoiceInput.App`：纯代码 WPF + Win32 托盘主程序（无 XAML，无 WinForms）。
  - `src/VoiceInput.Bench`：命令行离线基准与稳定性压测工具。
  - `tests/TestKit`：零 NuGet 的 xUnit 兼容运行器（支持 `[Fact]`、`[Theory]`、`[InlineData]`、`[MemberData]`、`[Trait]`）。
  - `installer/`：WiX 3.14 MSI 与 Burn 单文件 `setup.exe` 构建脚本。
  - `website/`：零外链纯静态产品官网。

---

## 3. 编译与测试命令（重要：勿直接只跑 `dotnet test`）

> ⚠️ **注意**：默认构建使用自研 `TestKit`，测试工程编译为可执行控制台程序，直接运行 `dotnet test` 会静默返回 0 而不执行用例！必须直接运行编译后的测试 `.dll`（如需切换官方 xUnit，请传 `/p:UseRealXunit=true`）。

### 全量编译（要求 0 错误、0 警告）
```powershell
dotnet build typeoffline.sln -c Release -p:UseSharedCompilation=false -m:1 -nologo
```
> 若本机使用仓库内嵌 `.tools\dotnet\dotnet.exe` 且处于受限沙箱环境，需将 `DOTNET_CLI_HOME` / `USERPROFILE` / `LOCALAPPDATA` / `APPDATA` 指向 `d:\workspace\typeoffline\.tools\dotnet-home`，`NUGET_PACKAGES` 指向 `.tools\nuget-cache`。

### 快速回归测试（`< 5s`，无模型依赖，与 GitHub Actions CI 一致）
```powershell
dotnet tests\VoiceInput.Text.Tests\bin\Release\net8.0\VoiceInput.Text.Tests.dll
dotnet tests\VoiceInput.Core.Tests\bin\Release\net8.0\VoiceInput.Core.Tests.dll --exclude-trait=Category=SlowModel
```

### 全量真机回归测试（需本地 `models/` 与 `native/`，约 4–5 分钟）
```powershell
dotnet tests\VoiceInput.Core.Tests\bin\Release\net8.0\VoiceInput.Core.Tests.dll
```
- 支持按方法名子串过滤（如 `dotnet ...VoiceInput.Core.Tests.dll RefCounted`）或按标签过滤（`--trait=Category=SlowModel` / `--exclude-trait=Category=SlowModel`）。

---

## 4. 并发、原生句柄与编码规范

1. **原生句柄生命周期**：
   - `RecognitionPipeline`、`ITextPolisher`、`StreamingPreview` 涉及 ONNX Runtime / llama.cpp / sherpa-onnx 原生指针，在 `AppController` 中一律通过 `RefCounted<T>` 管理租约；禁止在热重载或退出时直接释放仍在工作线程使用的句柄。
   - `LiveAudioFrontEndHost` 的复用流式降噪/VAD 实例实行独占租约，严禁跨会话并发调用 `Reset()`。
2. **录音状态机与快捷键同步**：
   - 录音阶段统一经由 `RecordingStateMachine` 维护；任何启动失败（模型未就绪、麦克风被拒）必须同步调用 `_hotkey.ResetState()` 回滚免按态。
3. **剪贴板写入**：
   - 除 `TextInserter.Insert` 外，主动写入剪贴板一律走 `TextInserter.CopyTextAndCancelRestore(...)`，防止挂起的异步恢复定时器覆写新内容。
4. **静态分析与可空安全**：
   - `src/Directory.Build.props` 已启用 `AnalysisLevel=latest-recommended` 且将核心可空警告（`CS8600/8602/8603/8604/8618/8625`）升级为编译错误；CI 启用 `-warnaserror`，提交前请确保 **0 警告，0 错误**。
   - 避免新增无注释的空 `catch { }` 或 `null!`；可忽略的清理异常请用 `Log.Debug(...)` 记录到调试通道（不落盘）。
5. **公开仓库脱敏规范**：
   - 本仓库为公开开源项目，禁止在代码、测试、语料、词库、文档或截图中提交任何特定单位内部名称、内部系统地址、密钥或个人绝对路径。
