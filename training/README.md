# typeoffline 单机离线高精度语音纠错微调流水线（Qwen2.5-1.5B LoRA/SFT）

本目录提供一套完整的离线高精度语音纠错与轻度润色微调方案，目标是在 **单机纯 CPU（i5 + 8GB，≤ 1.45 GB 常驻内存、≤ 1.3 s 延迟）** 上实现：
- **≥ 80% 同音 / 模糊音 / 多音字 / 地名专词纠错率**（相比基座 `46.7% → 60.0%` 跨越式提升）；
- **零意译 / 零扩写**（严格保护简称如 `专票`/`人资部`/`等保三级`、问句不回答、数字日期不篡改）；
- **≥ 85% 口误自纠率**（`"A 哦不对 B"` 准确删旧留新）+ 光标前文 `<ctx>` 消歧且 **0 复述上文**；
- 产物为单个 **~940 MB `Q4_K_M` GGUF** 文件，放进 `models/polish/qwen2.5-1.5b-asr-correct-q4_k_m.gguf` 后，客户端自动识别为 `PolishPromptProfile.AsrCorrectorSft` 协议并优先启用，**无需修改一行 C# 代码**。

---

## 一、端到端四步流程

### 步骤 1：本地生成零泄漏微调数据集（纯 Python，CPU 3 秒完成）
```bash
python training/build_dataset.py --out training/data --train-size 6400 --val-size 600 --seed 20261204
```
生成文件：
- `training/data/train.jsonl`（6,400 条，7 大能力分层配比）
- `training/data/val.jsonl`（600 条，用于监控早停与选最佳检查点）
- `training/data/test_100.json`（100 条全新留出评测集，覆盖同音模糊 25 + 多音字 20 + 地名专词 20 + 光标前文 15 + 抗意译保真 20）
- `training/data/stats.json`（自动断言与 `corpus/homophone/cases.json`、`corpus/polish/cases.json`、`test_100.json` **0 泄漏**）

### 步骤 2：在单张 GPU（RTX 3090 / 4090 / L4 / A10 / T4）上执行 LoRA 微调（约 10–25 分钟）
```bash
pip install -r training/requirements.txt

# 推荐方案 A（24GB 显存，混入 4000 条开源中文纠错进一步强化同音泛化，Apache-2.0）：
python training/train_lora.py \
  --base-model Qwen/Qwen2.5-1.5B-Instruct \
  --train training/data/train.jsonl \
  --val training/data/val.jsonl \
  --mix-public 4000 \
  --epochs 3 \
  --batch-size 8 \
  --grad-accum 4 \
  --lr 2e-4 \
  --merge

# 推荐方案 B（基于已微调过的 Apache-2.0 中文纠错模型做继续微调，收敛更快）：
python training/train_lora.py \
  --base-model shibing624/chinese-text-correction-1.5b \
  --train training/data/train.jsonl \
  --val training/data/val.jsonl \
  --epochs 2 \
  --lr 1e-4 \
  --merge

# 12–16GB 显存（RTX 3060 / 4060 / Colab T4）请追加 --qlora：
python training/train_lora.py \
  --base-model Qwen/Qwen2.5-1.5B-Instruct \
  --train training/data/train.jsonl \
  --val training/data/val.jsonl \
  --qlora --batch-size 4 --grad-accum 8 --epochs 3 --merge
```

### 步骤 3：导出为 `Q4_K_M` GGUF（强烈建议加 `imatrix` 中文重要性校准）
Linux / GPU 服务器：
```bash
bash training/export_gguf.sh \
  training/output/qwen25-1.5b-asr-correct/merged_hf \
  /path/to/llama.cpp \
  imatrix
```
Windows 本机：
```powershell
powershell -ExecutionPolicy Bypass -File training\export_gguf.ps1 `
  -MergedDir training\output\qwen25-1.5b-asr-correct\merged_hf `
  -LlamaCppDir D:\tools\llama.cpp `
  -UseImatrix
```

### 步骤 4：放回客户端并跑三套真机验收门槛
将生成的 `qwen2.5-1.5b-asr-correct-q4_k_m.gguf` 复制到 `models/polish/`，运行：
```powershell
# 1) 30 句同音/多音字/专词/前文消歧
VoiceInput.Bench homophone-bench --cases corpus\homophone\cases.json --models models --polish-model qwen2.5-1.5b-asr-correct-q4_k_m --threads 4 --lookup on
# 2) 100 句全新扩展留出集
VoiceInput.Bench homophone-bench --cases training\data\test_100.json --models models --polish-model qwen2.5-1.5b-asr-correct-q4_k_m --threads 4 --lookup on
# 3) 40 句 M0 口误自纠/安全红线 + ASR 叠加内存
VoiceInput.Bench polish-bench --corpus corpus --models models --polish-model qwen2.5-1.5b-asr-correct-q4_k_m --asr sensevoice-small,paraformer-zh --threads 4 --lookup on
```

## 二、上线验收门槛

| 指标 | 基座 0.5B | 升级基座 1.5B | 专精 CTC 1.5B | 自训 SFT 1.5B 验收目标 |
| --- | --- | --- | --- | --- |
| 30 句同音/多音字/专词/前文纠对率 | 16.7% | 60.0% | 53.3% | **≥ 80.0%** |
| 30 句纠错后 CER（原稿 8.06%） | 10.87% | 5.47% | 5.10% | **≤ 2.50%** |
| 100 句留出集（含 20 句抗意译）通过率 | — | 基线见报告 | 基线见报告 | **≥ 85.0%** |
| 40 句口误自纠成功率 | 46.7% | 46.7% | 6.7% | **≥ 85.0%** |
| 问句误回答 / 热词误改 / 数字误改 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 1 / 0 | **0 / 0 / 0** |
| 40 字润色中位耗时（4 线程） | 0.55 s | 1.05 s | 0.80 s | **≤ 0.85 s** |
| 搭 SenseVoice 叠加峰值内存（预览关） | 831 MB | 1446 MB | 1442 MB | **≤ 1536 MB** |
