# 离线语音输入（typeoffline）测试报告 — Windows 基线复测与 M0 轻度润色选型

日期：2026-12-02  
依据文档：`内网离线语音输入 第一版 PRD.md`（含 M0/M2 离线本地轻度润色 FR-44–FR-51）  
测试机硬件（`VoiceInput.Bench hwinfo` 实测）：

| 项目 | 规格 |
| --- | --- |
| CPU | 11th Gen Intel(R) Core(TM) i5-1135G7 @ 2.40GHz |
| 核心数 | 4 物理核心 / 8 逻辑处理器 |
| 内存 | 7.8 GB |
| 操作系统 | Windows 11 Home China 25H2 (build 26200) |
| .NET 运行时 | 8.0.34（本地 SDK 8.0.428） |

> **测试条件说明（PRD 第 10.2 节）**：
> 1. 本文档中的 ASR 速度与叠加内存测试使用内置 `src/VoiceInput.Core/Assets/selftest_10s.wav`（**Kokoro TTS 合成音频**），并非真人录音；`corpus/` 下 170 句 ASR 语料同样仍为合成音频。
> 2. M0 轻度润色评测使用 `corpus/polish/cases.json` 中的 **40 条模拟识别原稿文本**（口误自纠 15 条、问句防回答 10 条、冗长口语 15 条，覆盖附录 A 全部 6 个示例）。
> 3. 本次压测在常规 Windows 桌面环境下执行，**未同时打开 WPS 与企业微信**；真机多软件并发内存压力待人工复测。

---

## 1. 本次已完成工作（v1.1.0 基线验证 + M0 轻度润色闭环）

1. **v1.1.0 原生 Windows 基线验证**：在目标硬件（i5 + 8GB + Windows 11）上完成了完整构建、自动化测试全量回归，以及三档定稿 ASR 模型与实时预览模型的原生 Windows Private Bytes 与耗时实测。
2. **M0 轻度润色专项测试集**：在 `corpus/corpus_source.py` 中新增 40 条轻度润色测试句，生成 `corpus/polish/001.txt`–`040.txt` 与结构化评测清单 `corpus/polish/cases.json`（全语料库共 210 条）。
3. **纯函数分流器与安全护栏（FR-44 / FR-46 / FR-48 / FR-49）**：新增 `src/VoiceInput.Text/PolishGuardrail.cs`（`PolishRouter`、`PolishGuardrail`），支持短句分流、口误自纠尾段数字/热词强保护、复合中文与阿拉伯数字等价校验、问句防回答、元回复前缀/模板泄漏拦截、长度比例熔断与强极性反转拦截。
4. **纯 CPU 进程内 `llama.cpp` 封装与 Prompt Lookup 加速（FR-45 / FR-47 / FR-48）**：
   - 下载 `llama.cpp b12921`（win-cpu-x64），仅提取 18 个最小 CPU 运行库 DLL 至 `native/win-x64/`，显式排除 `ggml-rpc.dll`、`llama-server` 等一切网络/服务组件；
   - 下载两款 Apache-2.0 候选模型至 `models/polish/`：`qwen2.5-0.5b-instruct-q4_k_m.gguf`（468.6 MB）与 `Qwen3-0.6B-Q4_K_M.gguf`（378.3 MB），均已登记 SHA-256（`scripts/models.sha256`）及许可证（`docs/THIRD_PARTY_NOTICES.md`、`third_party/licenses/`）；
   - 新增 `src/VoiceInput.Core/LlamaNative.cs`、`src/VoiceInput.Core/Polisher.cs`，实现 System Prompt + 多轮 Few-Shot 永久 KV Cache 复用、Qwen3 思考模式关闭、无损 Prompt Lookup Decoding（n-gram 草稿投机 + 批量前向校验）及原生中止回调超时熔断；
   - 同步补齐 `Models.cs`、`Config.cs`（附录 B.3 新增 5 个 `polish*` 配置项）、`SelfTest.cs`（`PolishTestRecord`）、`scripts/download-deps.ps1` 与 `scripts/download-models.ps1`。
5. **基准测试命令 `VoiceInput.Bench polish-bench`**：新增 `src/VoiceInput.Bench/PolishBench.cs`，支持独立子进程评测各润色模型 × Lookup 开关（4 线程主测 + 2 线程参考）及 ASR + 预览 + 润色叠加内存实测，输出逐句 CSV、汇总 CSV 与 HTML 报告。

---

## 2. 原生 Windows ASR 与实时预览基线实测（v1.1.0）

测量方式：独立子进程运行 `typeoffline.dll --selftest-model / --selftest-preview`（4 线程，音频为 `selftest_10s.wav` 合成音频）。

| 模型 / 组合 | 加载时间 | 10 秒音频识别耗时 / 预览指标 | 进程 Private Bytes 峰值 | 对照 PRD 门槛（≤1.5s / ≤1536MB） |
| --- | --- | --- | --- | --- |
| `qwen3-asr-0.6b` | 5.79 s | 3.04 s | **1860 MB** | **未达标**（耗时与内存均超门槛） |
| `sensevoice-small` | 1.38 s | 0.42 s | **362 MB** | 达标 |
| `zipformer-ctc-zh` | 5.70 s | 0.82 s | **752 MB** | 达标 |
| `streaming-zipformer-zh` + `qwen3-asr-0.6b` | — | RTF 0.207，最大更新 85 ms | **1935 MB** | 预览延迟达标；总内存超 1536 MB（触发 FR-37 自动关闭预览） |
| `streaming-zipformer-zh` + `sensevoice-small` | — | RTF 0.206，最大更新 91 ms | **567 MB** | 达标 |

