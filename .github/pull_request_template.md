## 变更摘要

- **背景与目标**：
- **改动范围**（勾选）：
  - [ ] `VoiceInput.Text`（纯函数规则 / 热词 / 护栏）
  - [ ] `VoiceInput.Core`（前级 / ASR / 润色 / 配置 / 编排）
  - [ ] `VoiceInput.Platform`（Win32 热键 / 录音 / 剪贴板 / 上屏）
  - [ ] `VoiceInput.App`（WPF 界面 / 托盘 / 浮窗）
  - [ ] `website/`（纯静态离线官网）
  - [ ] `scripts/` / `installer/` / `training/` / CI

---

## 实证验证证据（Be Empirical）

> 严禁仅口头声称“已验证”，请贴出真实命令输出或截图。

- [ ] `powershell -File scripts\verify-all.ps1 -SkipUiCapture` 全部 PASS（`-warnaserror` **0 警告 0 错误**）
- [ ] `NoNetworkTests`（HC-1/HC-3）与 `ArchitectureGuardTests`（分层/SafeHandle/剪贴板/空 `catch`/官网零外链/脱敏）全部 PASS
- [ ] 涉及 `VoiceInput.App` UI 改动：已运行 `scripts\verify-all.ps1` 并核验 `artifacts/verify/settings_tab{0..3}_*.png` 无裁剪无重叠
- [ ] 涉及 `website/` 改动：已确认零外部 `http(s)://` 资源链接，桌面与移动端布局正常
- [ ] 涉及 ONNX / llama.cpp / VAD 真机推理改动：已跑本地 `SlowModel` 相关回归用例

---

## 确定性花园 · 倒金字塔下沉检查

- [ ] **隐私与红线核验**：未新增联网依赖（HC-1）、未引入键盘钩子（HC-3）、日志未输出任何语音原文（HC-4）、未混入外部 NuGet 或敏感信息
- [ ] **防复发下沉**（若本次为修 Bug 或重构）：
  - [ ] 已新增必然复现问题的回归测试（优先随机属性测试或 `VoiceInputCoordinatorTests` 故障注入测试）
  - [ ] 已评估是否可下沉为类型约束 / 状态机 / `NativeSafeHandle` / `ArchitectureGuardTests` 守卫规则
