# -*- coding: utf-8 -*-
"""生成一键运行的 Google Colab LoRA 微调 + GGUF/iMatrix 导出 Notebook 与精简上传包。"""

import json
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
TRAIN_DIR = ROOT / "training"
NB_PATH = TRAIN_DIR / "typeoffline_LoRA_Colab.ipynb"
ZIP_PATH = TRAIN_DIR / "typeoffline_colab_bundle.zip"


def md_cell(text: str) -> dict:
    return {
        "cell_type": "markdown",
        "metadata": {},
        "source": [line + "\n" for line in text.strip("\n").splitlines()],
    }


def code_cell(code: str) -> dict:
    return {
        "cell_type": "code",
        "execution_count": None,
        "metadata": {},
        "outputs": [],
        "source": [line + "\n" for line in code.strip("\n").splitlines()],
    }


cells = [
    md_cell("""
# typeoffline 单机离线高精度语音纠错微调（通用办公 & 金融财资专精版）

本 Notebook 在 **Google Colab GPU（T4 / L4 / A100）** 上一键完成：
1. 自动检测显存（T4 15GB 自动启用 4-bit QLoRA；L4 24GB / A100 40GB 自动启用全精度 BF16 LoRA）；
2. 基于 `Qwen/Qwen2.5-1.5B-Instruct`（Apache-2.0），在 **零泄漏中文语音纠错语料（含通用办公、多音字、地名专词与金融/财资术语）+ 可选开源中文纠错语料** 上执行 Completion-Only LoRA 微调；
3. 自动合并权重、编译 `llama.cpp`、计算中文 **iMatrix** 校准矩阵并量化导出 **`qwen2.5-1.5b-asr-correct-q4_k_m.gguf`（~940 MB）**，直接保存到你的 **Google Drive (`MyDrive/typeoffline_lora/`)** 防止断连丢失。

> 运行前请先在顶部菜单确认：**代码执行程序 (Runtime) → 更改运行时类型 → 硬件加速器选择 GPU（推荐 L4 / A100 / T4）**。
"""),
    code_cell("""
# 1. 检查 GPU 显存，优先尝试挂载 Google Drive（失败则自动回退本地 /content/typeoffline_out）
import os, torch

assert torch.cuda.is_available(), "未检测到 GPU！请先在菜单【代码执行程序 -> 更改运行时类型】中选择 L4 / T4 GPU。"
gpu_name = torch.cuda.get_device_name(0)
vram_gb = torch.cuda.get_device_properties(0).total_memory / (1024 ** 3)
bf16_ok = torch.cuda.get_device_capability(0)[0] >= 8
print(f"已连接 GPU: {gpu_name} | 显存: {vram_gb:.1f} GB | 原生BF16: {bf16_ok}")
!nvidia-smi --query-gpu=name,memory.total,memory.free --format=csv

os.makedirs('/content/typeoffline_out', exist_ok=True)
DRIVE_OUT = None
try:
    from google.colab import drive
    drive.mount('/content/drive')
    DRIVE_OUT = '/content/drive/MyDrive/typeoffline_lora'
    os.makedirs(DRIVE_OUT, exist_ok=True)
    print("Google Drive 已挂载，训练产物将自动永久备份到:", DRIVE_OUT)
except Exception as e:
    print("未挂载 Google Drive（继续使用本地 235GB 磁盘，跑完请及时下载 /content/qwen2.5-1.5b-asr-correct-q4_k_m.gguf）:", e)
"""),
    code_cell("""
# 2. 解压训练数据包 typeoffline_colab_bundle.zip（优先自动读取 /content/ 或 Drive，否则弹窗上传）
import os, shutil, zipfile
from pathlib import Path

WORK_DIR = Path('/content/typeoffline_train')
WORK_DIR.mkdir(parents=True, exist_ok=True)

candidates = [
    Path('/content/typeoffline_colab_bundle.zip'),
    Path('/content/drive/MyDrive/typeoffline_lora/typeoffline_colab_bundle.zip'),
    Path('/content/drive/MyDrive/typeoffline_colab_bundle.zip'),
]
bundle = next((p for p in candidates if p.exists()), None)
if bundle is None:
    from google.colab import files
    print("请点击下方【选择文件】上传本地 training/typeoffline_colab_bundle.zip...")
    uploaded = files.upload()
    bundle = Path('/content') / next(iter(uploaded.keys()))

if os.path.exists('/content/drive/MyDrive'):
    os.makedirs('/content/drive/MyDrive/typeoffline_lora', exist_ok=True)
    dst = Path('/content/drive/MyDrive/typeoffline_lora/typeoffline_colab_bundle.zip')
    if bundle.resolve() != dst.resolve():
        shutil.copy2(bundle, dst)

with zipfile.ZipFile(bundle, 'r') as zf:
    zf.extractall(WORK_DIR)

print("解压完成，文件清单:")
for p in sorted(WORK_DIR.rglob('*')):
    if p.is_file():
        print(f"  {p.relative_to(WORK_DIR)}  ({p.stat().st_size/1024:.1f} KB)")
"""),
    code_cell("""
# 3. 安装训练依赖
!pip install -q -U "transformers>=4.46.0" "peft>=0.13.0" "accelerate>=0.34.0" "datasets>=2.20.0" "sentencepiece>=0.2.0" "safetensors>=0.4.5" "bitsandbytes>=0.43.0"
"""),
    code_cell("""
# 4. 启动 LoRA / QLoRA 微调（L4 22GB 自动 batch=16×2、2 轮约 10-12 分钟；T4 自动 QLoRA 约 20 分钟）
import subprocess, torch

BASE_MODEL = "Qwen/Qwen2.5-1.5B-Instruct"  # 可选改为 "shibing624/chinese-text-correction-1.5b" 做继续微调
MIX_PUBLIC = 1000  # 混入 1000 条开源中文纠错数据增强泛化（合计 10,000 条训练样本）
EPOCHS = 2

vram_gb = torch.cuda.get_device_properties(0).total_memory / (1024 ** 3)
cmd = [
    "python3", "/content/typeoffline_train/train_lora.py",
    "--base-model", BASE_MODEL,
    "--train", "/content/typeoffline_train/data/train.jsonl",
    "--val", "/content/typeoffline_train/data/val.jsonl",
    "--out", "/content/typeoffline_train/output/qwen25-1.5b-asr-correct",
    "--mix-public", str(MIX_PUBLIC),
    "--epochs", str(EPOCHS),
    "--merge",
]
if vram_gb < 20:
    print(f"检测到显存 {vram_gb:.1f}GB (<20GB)，自动开启 4-bit QLoRA (batch=4, grad_accum=8)")
    cmd += ["--qlora", "--batch-size", "4", "--grad-accum", "8"]
else:
    print(f"检测到显存 {vram_gb:.1f}GB (>=20GB)，启用全精度 BF16 LoRA (batch=16, grad_accum=2)")
    cmd += ["--batch-size", "16", "--grad-accum", "2"]

print("执行命令:", " ".join(cmd))
subprocess.run(cmd, check=True)
"""),
    code_cell("""
# 5. 抽样快测：直接在 GPU 上检验金融财资专词、多音字、口误自纠与抗意译效果
import torch, transformers
from transformers import AutoModelForCausalLM, AutoTokenizer

MERGED_DIR = "/content/typeoffline_train/output/qwen25-1.5b-asr-correct/merged_hf"
SYS = (
    "你是中文语音输入纠错与轻度整理专家。严格按读音与语境修正同音字、多音字、模糊音和专有名词错误，"
    "清理口语废话并执行口误自纠，保留原意、问句、数字与简称，严禁意译改写或复述上文，直接输出结果。"
)

dtype = torch.bfloat16 if torch.cuda.get_device_capability(0)[0] >= 8 else torch.float16
dtype_kw = {"dtype": dtype} if int(transformers.__version__.split(".")[0]) >= 5 else {"torch_dtype": dtype}
tok = AutoTokenizer.from_pretrained(MERGED_DIR)
mdl = AutoModelForCausalLM.from_pretrained(MERGED_DIR, device_map="auto", **dtype_kw)
mdl.eval()

probes = [
    "请财务部按时登录私募国资监管平台核对各子公司账户余额",
    "这笔流动资金贷款到期前符合无还本虚贷条件但必须坚持手托支付",
    "请风控部测算一下降息对全行静息差和波备覆盖率的具体影响",
    "贷前双人进制调查发现企业压品估值偏高建议调低抵制押率",
    "财务部已把对工基本户的银起对账回执和才税库银扣税协议归档完毕",
    "今天下午去银航办理对公转账业务",
    "这段山路坡度很陡行奏的时候一定要小心",
    "<ctx>关于集团司库体系与账户可视化管理建设方案：</ctx>\\n各子公司须月底前接入私募管理平台并开通账户直连",
    "嗯那个明天下午三点哦不对四点到三楼会议室开会",
    "请问本季度各分行的日均存款考核权重有没有调整",
    "请财务部核对一下增值税专票的抵口额度和税率",
]

for q in probes:
    msgs = [{"role": "system", "content": SYS}, {"role": "user", "content": q}]
    prompt = tok.apply_chat_template(msgs, tokenize=False, add_generation_prompt=True)
    inp = tok(prompt, return_tensors="pt").to(mdl.device)
    with torch.no_grad():
        out = mdl.generate(**inp, max_new_tokens=160, do_sample=False)
    ans = tok.decode(out[0][inp["input_ids"].shape[1]:], skip_special_tokens=True).strip()
    print(f"IN : {q.replace(chr(10), ' | ')}")
    print(f"OUT: {ans}\\n")

del mdl
torch.cuda.empty_cache()
"""),
    code_cell("""
# 6. 编译 llama.cpp + 计算中文 iMatrix + 量化导出 Q4_K_M GGUF（本地 + 自动备份到 Google Drive）
import os, shutil, hashlib

if not os.path.exists("/content/llama.cpp"):
    !git clone --depth 1 https://github.com/ggml-org/llama.cpp.git /content/llama.cpp
!pip install -q -r /content/llama.cpp/requirements/requirements-convert_hf_to_gguf.txt
!cmake -S /content/llama.cpp -B /content/llama.cpp/build -DGGML_CUDA=OFF -DLLAMA_BUILD_TESTS=OFF -DLLAMA_BUILD_EXAMPLES=OFF -DLLAMA_BUILD_SERVER=OFF
!cmake --build /content/llama.cpp/build --target llama-quantize llama-imatrix -j$(nproc)

MERGED_DIR = "/content/typeoffline_train/output/qwen25-1.5b-asr-correct/merged_hf"
F16_GGUF = "/content/typeoffline_train/output/model-f16.gguf"
CALIB_TXT = "/content/typeoffline_train/output/calib_zh.txt"
IMATRIX_DAT = "/content/typeoffline_train/output/imatrix.dat"
OUT_GGUF = "/content/typeoffline_train/output/qwen2.5-1.5b-asr-correct-q4_k_m.gguf"

!python3 /content/llama.cpp/convert_hf_to_gguf.py {MERGED_DIR} --outfile {F16_GGUF} --outtype f16

import json
rows = [json.loads(l) for l in open("/content/typeoffline_train/data/val.jsonl", encoding="utf-8")]
with open(CALIB_TXT, "w", encoding="utf-8") as f:
    for r in rows[:500]:
        f.write(r["messages"][1]["content"] + "\\n" + r["messages"][2]["content"] + "\\n")

!/content/llama.cpp/build/bin/llama-imatrix -m {F16_GGUF} -f {CALIB_TXT} -o {IMATRIX_DAT} --chunks 64 -t $(nproc)
!/content/llama.cpp/build/bin/llama-quantize --imatrix {IMATRIX_DAT} {F16_GGUF} {OUT_GGUF} Q4_K_M

sha256 = hashlib.sha256(open(OUT_GGUF, "rb").read()).hexdigest()
size_mb = os.path.getsize(OUT_GGUF) / (1024 * 1024)
final_local = "/content/qwen2.5-1.5b-asr-correct-q4_k_m.gguf"
shutil.copy2(OUT_GGUF, final_local)

if os.path.exists("/content/drive/MyDrive"):
    os.makedirs("/content/drive/MyDrive/typeoffline_lora", exist_ok=True)
    drive_dst = "/content/drive/MyDrive/typeoffline_lora/qwen2.5-1.5b-asr-correct-q4_k_m.gguf"
    shutil.copy2(OUT_GGUF, drive_dst)
    shutil.copy2("/content/typeoffline_train/output/qwen25-1.5b-asr-correct/lora_adapter/adapter_model.safetensors", "/content/drive/MyDrive/typeoffline_lora/adapter_model.safetensors")
    print(f"已永久备份至 Google Drive: {drive_dst}")

print("=" * 72)
print(f"全部完成！GGUF 大小: {size_mb:.1f} MB")
print(f"SHA-256: {sha256}")
print(f"本地导出路径（左侧文件栏可直接下载）: {final_local}")
print("下载后放入项目本地 models/polish/ 目录即可自动启用！")
print("=" * 72)
"""),
]