> **关键发现**：在真实目标机型（i5-1135G7 + 8GB + Windows 11）上，`qwen3-asr-0.6b` 单模型常驻 Private Bytes 为 **1860 MB**、10 秒音频识别耗时 **3.04 s**，超出 PRD 第 1/7 节单档门槛（≤1.5 s、≤1536 MB）；`sensevoice-small`（362 MB / 0.42 s）与 `zipformer-ctc-zh`（752 MB / 0.82 s）均大幅优于门槛。因此 `modelPriority` 默认值与 SenseVoice（FunASR）商用许可结论直接决定产品默认体验。

---

## 3. M0 轻度润色基准测试结果（`VoiceInput.Bench polish-bench`）

原始数据位置：
- **4 线程主测 + 叠加内存**：`artifacts/m0-polish-bench/`（`polish_summary.csv`、`polish_memory.csv`、`polish_details.csv`、`polish_report.html`）
- **2 线程参考压测（Lookup 开）**：`artifacts/m0-polish-bench-t2/`（`polish_summary.csv`、`polish_details.csv`、`polish_report.html`）

### 3.1 单润色模型评测汇总（40 条专项文本）

| 润色模型（Q4_K_M，Apache-2.0） | 线程 | Lookup | 加载耗时 | 独立内存峰值 | Sys Tokens | 关思考 | 40 字中位耗时 | 150 字中位耗时 | 40 句中位耗时 | 口误自纠率 | 问句误回答 | 热词误改 | 数字误改 | 护栏回退率 | Draft 采纳率 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `qwen2.5-0.5b-instruct-q4_k_m` | 4 | **开** | 1.71 s | **505 MB** | 318 | 否 | **0.357 s** | **1.854 s** | 0.297 s | 6/15 (40.0%) | **0** | **0** | **0** | 7/40 (17.5%) | 76.8% |
| `qwen2.5-0.5b-instruct-q4_k_m` | 4 | 关 | 2.47 s | 502 MB | 318 | 否 | 0.641 s | 2.517 s | 0.518 s | 6/15 (40.0%) | 0 | 0 | 0 | 7/40 (17.5%) | 0.0% |
| `qwen3-0.6b-q4_k_m` | 4 | **开** | 1.74 s | **838 MB** | 334 | 是 | **0.420 s** | **1.981 s** | 0.369 s | 7/15 (46.7%) | **0** | **0** | **0** | 8/40 (20.0%) | 73.2% |
| `qwen3-0.6b-q4_k_m` | 4 | 关 | 1.43 s | 834 MB | 334 | 是 | 0.706 s | 2.183 s | 0.520 s | 7/15 (46.7%) | 0 | 0 | 0 | 8/40 (20.0%) | 0.0% |
| `qwen2.5-0.5b-instruct-q4_k_m` | 2（参考） | 开 | 2.44 s | 505 MB | 318 | 否 | **0.519 s** | 2.696 s | 0.413 s | 6/15 (40.0%) | 0 | 0 | 0 | 7/40 (17.5%) | 76.8% |
| `qwen3-0.6b-q4_k_m` | 2（参考） | 开 | 2.17 s | 836 MB | 334 | 是 | **0.712 s** | 2.839 s | 0.549 s | 7/15 (46.7%) | 0 | 0 | 0 | 8/40 (20.0%) | 72.5% |

### 3.2 与定稿 ASR 模型叠加内存与端到端耗时实测（4 线程，Lookup=开）

音频输入为 `selftest_10s.wav`（合成音频），文本润色输入为 40 字示例句；对照 PRD 第 7/8 节门槛（总常驻 ≤ 2048 MB、搭快速档 ASR ≤ 1536 MB；10 秒音频+润色端到端中位数 ≤ 2.5 s）。

| 定稿 ASR 模型 | 润色模型 | 实时预览 | 叠加 Private Bytes 峰值 | 10s ASR 耗时 | 40 字润色耗时 | 合计耗时 | 判定 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `sensevoice-small` | `qwen2.5-0.5b-instruct-q4_k_m` | 关 | **832 MB** | 0.899 s | 0.464 s | **1.363 s** | 达标（≤1536 MB / ≤2.5 s） |
| `sensevoice-small` | `qwen2.5-0.5b-instruct-q4_k_m` | **开** | **1049 MB** | 0.725 s | 0.471 s | **1.196 s** | 达标（三模型齐开仍 ≤1.05 GB） |
| `zipformer-ctc-zh` | `qwen2.5-0.5b-instruct-q4_k_m` | 关 | **1087 MB** | 0.613 s | 0.359 s | **0.973 s** | 达标（≤2048 MB / ≤2.5 s） |
| `qwen3-asr-0.6b` | `qwen2.5-0.5b-instruct-q4_k_m` | 关 | **2199 MB** | 3.051 s | 1.608 s | **4.659 s** | **超标**（触发 FR-50 自动降级关闭润色） |
| `sensevoice-small` | `qwen3-0.6b-q4_k_m` | 关 | **1160 MB** | 0.814 s | 0.417 s | **1.231 s** | 达标（≤1536 MB / ≤2.5 s） |
| `sensevoice-small` | `qwen3-0.6b-q4_k_m` | **开** | **1387 MB** | 0.609 s | 0.412 s | **1.021 s** | 达标（三模型齐开仍 ≤1.39 GB） |
| `zipformer-ctc-zh` | `qwen3-0.6b-q4_k_m` | 关 | **1420 MB** | 0.583 s | 0.432 s | **1.015 s** | 达标（≤2048 MB / ≤2.5 s） |
| `qwen3-asr-0.6b` | `qwen3-0.6b-q4_k_m` | 关 | **2528 MB** | 2.558 s | 0.428 s | **2.986 s** | **超标**（触发 FR-50 自动降级关闭润色） |

