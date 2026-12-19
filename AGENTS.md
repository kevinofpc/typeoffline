# AGENTS.md — typeoffline 协作索引与不可违背红线

`typeoffline` 是 **100% 纯本地离线 Windows（x64）语音输入工具**（.NET 8 + 纯代码 WPF + Win32 P/Invoke + ONNX/llama.cpp，零 NuGet 离线构建）。
核心路径地图见 [docs/FEATURE_MAP.md](docs/FEATURE_MAP.md)，实证验证 SOP 见 [.agents/skills/verify-typeoffline/SKILL.md](.agents/skills/verify-typeoffline/SKILL.md)。

## 1. 不可违背红线（机械守卫 + 人工红线）

- **HC-1 零联网**：托管程序集禁引用网络库（`NoNetworkTests` 把关）；发布产物严禁包含 `ggml-rpc.dll`。
- **HC-3 零键盘钩子**：严禁 `WH_KEYBOARD_LL` / `SetWindowsHookEx`，全局快捷键仅走 `HotkeyPoller` 轮询。
- **HC-4 隐私不落盘**：默认不存录音与原文；`Log.Info/Warn/Error` **绝禁写入任何识别原文**（清理诊断用不落盘的 `Log.Debug`）；退出清零 `_lastRuleDraft`/`_lastFinalText`/`SessionContextMemory`。
- **零 NuGet 离线构建**：`src/` 禁引外部 NuGet 包，托管依赖源码内置于 `third_party/`。
- **公开仓库脱敏**：代码、词库、语料、文档与截图严禁包含特定单位名称、内网地址、密钥或个人绝对路径。

## 2. 一键实证验证（⚠️ 勿直接只跑 `dotnet test`）

> 自研 `TestKit` 会让 `dotnet test` 静默返回 0；必须用下方脚本或直接运行编译出的 `*.Tests.dll`。

```powershell
# 一键编译(-warnaserror) + 全部快测 + 架构守卫 + ruff + WPF 4页截图
powershell -File scripts\verify-all.ps1

# 非 UI 改动快速回归（< 20s）；含真机模型回归加 -IncludeSlowModels
powershell -File scripts\verify-all.ps1 -SkipUiCapture

# 输出仓库量化健康基线表
python scripts/audit-metrics.py
```

## 3. 并发与演进纪律

- **原生句柄租约**：`RecognitionPipeline` / `ITextPolisher` / `StreamingPreview` 统一经 `NativeSafeHandle` + `RefCounted<T>` 管理；`LiveAudioFrontEndHost` 实行独占租约，禁跨会话并发 `Reset()`。
- **状态机回滚**：录音阶段经 `RecordingStateMachine` 维护，任何启动失败须同步调用 `_hotkey.ResetState()`。
- **倒金字塔下沉**：修 Bug 先写失败测试（优先属性测试或 `VoiceInputCoordinatorTests`），能上升为编译约束或 `ArchitectureGuardTests` 的规则绝不停留在口头约定。
- **其余静态护栏由机器自动执行**：分层依赖、无裸 `IntPtr`、剪贴板统一入口、零无注释空 `catch`、官网零外链、`-warnaserror` 可空安全与 Python `ruff` 均由 CI 与 `ArchitectureGuardTests` 强制把关。