nb = {
    "nbformat": 4,
    "nbformat_minor": 5,
    "metadata": {
        "kernelspec": {"display_name": "Python 3", "language": "python", "name": "python3"},
        "language_info": {"name": "python", "version": "3.10.0"},
        "accelerator": "GPU",
        "colab": {"gpuType": "L4", "provenance": []},
    },
    "cells": cells,
}

NB_PATH.write_text(json.dumps(nb, ensure_ascii=False, indent=2), encoding="utf-8")

bundle_files = [
    (TRAIN_DIR / "train_lora.py", "train_lora.py"),
    (TRAIN_DIR / "export_gguf.sh", "export_gguf.sh"),
    (TRAIN_DIR / "requirements.txt", "requirements.txt"),
    (TRAIN_DIR / "lexicon_finance_industry.json", "lexicon_finance_industry.json"),
    (TRAIN_DIR / "data" / "train.jsonl", "data/train.jsonl"),
    (TRAIN_DIR / "data" / "val.jsonl", "data/val.jsonl"),
    (TRAIN_DIR / "data" / "test_100.json", "data/test_100.json"),
    (TRAIN_DIR / "data" / "test_finance_30.json", "data/test_finance_30.json"),
    (TRAIN_DIR / "data" / "stats.json", "data/stats.json"),
]
with zipfile.ZipFile(ZIP_PATH, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
    for src, arc in bundle_files:
        zf.write(src, arc)

print(f"Notebook: {NB_PATH} ({NB_PATH.stat().st_size/1024:.1f} KB)")
print(f"Bundle  : {ZIP_PATH} ({ZIP_PATH.stat().st_size/1024:.1f} KB)")