### 3.3 评测分析与选型结论建议

1. **性能与 Prompt Lookup 收益显著**：
   - 在 i5-1135G7 上，KV Cache 复用 + 无损 Prompt Lookup Decoding 使 40 字润色从 `0.641s / 0.706s` 降至 **`0.357s / 0.420s`**（提速 **1.68×–1.80×**，Draft 采纳率 **73.2%–76.8%**），远低于 PRD 1.5s 门槛；即使 2 线程下仍仅 `0.519s / 0.712s`。
   - 开启与关闭 Lookup 在两款模型上的自纠率、回退率与三项安全红线指标完全一致。
2. **内存占用差异显著（`Qwen2.5-0.5B` 领先约 330 MB）**：
   - `qwen2.5-0.5b` 独立仅 **505 MB**，`qwen3-0.6b` 为 **838 MB**（因 Qwen3 词表与 KV 头配置更大）。
   - 与 `sensevoice-small` + 流式预览三模型同时加载，`qwen2.5-0.5b` 总计 **1049 MB**，`qwen3-0.6b` 总计 **1387 MB**，均满足 ≤1536 MB；与 `qwen3-asr-0.6b` 叠加均超 2 GB，验证了 FR-50 自动降级机制（先关预览、再关润色）是刚需。
3. **安全红线 100% 守住，护栏拦截精准**：
   - 全部 6 组运行中，**问句误回答 = 0、热词误改 = 0、核心数字误改 = 0**。
   - 查看 `polish_details.csv` 逐句明细，所有触发回退的案例（`qwen2.5-0.5b` 7 条、`qwen3-0.6b` 8 条）均为**模型实际出错被护栏成功拦截**（如口误自纠误保留旧值 A 丢弃新值 B，或把问句改成了肯定陈述句），无误杀正常润色输出。
4. **通用基座 0.5B/0.6B 的能力上限与 LoRA 微调建议**：
   - **已达标场景**：断句加标点、口吃/语气词清理（`嗯`/`呃`/`我我我`）、保持原意与热词/数字不改偏表现稳定（冗长口语类 15/15 全部通过护栏）。
   - **未达理想场景**：通用未微调基座对中文口误自纠（`"A 不是 B"` / `"A 哦不对 B"` / `"A 重说 B"`）理解不稳定，自纠成功率仅 **40.0%（`Qwen2.5-0.5B`）– 46.7%（`Qwen3-0.6B`）**；且对复合口语填充词（`"就是说"`、`"然后呢"`、`"那个"`）清理偏保守。
   - **建议**：若希望上线即具备高可靠口误自纠与口语精简效果，**强烈建议基于 `Qwen2.5-0.5B-Instruct`（内存最省、速度最快）或 `Qwen3-0.6B` 做 2000–5000 条中文口语轻度润色专项 LoRA/SFT 微调并合并回 Q4_K_M GGUF**，可零额外耗时/零额外内存开销，把自纠率从 ~45% 提升至 85%+；若需快速推进 M2 联调，亦可先以基座模型接入整条流水线与护栏，后续仅替换 `.gguf` 文件即可平滑升级。

---

## 4. 自动化测试与合规审计结果

| 检查项 | 结果 | 说明 |
| --- | --- | --- |
| `typeoffline.sln` Release 编译 | **通过（0 警告，0 错误）** | 含全部 7 个项目（Text/Core/Platform/App/Bench 及两个测试工程） |
| `VoiceInput.Text.Tests` | **113 / 113 通过**（0.2 s） | 含新增 `PolishGuardrailTests` 9 项（覆盖 FR-44/46/48/49 及 40 句 M0 润色集与附录 A 全量示例） |
| `VoiceInput.Core.Tests` | **49 / 49 通过**（126.6 s） | 含新增 `PolishCoreTests` 2 项（`llama.cpp` ABI 校验 + 真实 GGUF Lookup 加速与超时熔断）、3 档真实 ONNX 识别模型冒烟、60s 长音频、边说边识别、上下文、策略合并 |
| 零联网测试 `HC1_NoNetworkReferences` | **通过（17 个程序集，0 违规）** | 扫描 `NAudio.dll`、`sherpa-onnx.dll`、`typeoffline.dll`、`VoiceInput.Bench.dll`、`VoiceInput.Core.dll`、`VoiceInput.Platform.dll`、`VoiceInput.Text.dll` |
| 原生库 PE 导入表零网络审计 | **通过（0 网络 DLL）** | `native/win-x64/` 18 个 `llama/ggml/libomp` DLL 无 `ws2_32.dll`、`winhttp.dll`、`wininet.dll` 导入；已排除 `ggml-rpc.dll` 与 `llama-server` |
| 许可证与校验登记 | **完成** | 已更新 `docs/THIRD_PARTY_NOTICES.md`、`third_party/licenses/`、`scripts/models.sha256` |

---

## 5. 未执行 / 未解决事项与 M0 关卡待产品负责人确认项

