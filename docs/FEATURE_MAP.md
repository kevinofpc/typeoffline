# typeoffline Feature Map（核心路径地图）

> 本文件控制在 150 行以内，供开发者与 AI Agent 快速定位 6 条核心用户路径的入口、验证方式、不变量与常见陷阱。

---

## 1. 语音输入主链路（快捷键 → 录音 → 前级/ASR/润色 → 上屏）

- **入口文件**：
  - 编排与状态机：`src/VoiceInput.App/AppController.cs`、`AppController.Recording.cs`、`AppController.Models.cs`、`src/VoiceInput.Core/VoiceInputCoordinator.cs`、`RecordingStateMachine.cs`
  - 采集与热键：`src/VoiceInput.Platform/HotkeyPoller.cs`、`Microphone.cs`、`WasapiMicCapture.cs`、`TextInserter.cs`
  - 音频前级与识别：`src/VoiceInput.Core/LiveAudioFrontEnd.cs`、`DirectSenseVoiceRecognizer.cs`、`Pipeline.cs`、`Pipeline.Polish.cs`、`Polisher.cs`
  - 纯函数文本整理与护栏：`src/VoiceInput.Text/PostProcessor.cs`、`HotwordCorrector.cs`、`PolishRouter.cs`、`PolishGuardrail.cs`
- **快速验证**：
  - `powershell -File scripts\verify-all.ps1 -SkipUiCapture`（编译 + 149 文本测试 + 76 核心/架构/编排快测，`< 20s`）
  - 真机模型回归：`dotnet tests\VoiceInput.Core.Tests\bin\Release\net8.0\VoiceInput.Core.Tests.dll`
- **关键不变量**：
  - **HC-1** 托管程序集零网络引用；**HC-3** 零 `WH_KEYBOARD_LL` 钩子；**HC-4** 日志绝不记录识别原文，退出清空 `_lastRuleDraft`/`_lastFinalText`/`SessionContextMemory`。
  - 模型未就绪或麦克风失败时，必须同步回滚 `RecordingStateMachine` 与 `HotkeyPoller.ResetState()`。
  - 原生句柄统一经 `NativeSafeHandle` + `RefCounted<T>` 管理租约，热重载零 UAF。
- **常见陷阱**：
  - 直接执行 `dotnet test` 会因自研 `TestKit` 静默返回 0；必须直接运行编译出的 `*.Tests.dll`。
  - 使用内置 `.tools\dotnet\dotnet.exe` 时，勿在同一 shell 会话里覆盖 `USERPROFILE`/`APPDATA` 后再跑 `git`/`gh`。

---

## 2. 设置中心 4 个标签页（语音输入 / 个人词库 / 高级设置 / 关于与隐私）

- **入口文件**：
  - 窗口壳与导航：`src/VoiceInput.App/SettingsWindow.cs`、`SettingsWindow.Controls.cs`、`UiKit.cs`、`ThemeTokens.cs`
  - 4 个子页面：`SettingsWindow.VoicePage.cs`、`SettingsWindow.LexiconPage.cs`、`SettingsWindow.AdvancedPage.cs`、`SettingsWindow.AboutPage.cs`
  - 配置与策略：`src/VoiceInput.Core/Config.cs`（`FromJsonLenientDetailed`、`ValidatePolicy`）
- **快速验证**：
  - `powershell -File scripts\verify-all.ps1` → 自动在 `artifacts/verify/` 渲染 4 张设置页高清 PNG，直接目检无裁剪、无重叠。
- **关键不变量**：
  - 纯代码 WPF（无 XAML、无 WinForms、零第三方 NuGet）；锁定 `CanMinimize` 禁最大化。
  - 除 `TextInserter` 外禁止直接调用 `Clipboard.SetText`，统一走 `CopyTextAndCancelRestore`。
- **常见陷阱**：
  - `policy.json` 锁定字段必须与 `ConfigService.KnownConfigKeys` 一致；历史 `removeTrailingPeriod` 由 `ConfigService` 单点迁移，勿多处手动同步。

---

## 3. 浮窗声波胶囊与托盘菜单

- **入口文件**：
  - `src/VoiceInput.App/FloatWindow.cs`、`FloatPositioner.cs`、`WaveformEnvelope.cs`、`TrayIcon.cs`、`HistoryPageBuilder.cs`、`OtherWindows.cs`
- **快速验证**：
  - 快测：`dotnet tests\VoiceInput.Core.Tests\bin\Release\net8.0\VoiceInput.Core.Tests.dll V180` / `V190` / `P1_1`
- **关键不变量**：
  - 浮窗 `WS_EX_NOACTIVATE` 绝不抢占前台焦点；多屏与 100%–200% DPI 下居中底部不越界。
  - 托盘复制历史记录与原稿必须走 `AppController.CopyTextToClipboard`（取消挂起剪贴板恢复）。
- **常见陷阱**：
  - `FloatWindow.Reposition` 依赖前台窗口句柄与 DPI 缩放，所有异常仅记 `Log.Debug` 绝不崩主线程。

---

## 4. 离线产品官网（`website/`）

- **入口文件**：`website/index.html`、`website/styles.css`、`website/assets/`
- **快速验证**：
  - `ArchitectureGuardTests.Arch05_WebsiteHasZeroExternalResourceLinks` + `python scripts/audit-metrics.py`
  - 浏览器打开本地 `file:///.../website/index.html` 检查桌面与移动端布局及交互切换。
- **关键不变量**：
  - **100% 纯静态零外链**：禁止加载任何外部 `http(s)://` CDN、字体、脚本或统计像素。
  - 官网与客户端图标统一为话筒品牌标；文案严守实事求是（仅展示已上线能力）。

---

## 5. 发布打包与单文件安装程序

- **入口文件**：`scripts/build-release.ps1`、`scripts/patch_apphost.py`、`scripts/gen_selfcontained_deps.py`、`installer/build_msi.py`、`installer/build_bundle.py`
- **快速验证**：
  - Python 静态检查：`python -m ruff check scripts installer training`
  - 布局验证：`dotnet tests\VoiceInput.Core.Tests\bin\Release\net8.0\VoiceInput.Core.Tests.dll V240_CleanInstallLayout`
- **关键不变量**：
  - 根目录保持极简整洁，托管/原生运行库统一归置 `bin/` 与 `native/`；严禁打入 `ggml-rpc.dll`。
  - 单文件 `setup.exe`（WiX Burn）内嵌 MSI 与 CAB，零在线下载 URL，应用品牌图标。
- **常见陷阱**：
  - WiX `light.exe` 执行 ICE 校验需要系统 `msiserver` 服务可用；发布后请同时校验 `OVI_PUBLISH_DIR` 下的 `NoNetworkTests`。

---

## 6. 离线训练语料流水线（`training/`）

- **入口文件**：`training/build_dataset.py`、`training/finance_industry_corpus.py`、`training/train_lora.py`、`training/make_colab_bundle.py`、`training/export_gguf.ps1`
- **快速验证**：
  - `python -m ruff check training` + `python -m py_compile training/*.py`
- **关键不变量**：
  - 公开仓库脱敏红线（由 `ArchitectureGuardTests.Arch06` 强制把关）：禁止提交任何特定单位名称、内部系统地址、个人绝对路径或密钥/Token。
  - `docs/lexicon_finance_default.txt` 默认行业词库词条全部 ≥ 3 字（CI 自动校验）。
