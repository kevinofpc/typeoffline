# 第三方组件与模型许可证登记（THIRD_PARTY_NOTICES）

PRD 硬约束 2：第三方代码和模型必须是允许商用的许可证，全部登记在此。许可证原文见安装目录 `licenses\`（源码仓库 `third_party/licenses/`）。

## 一、随程序发布的代码与数据

| 组件 | 版本 | 用途 | 许可证 | 进安装包 | 形式 |
| --- | --- | --- | --- | --- | --- |
| .NET 运行库（含 WPF） | 8.0.x | 自包含运行库（v2.3.0 起已移除 Windows Forms 依赖） | MIT | 是 | 自包含发布二进制 |
| sherpa-onnx C# 绑定 | v2.0.1 | 语音识别、VAD 的 C# 接口 | Apache-2.0 | 是 | 源码内置于 `third_party/SherpaOnnx/`，有 1 处修改（见该目录 `README.vendor.md`） |
| sherpa-onnx 原生库 `sherpa-onnx-c-api.dll` | v2.0.1（win-x64 MT Release no-tts） | 识别推理与神经降噪 | Apache-2.0 | 是 | 二进制，GitHub 官方发布 |
| ONNX Runtime `onnxruntime.dll` | 随 sherpa-onnx v2.0.1（v1.28.2） | 推理引擎与 v2.4.0 Direct SenseVoice CTC 推理 | MIT | 是 | 二进制，随 sherpa-onnx 发布 |
| llama.cpp 原生库 `llama.dll`、`ggml*.dll`、`ggml-vulkan.dll` | b12921（win-vulkan-x64，严格排除 `ggml-rpc.dll`/`llama-server`） | M2/v2.4.0 离线本地语义纠错进程内推理（支持 CPU 与可选 Vulkan 核显/独显加速，零 Socket） | MIT | 是 | 二进制，GitHub 官方发布（许可见 `licenses/llama.cpp-LICENSE.txt`） |
| LLVM OpenMP 运行库 `libomp.dll` | 随 llama.cpp b12921 | llama.cpp CPU 多线程并行计算 | Apache-2.0 WITH LLVM-exception | 是 | 二进制（许可见 `licenses/LLVM-OpenMP-LICENSE.txt`） |
| NAudio（NAudio.Core + NAudio.WinMM） | 2.2.1 | 录音 | MIT | 是 | 源码内置于 `third_party/NAudio/`，未修改 |
| pypinyin 拼音数据 | 0.55.0 | 拼音模糊替换（FR-23） | MIT | 是 | 由 `scripts/datagen/gen_text_data.py` 导出的字表 `Data/pinyin.txt` |
| jieba 词典 | 0.42.1 | 常用词保护（FR-23） | MIT | 是 | 由同一脚本导出的 `Data/common_words.txt` |
| OpenCC 词典（TSCharacters、TSPhrases） | 取自 opencc-python-reimplemented 0.1.7 | 繁体→简体（Qwen3-ASR 偶尔输出繁体） | Apache-2.0 | 是 | 由 `scripts/datagen/gen_t2s.py` 导出的 `Data/t2s.txt` |

本程序**不依赖任何 NuGet 包**（所有第三方托管代码以源码形式内置）。测试工程在 `/p:UseRealXunit=true` 时可选择引用 xunit（Apache-2.0），仅用于开发期测试，不进安装包。

## 二、模型

发布脚本支持三种打包规格：
- **`precision`（v1.3.0 默认，金融/政企高精度精简版）**：内置 SenseVoice Small + Silero VAD + 自训语音专精纠错微调模型 `qwen2.5-1.5b-asr-correct-q4_k_m.gguf`（Apache-2.0）+ 内置金融/政企通用无歧义行业热词（`lexicon/default_hotwords.txt`）。
- **`full`（全量对比版）**：内置 Qwen3-ASR + SenseVoice Small + Zipformer CTC + 流式预览 Zipformer + Silero VAD + 轻度润色 Qwen2.5-0.5B-Instruct（可通过 `-WithoutPolish` 剥离为扩展包）。
- **`official`（通用双模型版）**：内置 Qwen3-ASR + SenseVoice Small + Silero VAD + 轻度润色 Qwen2.5-0.5B-Instruct（可通过 `-WithoutPolish` 剥离）。

| 模型 | 用途 | 许可证 | 备注 | `precision` 版 | `full` 版 | `official` 版 |
| --- | --- | --- | --- | --- | --- | --- |
| sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25 | 定稿识别（备选重型档） | Qwen3-ASR 权重 Apache-2.0（QwenLM/Qwen3-ASR）；ONNX 导出仓库（Wasser1462/Qwen3-ASR-onnx）未单列许可证 | 仅纳入 `full`/`official` 版；`precision` 版采用 SenseVoice Small + 1.5B SFT 替代 | 否 | 是 | 是 |
| silero_vad.onnx | 静音检测 | MIT（snakers4/silero-vad） | 允许商用 | 是 | 是 | 是 |
| gtcrn_simple.onnx | v2.2.0 离线/流式神经语音降噪（~524 KB） | MIT（Xiaobin-Rong/gtcrn，k2-fsa/sherpa-onnx 导出） | 允许商用；压制非稳态办公噪声与远场混响 | 是 | 是 | 是 |
| 3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx | v2.2.0 本地主说话人声纹门控（~27 MB） | Apache-2.0（alibaba-damo-academy/3D-Speaker，k2-fsa/sherpa-onnx 导出） | 允许商用；默认关闭，按需 5 秒建档仅存 192 维不可逆向量 | 是 | 是 | 是 |
| sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17（只用 `model.int8.onnx`） | 定稿识别（快速低内存档，v1.3.0 主力 ASR） | FunASR Model License（含模型目录下 `LICENSE` 原文） | **已由产品负责人确认允许商用**，纳入正式安装包 | 是 | 是 | 是 |
| sherpa-onnx-zipformer-ctc-zh-int8-2025-07-03 | 定稿识别（备选，仅中文） | icefall 代码 Apache-2.0（见 `licenses/icefall-LICENSE.txt`）；训练数据许可见模型 README | 纳入 `full` 版 | 否 | 是 | 否 |
| sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30 | 实时预览（M2，中文流式） | icefall 代码 Apache-2.0（见 `licenses/icefall-LICENSE.txt`） | 纳入 `full` 版，支持录音时实时预览浮窗 | 否 | 是 | 否 |
| sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2025-09-09 | 基准对比模型 | FunASR Model License | 仅开发期基准测试使用 | 否 | 否 | 否 |
| sherpa-onnx-funasr-nano-int8-2025-12-30 | 准确率参照模型 | 许可不明确 | 仅开发期基准测试使用，不进任何安装包 | 否 | 否 | 否 |
| sherpa-onnx-streaming-paraformer-bilingual-zh-en | 实时预览对比候选 | FunASR Model License | 仅开发期基准测试使用 | 否 | 否 | 否 |
| Qwen2.5-0.5B-Instruct-GGUF（`qwen2.5-0.5b-instruct-q4_k_m.gguf`） | M2 离线本地轻度润色轻量档（约 469MB） | Apache-2.0（Qwen/Qwen2.5-0.5B-Instruct-GGUF） | 允许商用；纳入 `full`/`official` 版 | 否 | 是 | 是 |
| Qwen2.5-1.5B-Instruct-GGUF（`qwen2.5-1.5b-instruct-q4_k_m.gguf`） | 高精度同音/多音字/专词纠错基座（约 1066MB） | Apache-2.0（Qwen/Qwen2.5-1.5B-Instruct-GGUF） | 允许商用；自训练 LoRA 基座，不直接随包 | 否 | 否 | 否 |
| Qwen2.5-1.5B 语音专精纠错 SFT（`qwen2.5-1.5b-asr-correct-q4_k_m.gguf`） | 金融/政企/通用中文语音纠错与轻度润色自训微调模型（约 940MB） | Apache-2.0（基于 Qwen/Qwen2.5-1.5B-Instruct LoRA 微调与 iMatrix Q4_K_M 量化） | 允许商用；**v1.3.0 `precision` 版主力纠错润色模型** | **是** | 否 | 否 |
| shibing624/chinese-text-correction-1.5b（`chinese-text-correction-1.5b.Q4_K_M.gguf`） | 中文文本纠错专精微调候选（约 940MB） | Apache-2.0（shibing624/chinese-text-correction-1.5b，QuantFactory GGUF 量化） | 允许商用；原生低意译纠错专精与继续微调备选起点 | 否 | 否 | 否 |
| sherpa-onnx-paraformer-zh-2023-09-14（`model.int8.onnx`） | 定稿识别备选（中文大杯，约 232MB） | Apache-2.0 / FunASR 模型协议（已确认允许商用） | 无内置标点，需搭配本地润色模型使用；基准对比候选 | 否 | 否 | 否 |
| Qwen3-0.6B-GGUF（`Qwen3-0.6B-Q4_K_M.gguf`，关思考模式） | M2 离线本地轻度润色备选（约 378MB） | Apache-2.0（Qwen/Qwen3-0.6B，unsloth GGUF 量化） | 允许商用；仅作 M0 基准对比与可选扩展模型，不默认随包 | 否 | 否 | 否 |

## 三、只在开发/构建期使用、不随程序发布的工具

| 组件 | 用途 | 许可证 |
| --- | --- | --- |
| WiX Toolset 3.14 | 构建与校验 Windows MSI 安装包 | Microsoft Reciprocal License (MS-RL) |
| Kokoro v1.1-zh（kokoro-int8-multi-lang-v1_1） | 合成测试语料音频、内置 10 秒自检音频 `Assets/selftest_10s.wav` | Apache-2.0 |
| MeloTTS zh_en（vits-melo-tts-zh_en） | 合成中英混合测试句 | MIT |
| sherpa-onnx Python 包 | 运行上述两个 TTS | Apache-2.0 |
| Pillow | 生成临时应用/托盘图标 | MIT-CMU (HPND) |

内置的 `Assets/selftest_10s.wav` 由 Kokoro（Apache-2.0）合成，可随程序分发。