### 5.1 未执行项（需真机人工或离线训练补齐）
1. **真人录音 ASR 基准测试（未执行）**：`corpus/` 下 170 句仍为 TTS 合成音频，尚未用 `VoiceInput.Bench record --corpus corpus` 录制真人语音；按 PRD 第 8 节 M0 关卡，最终 ASR 选型结论需在真人录音复测后锁定。
2. **多软件并发内存压测与 GUI/上屏人工验收（未执行）**：需人工在真实桌面同时打开 WPS、浏览器、企业微信，执行 `docs/MANUAL_TEST.md` 清单与 500 次稳定性压测（`VoiceInput.Bench stress`）。
3. **专项 LoRA 微调模型压测（未执行）**：本次 M0 完成了两款开源通用基座模型压测，尚未训练或压测 LoRA 微调版 GGUF。
4. **MSVC 运行库打包核验（待 M3 处理）**：PE 检查发现 `llama.dll`/`ggml*.dll` 依赖 `MSVCP140.dll`、`VCRUNTIME140.dll`、`VCRUNTIME140_1.dll`，在全新精简版 Win10 虚拟机上安装测试时需确认是否随包携带或随系统预装。

### 5.2 M0 关卡决策结论（已由产品负责人于 2026-12-03 确认）
1. **润色默认模型与路线**：首选 **`Qwen2.5-0.5B-Instruct`**（`qwen2.5-0.5b-instruct-q4_k_m.gguf`），先直接完成 M2 整机集成，后续可无缝替换同格式 LoRA/SFT 微调版 `.gguf`。
2. **安装包分发策略**：将 `qwen2.5-0.5b-instruct-q4_k_m.gguf` 直接打进默认完整安装包（`build-release.ps1` 默认携带，并保留 `-WithoutPolish` 参数以支持按需拆分扩展包）。
3. **ASR 搭配与 FunASR 商用许可**：产品负责人已书面确认 **FunASR（`sensevoice-small`）允许商用**，纳入 `full` / `official` 正式安装包。

---

## 6. M2 离线本地轻度润色整机集成与验证结果（2026-12-03）

### 6.1 M2 集成交付内容（FR-44–FR-51 / FR-31 / FR-43）

1. **核心处理管线与 FR-47 长段流水线并行**：
   - `src/VoiceInput.Core/Pipeline.cs`：严格按 PRD 6.3 顺序接入 `ITextPolisher`，实现 FR-46 短句直出、FR-48 两段确定性护栏与超时熔断无感回退、FR-49 热词/强制替换规则后置兜底、超长段（>160 有效字）按句边界自动切块防超时，以及 FR-51 同步保留 `RuleDraftText`；
   - `src/VoiceInput.Core/Incremental.cs`：实现 FR-47 长段口述后台预润色（录音 > 20 秒且检测到真实句间停顿 ≥ 500ms 时，在后台对已定稿前序段提前执行润色；已修正 `VadSegmenter` 双向 `0.25s` padding 对真实停顿时长的影响），松开后仅处理尾段并严格保序拼接；
   - `src/VoiceInput.Core/SelfTest.cs`：实现 `--selftest-polish` 独立子进程测算（以完整 10 秒音频触发真实峰值内存）与 `SelfTest.DecidePolishAndPreview` FR-50 自动降级决策（三模型全达标 → 优先关预览保润色 → 仍超限则关润色）。
2. **桌面端交互与企业管理集成**：
   - `src/VoiceInput.App/AppController.cs`：支持润色器常驻复用、运行时 FR-50 内存兜底降级、纯内存 `_lastRuleDraft` 原稿保存与退出清零（FR-51）；
   - `src/VoiceInput.App/FloatWindow.cs`：新增 `ShowPolishing()`，仅在真正调用本地 LLM 时将浮窗从“识别中”切换为“整理中”；
   - `src/VoiceInput.App/TrayIcon.cs`：托盘右键新增“复制最近一次未润色原稿”（FR-51，复制时写入 Win+V 历史排除标记）；
   - `src/VoiceInput.App/SettingsWindow.cs`：新增“轻度润色（自动/开/关）”与“润色模型”下拉项，完整支持管理员策略 `locked` 锁定（FR-31 / FR-38）；
   - `src/VoiceInput.App/OtherWindows.cs` / `UiKit.cs`：“关于”页展示当前润色模型、Lookup 状态与上次润色耗时（FR-43）；首次启动向导与设置页“重新运行性能自检”完整接入 FR-50 润色自检与结果展示。
3. **打包脚本与企业文档同步更新**：
   - 更新 `scripts/build-release.ps1`（默认版本 `1.2.0`，将 `sensevoice-small` 与 `qwen2.5-0.5b-instruct-q4_k_m.gguf` 打进默认安装包，PowerShell 语法解析 0 错误）、`installer/policy.sample.json`、`docs/THIRD_PARTY_NOTICES.md`、`docs/MANUAL_TEST.md`、`docs/SECURITY.md`、`docs/DEPLOYMENT.md`。

### 6.2 M2 实机自动化测试与自检子进程验证

