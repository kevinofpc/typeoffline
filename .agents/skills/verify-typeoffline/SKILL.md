---
name: verify-typeoffline
description: >-
  typeoffline 仓库级实证验证 SOP。修改代码、UI、官网、配置或打包脚本后使用，按改动面执行编译、单测、架构守卫、WPF 离线截图、官网零外链与脱敏核验，拿出可复现证据而非口头声称。
---

# `typeoffline` 实证验证 SOP（Be Empirical）

修改本仓库任何代码、配置、UI、官网或构建脚本后，严禁仅口头宣称“已修复/已优化”，必须先读 [docs/FEATURE_MAP.md](../../../docs/FEATURE_MAP.md) 并按改动面产出对应实证证据。

## 1. 按改动面选择最小必跑验证矩阵

| 改动面 | 必跑命令 | 必须交付的实证证据 |
| --- | --- | --- |
| **纯文本 / 规则 / 护栏**（`src/VoiceInput.Text`） | `powershell -File scripts\verify-all.ps1 -SkipUiCapture` | `-warnaserror` 0 警告编译日志 + `Text.Tests` 全部 PASS + 新增/更新的属性或边界用例名 |
| **核心引擎 / 配置 / 并发 / 平台**（`Core` / `Platform`） | `powershell -File scripts\verify-all.ps1 -SkipUiCapture`；若涉及 ONNX/llama/VAD 加跑对应真机用例 | 0 警告编译 + `Core.Tests` 快测（含 `ArchitectureGuardTests`、`NoNetworkTests`、`VoiceInputCoordinatorTests`）+ 相关真机用例结果 |
| **WPF 客户端界面**（`src/VoiceInput.App`） | `powershell -File scripts\verify-all.ps1`（完整模式含 `VerifyUi`） | 读取 `artifacts/verify/settings_tab{0..3}_*.png` 核验无文字裁剪、无元素重叠、对齐正常，并附编译与快测结果 |
| **离线产品官网**（`website/`） | `python scripts/audit-metrics.py` + `ArchitectureGuardTests.Arch05` + 本地浏览器检查桌面/移动端视口 | 0 外链通过输出 + 桌面/移动端关键区域视觉确认 |
| **构建 / 安装包 / Python 工具**（`scripts/`、`installer/`、`training/`） | `python -m ruff check scripts installer training` + `powershell -File scripts\verify-all.ps1 -SkipUiCapture` | `ruff` 0 报错 + `py_compile` 全部通过；若改发布包则同步跑 `OVI_PUBLISH_DIR` 下的 `NoNetworkTests` |

## 2. 一键标准命令

```powershell
# 完整实证验证（编译 + 快测 + 架构守卫 + Python/ruff + 4 页 WPF 离线渲染截图）
powershell -File scripts\verify-all.ps1

# 仅代码/非 UI 快速回归（< 20s）
powershell -File scripts\verify-all.ps1 -SkipUiCapture

# 含本地真机模型全量回归（需 models/ 与 native/，约 4–5 分钟）
powershell -File scripts\verify-all.ps1 -IncludeSlowModels
```

## 3. 验收前硬核对清单

1. **绝不直接只跑 `dotnet test`**：自研 `TestKit` 会让 `dotnet test` 静默返回 0，必须通过 `verify-all.ps1` 或直接运行编译后的 `*.Tests.dll`。
2. **禁止破坏红线**：确认 `NoNetworkTests.HC1_NoNetworkReferences` 与 `ArchitectureGuardTests`（分层/SafeHandle/剪贴板/空 `catch`/官网零外链/开源脱敏）全部 PASS。
3. **倒金字塔下沉检查**：若本次是在修 Bug，必须确认已新增至少 1 个失败先行测试（优先属性测试或 `VoiceInputCoordinatorTests` 并发测试），并评估能否上升为编译期类型约束或 `ArchitectureGuardTests` 规则。