| 验证项 | 结果 | 实测数据与说明 |
| --- | --- | --- |
| `typeoffline.sln` Release 全量编译 | **通过（0 警告，0 错误）** | 10 个工程全部编过（含 `typeoffline.dll`） |
| `VoiceInput.Text.Tests` | **113 / 113 通过**（0.3 s） | FR-15–FR-23 与 FR-44/46/48/49 全量单测 |
| `VoiceInput.Core.Tests` | **55 / 55 通过**（230.4 s） | 新增 6 项 M2 集成测试（`FR46_Pipeline_ShortTextSkipsPolisher`、`FR46_FR49_FR51_Pipeline_PolishPostOrderAndRawDraft`、`FR48_FR42_Pipeline_GuardrailAndTimeoutFallbackNoTextInLogs`、`FR47_Incremental_LongAudioPrePolishInOrder`、`FR50_SelfTest_AutoDowngradePriority`、`FR44_FR49_RealPipeline_Qwen25EndToEnd`），全部通过 |
| 零联网扫描 `HC1_NoNetworkReferences` | **通过（17 个程序集，0 违规）** | 覆盖更新后的 `typeoffline.dll`、`VoiceInput.Core.dll`、`VoiceInput.Text.dll` 等全部产物 |
| `typeoffline.dll --selftest-polish`（默认三模型：`sensevoice-small` + `streaming-zipformer-zh` + `qwen2.5-0.5b`） | **通过（达标，三模型全开）** | 加载 `2.06 s`，40 字润色中位 **`0.49 s`**（≤2.0 s），ASR+润色 **`818 MB`**，三模型齐开 **`1045 MB`**（≤1536 MB） |
| `typeoffline.dll --selftest-polish`（高内存档：`qwen3-asr-0.6b` + `qwen2.5-0.5b`） | **通过（触发 FR-50 自动降级）** | 加载 `2.74 s`，40 字润色中位 `0.47 s`，叠加峰值 **`2118 MB`**（>2048 MB，自动关闭润色回退规则版） |
| `scripts/build-release.ps1` 语法校验 | **通过（0 错误）** | 未执行实际自包含发布与 MSI 构建（待需要打正式安装包时运行） |

### 6.3 剩余待执行项（需真机人工操作或离线发布）
1. **桌面 GUI 与办公软件人工验收（未执行）**：在真机桌面按 `docs/MANUAL_TEST.md` 逐项验证浮窗“识别中 → 整理中”、托盘一键复制未润色原稿、企业微信/OA/WPS 上屏、多屏 DPI 与多软件并发内存压力。
2. **干净 Win10 虚拟机安装验收（未执行）**：使用已生成的 v1.2.0 MSI（含 `app1.cab`–`app3.cab`）在干净 Win10 上验证 `msiexec /qn`、策略下发及 MSVC 运行库（`MSVCP140.dll`/`VCRUNTIME140.dll`）依赖情况。
3. **真人录音 ASR 基准与可选 LoRA 微调（未执行）**：如需提升通用基座 40% 的口误自纠率，后续可训练专项 LoRA 微调版 GGUF 直接替换 `models/polish/qwen2.5-0.5b-instruct-q4_k_m.gguf`。

---

## 7. v1.2.0 正式打包交付物与校验结果（2026-12-03）

### 7.1 打包过程中发现并修复的工程问题
1. **> 2GB MS-CAB 单卷上限**：`full` 版纳入 `Qwen2.5-0.5B` 后总未压缩体积 2,357 MB（543 个文件），已升级 `installer/build_msi.py` 为 WiX 3.14 `<MediaTemplate MaximumUncompressedMediaSize="1100" CabinetTemplate="app{0}.cab" />` 自动分卷（生成 `app1.cab` / `app2.cab` / `app3.cab`），并同步更新 `scripts/build-release.ps1` 与 `docs/DEPLOYMENT.md`。
2. **原生 Windows ICE 校验修复（ICE38 / ICE43 / ICE57）**：首次在原生 Windows 开启完整 WiX ICE 校验时捕获了原 `c_shortcut` 的 `ProgramMenuFolder` + `HKLM` KeyPath 规范错误；已改为绑定在 `typeoffline.exe` 组件上的 `Advertise="yes"` 开始菜单快捷方式（配 `StartMenuIcon.exe` 满足 ICE50），**完整原生 Windows ICE 校验 0 错误通过**。
3. **离线自包含发布与同盘临时目录**：`scripts/build-release.ps1` 新增 `-OfflineRuntime` 离线自包含运行库组装（复用本机 `.NET 8.0.34` 运行库，零联网访问）；`installer/build_msi.py` 将 WiX 临时目录固定到输出同盘 `_wix_tmp` 避免写满系统 C 盘。

### 7.2 打包后校验结果
- **发布目录零联网扫描**：`NoNetworkTests.HC1_NoNetworkReferences`（`OVI_PUBLISH_DIR=dist\typeoffline`）扫描 **30 个程序集，0 违规**；`VoiceInput.Text.Tests` 113/113、`VoiceInput.Core.Tests` 55/55 全通过。
- **原生 Windows MSI 校验**：WiX `light.exe` 完整 ICE 校验通过（0 错误）；`verify_msi` 通过（`RemoveExistingProducts=1401`，543 个文件，代码页 936，GBK 中文字段 `['已安装更新的版本。']` 完整无乱码）。
- **无全局 .NET 环境自包含直跑校验**（`DOTNET_ROOT=""`、`DOTNET_MULTILEVEL_LOOKUP="0"`）：
  - `dist\typeoffline\VoiceInput.Bench.exe hwinfo`：退出码 0（自包含 `.NET 8.0.34`）；
  - `dist\typeoffline\typeoffline.exe`（`FileVersion 1.2.0.0 / ProductVersion 1.2.0`）直跑 `--selftest-polish`（`sensevoice-small` + `streaming-zipformer-zh` + `qwen2.5-0.5b-instruct-q4_k_m`）：退出码 0，加载 `1.60 s`，40 字中位 **`0.354 s`**，ASR+润色 **`820 MB`**，三模型齐开 **`1043 MB`**（达标）。

### 7.3 交付物与 SHA-256（见 `dist/SHA256SUMS-1.2.0.txt`）

| 文件 | 大小 | SHA-256 | 说明 |
| --- | --- | --- | --- |
| `dist/typeoffline-1.2.0-win-x64-portable.zip` | 1,900.10 MB | `32c210a5093d434ac9411b7e22e1d6b71ecefc79bd03c1e3ca40e0cc43d2b971` | 免安装便携版（内置 `portable.txt`，数据存程序目录 `data\`） |
| `dist/typeoffline-1.2.0-win-x64.msi` | 0.20 MB | `5bddff24399cede98ec77a3d20b103d49c2d28fd82bc8562313b19370b25c8ec` | WiX 3.14 企业级 MSI（**须与 `app1.cab`–`app3.cab` 放同一文件夹**） |
| `dist/app1.cab` | 630.53 MB | `1d82c4c1e16ff6437891a65d8b493ee4b2bfbb1c64ff96501eef73912e5c6add` | MSI 外置分卷 1 |
| `dist/app2.cab` | 801.69 MB | `34d2c2ff86acfdea5bf36010762014ff11f405852cee80eb754c72bfc1c0133a` | MSI 外置分卷 2 |
| `dist/app3.cab` | 463.51 MB | `a2192e3c618dedb2c541cc7746544da664d241ab98532c3dae435bde834c72bd` | MSI 外置分卷 3 |

---

## 8. v1.3.0 金融与政企高精度离线正式版（`precision`）交付与验收（2026-12-05）

### 8.1 核心升级与瘦身策略
1. **主力纠错润色升级为自训 1.5B SFT 模型**：以 `Qwen2.5-1.5B-Instruct` 全精度 BF16 LoRA 微调 + 中文 32-chunk iMatrix `Q4_K_M` 量化产出 `qwen2.5-1.5b-asr-correct-q4_k_m.gguf`（`940.37 MB`，Apache-2.0，SHA-256 `9fa2e1b5719ffef8f1a955292d0683b99143ef79cd9458374ccdbb5a7932b230`）；四套留出 CPU 评测结果：
   - 30 句盲测同音/多音字/专词：`23/30 (76.7%)`，CER `8.06% → 2.63%`（-67%），`fallback=0/30`，中位 `626 ms`；
   - 100 句扩展留出测试：`96/100 (96.0%)`，CER `3.51% → 0.19%`（-95%），`fallback=0/100`；
   - 50 句金融行业专词留出测试（零热词纯模型）：由基座 `6/50 (12.0%)`（CER `10.15%`）跃升至 **`38/50 (76.0%)`**（CER `1.68%`），`fallback=0/50`；
   - 40 句 M0 润色基准：口误自纠由 `46.7%` 升至 **`14/15 (93.3%)`**，安全红线 `0/0/0`。
2. **默认配置与工程优化**：
   - 短句直出阈值 `PolishShortTextThreshold` 默认由 `12` 字下调至 **`4` 字**（5–12 字中短句进入纠错，极短回复如“好的/收到”仍 0 延迟直出）；
   - 新增非侵入式随包内置热词 `lexicon\default_hotwords.txt`（精选 3 字及以上无歧义金融/政企通用专词，优先级低于企业与个人词库；故意排除易碰撞 2 字短词交由 SFT 上下文处理，杜绝日常误替换）；
   - `SelfTest.PolishMemoryLimitMb` 为 1.5B 高精度模型启用 `2,048 MB` 内存上限（防止桌面 WPF 常驻开销触发快速档 `1,536 MB` 误降级）；
   - `scripts/build-release.ps1` 新增 `-Edition precision` 精简规格：仅打入 `silero_vad.onnx`（0.61 MB）+ `sensevoice-small`（228.15 MB）+ `qwen2.5-1.5b-asr-correct-q4_k_m.gguf`（940.37 MB），总包体由 v1.2.0 的 `1,900.10 MB` 瘦身至 **`1,159.30 MB`**（缩减 **740.8 MB / 39%**），且 MSI 只需**单卷外置 `app.cab`**（不再分 3 卷）。

### 8.2 打包后验收结果
- **编译与全套单测**：`typeoffline.sln` Release 0 警告 0 错误；`VoiceInput.Text.Tests` **115/115**（含 156 条内置金融热词 0 误替换回归与 4 字分流单测）；`VoiceInput.Core.Tests` **56/56**（含内置词库优先级合并与 1.5B 内存上限单测）。
- **发布目录零联网与原生库审计**：`NoNetworkTests.HC1_NoNetworkReferences`（`OVI_PUBLISH_DIR=dist\typeoffline`）扫描 **30 个程序集，0 违规**；原生目录 `ggml-rpc.dll` / `llama-server.exe` 计数为 **0**。
- **原生 Windows MSI 与 ICE 校验**：WiX 3.14 `light.exe` 完整原生 ICE 校验 **0 错误通过**；`verify_msi` 通过（`RemoveExistingProducts=1401`，**530 个文件**，代码页 936，GBK 中文字段 `['已安装更新的版本。']` 正常）。
- **无全局 `.NET` 环境自包含直跑冒烟**（`DOTNET_ROOT=""`、`DOTNET_MULTILEVEL_LOOKUP="0"`、`PATH=C:\Windows\System32;C:\Windows`）：
  - `dist\typeoffline\VoiceInput.Bench.exe hwinfo`：退出码 `0`（自包含 `.NET 8.0.34`）；
  - `dist\typeoffline\typeoffline.exe`（`ProductVersion 1.3.0`）`--selftest-model sensevoice-small`：退出码 `0`，加载 `1.62 s`，10 秒音频 **`0.410 s`**，峰值 **`359.6 MB`**；
  - `dist\typeoffline\typeoffline.exe --selftest-polish qwen2.5-1.5b-asr-correct-q4_k_m sensevoice-small none 4`：退出码 `0`，加载 `3.25 s`，40 字中位 **`0.708 s`**（≤2.0 s），叠加峰值 **`1,431.4 MB`**（达标）。

### 8.3 v1.3.0 交付物与 SHA-256（见 `dist/SHA256SUMS-1.3.0.txt`）

| 文件 | 大小 | SHA-256 | 说明 |
| --- | --- | --- | --- |
| `dist/typeoffline-1.3.0-win-x64-portable.zip` | 1,159.30 MB | `63d8310b1a6e387eb61b53abcc119aabe9209eca847244a26331a2a1814a4a4d` | 免安装便携版（内置 `portable.txt` 与金融行业默认热词） |
| `dist/typeoffline-1.3.0-win-x64.msi` | 0.20 MB | `a17b6db48959a9ce027577ad9a5eb8a3766d08c894edf55ddef01a67273f86c7` | WiX 3.14 企业级 MSI（**须与 `app.cab` 放同一文件夹**） |
| `dist/app.cab` | 1,156.19 MB | `86a479880726c0ce3b4e9c80115ac110a6ee794a2da13c3d58dcdac8278bd5d4` | MSI 外置单卷资源包 |

---

## 9. v1.4.0 正式打包交付与验收结果（2026-12-05）

### 9.1 v1.4.0 新增能力（Phase 1 + Phase 2 合并落地）
1. **R-01 现代卡片式设置中心**：重构 `SettingsWindow` 为左侧 4 栏纯语音导航（语音输入 / 热词与词库 / 识别与高级 / 关于与隐私）+ 白色圆角分组卡片 + 自绘圆角 Toggle 开关 + 修改即刻自动保存生效；保留托盘右键复制未润色原稿与策略锁定置灰。
2. **R-02 双模式快捷键（零键盘钩子）**：长按模式默认保留 `右 Ctrl`，免按模式支持独立单键点击录制（按一次开始说话，再按快捷键结束，Esc 取消；未设独立键时默认保留双击长按键进入免按）。
3. **R-03 长专词同韵容错 + 前置词库纠偏 + 央国企司库词库扩充**：对 ≥4 字长专词放宽最多 1 字同韵异声母容错（修复子串热词锁死复合词边界），2–3 字短词维持严格标准；管线增加润色前词库纠偏防止生疏专词先被 LLM 改偏；内置安全热词扩充至 **175 条**（增补 19 条司库/国资监管专词，设置页支持一键开关）。
4. **R-04 纯本地个人专词记忆（默认开启）**：仅在本机 `%LocalAppData%\typeoffline\learned_lexicon.json` 沉淀低频专词词频（不存整句与录音），自动出现 2 次或历史改错 1 次即晋升；设置页可视化查看、单条删除、一键清空，关闭即物理删除文件且支持策略锁定。
5. **R-05 音韵倒排候选召回与 1.5B 动态注入**：`< 2 ms` 召回 Top-5 同音/同韵候选专词注入 `<ctx>` 通道（附防回声清理）。

### 9.2 打包后验收结果
- **编译与全套单测**：`typeoffline.sln` Release（`Version=1.4.0`）**0 警告，0 错误**；`VoiceInput.Text.Tests` **118/118**（内置金融/司库热词 0 误替换、R-03/04/05 单测全过）；`VoiceInput.Core.Tests` **59/59**（含真实 1.5B SFT 端到端 5/5 用例：私募/丝库国资监管平台→司库国资监管平台、国资委私募体系→司库体系、私募基金零误伤、自动学到新词“华东财资数据中台”并纠回“才字”）。
- **发布目录零联网与原生库审计**：`NoNetworkTests.HC1_NoNetworkReferences`（`OVI_PUBLISH_DIR=dist\typeoffline`）扫描 **30 个程序集，0 违规**；禁用原生文件（`ggml-rpc.dll` / `llama-server.exe`）计数 **`0`**。
- **原生 Windows MSI 与 ICE 校验**：WiX 3.14 `light.exe` 完整原生 ICE 校验 **0 错误通过**；`verify_msi` 通过（**532 个文件**，`RemoveExistingProducts=1401`，代码页 `936`，GBK 中文 `['已安装更新的版本。']` 正常）。
- **无全局 `.NET` 环境自包含直跑冒烟**（`DOTNET_ROOT=""`、`DOTNET_MULTILEVEL_LOOKUP="0"`、`PATH=C:\Windows\System32;C:\Windows`）：
  - `dist\typeoffline\VoiceInput.Bench.exe hwinfo`：退出码 `0`（自包含 `.NET 8.0.34`）；
  - `dist\typeoffline\typeoffline.exe`（`ProductVersion 1.4.0`）`--selftest-model sensevoice-small`：退出码 `0`，峰值 **`364.4 MB`**；
  - `dist\typeoffline\typeoffline.exe --selftest-polish qwen2.5-1.5b-asr-correct-q4_k_m sensevoice-small none 4`：退出码 `0`，40 字中位 **`0.939 s`**（≤2.0 s），叠加峰值 **`1,433.2 MB`**（达标）。

### 9.3 v1.4.0 交付物与 SHA-256（见 `dist/SHA256SUMS-1.4.0.txt`）

| 文件 | 大小 | SHA-256 | 说明 |
| --- | --- | --- | --- |
| `dist/typeoffline-1.4.0-win-x64-portable.zip` | 1,159.34 MB | `b265f9c82e8c03b54a351181c503568c1d64e0812719411514124004ed69e49b` | 免安装便携版（内置 `portable.txt` 与金融/司库行业默认热词） |
| `dist/typeoffline-1.4.0-win-x64.msi` | 0.20 MB | `a683e41ae8cad7c727b91d82c18e7980b46f90cf790c01df17f88a0e1c7a820b` | WiX 3.14 企业级 MSI（**须与 `app.cab` 放同一文件夹**） |
| `dist/app.cab` | 1,156.24 MB | `d5cbcdca9129d5d6c14e75d7cf4c2a011d1bd54c8996ba990f3574d7cd6d17cd` | MSI 外置单卷资源包 |

---

## 10. v1.5.0（P1 体验精修 + 对抗性测试版）正式交付与验收结果（2026-12-06）

### 10.1 v1.5.0 新增能力
1. **P1-1 现代深色胶囊声波浮窗与 3 步卡片式首次向导**：12 柱蓝青渐变 30fps 平滑动态声波、识别/智能整理双色三点脉冲动效；免按模式右侧提供「✓ 完成 / × 取消」胶囊按钮（动态切换 `WS_EX_TRANSPARENT` + `SWP_FRAMECHANGED` 配合 `WM_MOUSEACTIVATE = MA_NOACTIVATE` 绝不抢目标输入框焦点）；纯函数多屏负坐标与 100%–200% DPI 定位钳位；同步升级 3 步现代向导。
2. **P1-2 个人热词与替换规则抗脏数据批量导入/导出**：自动识别 UTF-8 BOM / UTF-16 LE&BE / 严格 UTF-8 / **GBK（CP936，兼容中文 Excel 导出的 CSV）**；拦截二进制文件与 >5MB 超限文件、清洗零宽与双向欺骗字符、支持 RFC-4180 CSV/TSV/顿号行、规则冲突保留原规则不覆盖；加固设置窗口切 Tab/直接关闭 `×` 自动刷盘未失焦编辑。
3. **P1-3 零分配 300ms 环形预缓冲与蓝牙/慢启动防护**：`AudioPreRollRing`（固定 19.2 KB，消除空闲 GC 分配，`Drain`/`Clear`/`Dispose` 物理擦零底层内存守住 HC-4）；常开模式 1.5s 无回调假活自动重建采集流；修复 `Dispose()` 后后台重连竞态；自动监测冷启动与首帧延迟、识别蓝牙耳麦并在设置页给出非打扰式一键开启建议横幅。

### 10.2 打包后验收结果
- **编译与全量+对抗性测试**：`typeoffline.sln` Release **0 警告，0 错误**；`VoiceInput.Text.Tests` **123/123**（含 5 组 P1-2 对抗测试：假 EXE/PNG/5MB 炸弹/GBK&UTF-16/双向字符/6000 行封顶/冲突保护/真实磁盘文件）；`VoiceInput.Core.Tests` **64/64**（含 5 组 P1-1/P1-3 对抗测试：NaN/Infinity 爆音波纹、负坐标多屏与 4K DPI 钳位、环形缓冲 16 圈绕回爆冲与物理擦零、蓝牙慢启动、销毁竞态与 350ms 并发写入压测）。
- **发布目录零联网与原生库审计**：`NoNetworkTests.HC1_NoNetworkReferences`（`OVI_PUBLISH_DIR=dist\typeoffline`）扫描 **30 个程序集，0 违规**；禁用原生文件（`ggml-rpc.dll` / `llama-server.exe`）计数 **`0`**；内置热词验证 **175 条**。
- **原生 Windows MSI 与 ICE 校验**：WiX 3.14 `light.exe` 完整原生 ICE 校验 **0 错误通过**；`verify_msi` 通过（**532 个文件**，`RemoveExistingProducts=1401`，代码页 `936`，GBK 中文 `['已安装更新的版本。']` 正常）。
- **无全局 `.NET` 环境自包含直跑冒烟**（`DOTNET_ROOT=""`、`DOTNET_MULTILEVEL_LOOKUP="0"`、`PATH=C:\Windows\System32;C:\Windows`）：
  - `dist\typeoffline\VoiceInput.Bench.exe hwinfo`：退出码 `0`（自包含 `.NET 8.0.34`）；
  - `dist\typeoffline\typeoffline.exe`（`ProductVersion 1.5.0`）`--selftest-model sensevoice-small`：退出码 `0`，加载 `1.95 s`，10 秒音频 **`0.611 s`**，峰值 **`361.6 MB`**；
  - `dist\typeoffline\typeoffline.exe --selftest-polish qwen2.5-1.5b-asr-correct-q4_k_m sensevoice-small none 4`：退出码 `0`，加载 `2.24 s`，40 字中位 **`0.852 s`**（≤2.0 s），叠加峰值 **`1,427.1 MB`**（达标）。

### 10.3 v1.5.0 交付物与 SHA-256（见 `dist/SHA256SUMS-1.5.0.txt`）

| 文件 | 大小 | SHA-256 | 说明 |
| --- | --- | --- | --- |
| `dist/typeoffline-1.5.0-win-x64-portable.zip` | 1,159.36 MB | `a50222ac43c124beded777b32fc70dfff393e39b281fb7f36412c9014c34c616` | 免安装便携版（内置 `portable.txt` 与金融/司库行业默认热词） |
| `dist/typeoffline-1.5.0-win-x64.msi` | 0.20 MB | `87f3c3303a767b2167031a95bde329cd1c9b7b2c24d04b619efa0c6c73cff4ad` | WiX 3.14 企业级 MSI（**须与 `app.cab` 放同一文件夹**，支持覆盖升级旧版） |
| `dist/app.cab` | 1,156.26 MB | `014d54b1471173ce8db8a9fd82c5adb382acd02dfe3b41dae5a5b99bba823bd9` | MSI 外置单卷资源包 |
