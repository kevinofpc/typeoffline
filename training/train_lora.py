# -*- coding: utf-8 -*-
"""
typeoffline 语音纠错与轻度润色 LoRA/QLoRA 微调脚本（单卡 GPU 10–25 分钟完成）。

支持两条推荐起点（均为 Apache-2.0 商用许可）：
  1) --base-model Qwen/Qwen2.5-1.5B-Instruct            （官方干净基座，均衡掌握口误自纠 + 同音纠错 + 标点 + <ctx> 消歧）
  2) --base-model shibing624/chinese-text-correction-1.5b （已在海量中文拼写数据上微调过，继续 LoRA 补齐模糊音/口误自纠/标点/<ctx> 收敛更快）

核心训练设计：
  - Completion-Only Loss Masking：仅对 assistant 目标输出 token 计算交叉熵损失，不拟合 system/user 提示词，显著抑制复述与意译；
  - 可选 --mix-public 从 HuggingFace 混入真实开源中文纠错数据（如 shibing624/chinese_text_correction），进一步拉高通用同音纠错泛化；
  - 训练结束后默认自动 merge LoRA 权重并保存完整 safetensors 模型，直接衔接 export_gguf.ps1 / export_gguf.sh 导出 Q4_K_M GGUF。

示例（24GB 显存 RTX 3090/4090/L4/A10）：
  python training/train_lora.py --base-model Qwen/Qwen2.5-1.5B-Instruct --train training/data/train.jsonl --val training/data/val.jsonl --out training/output/qwen25-1.5b-asr-correct --epochs 3 --merge

示例（12–16GB 显存 RTX 3060/4060/T4，开启 QLoRA 4-bit）：
  python training/train_lora.py --base-model Qwen/Qwen2.5-1.5B-Instruct --train training/data/train.jsonl --val training/data/val.jsonl --out training/output/qwen25-1.5b-asr-correct --qlora --batch-size 4 --grad-accum 8 --epochs 3 --merge
"""

from __future__ import annotations

import argparse
import json
import math
import os
from pathlib import Path
from typing import Dict, List

import torch
from peft import LoraConfig, get_peft_model, prepare_model_for_kbit_training
from torch.utils.data import Dataset
from transformers import (
    AutoModelForCausalLM,
    AutoTokenizer,
    BitsAndBytesConfig,
    Trainer,
    TrainingArguments,
)

SFT_SYSTEM_PROMPT = (
    "你是中文语音输入纠错与轻度整理专家。严格按读音与语境修正同音字、多音字、模糊音和专有名词错误，"
    "清理口语废话并执行口误自纠，保留原意、问句、数字与简称，严禁意译改写或复述上文，直接输出结果。"
)


def load_jsonl(path: Path) -> List[Dict]:
    rows: List[Dict] = []
    with path.open("r", encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line:
                rows.append(json.loads(line))
    return rows


def load_public_csc_samples(limit: int, seed: int) -> List[Dict]:
    """可选：从开源 Apache-2.0 中文纠错数据集中抽样补充通用错别字覆盖，严格转换到本产品 SFT 协议。"""
    if limit <= 0:
        return []
    try:
        from datasets import load_dataset
    except ImportError as e:
        raise RuntimeError("启用 --mix-public 需要安装 datasets: pip install datasets") from e

    ds = load_dataset("shibing624/chinese_text_correction", split="train")
    ds = ds.shuffle(seed=seed)
    rows: List[Dict] = []
    for item in ds:
        src = (item.get("source") or item.get("input") or "").strip()
        tgt = (item.get("target") or item.get("output") or "").strip()
        if not src or not tgt or len(src) < 6 or len(src) > 120:
            continue
        if abs(len(src) - len(tgt)) > max(4, int(len(src) * 0.25)):
            continue
        rows.append({
            "category": "public_csc",
            "messages": [
                {"role": "system", "content": SFT_SYSTEM_PROMPT},
                {"role": "user", "content": src},
                {"role": "assistant", "content": tgt},
            ],
        })
        if len(rows) >= limit:
            break
    print(f"[mix-public] 已加载开源中文纠错补充样本 {len(rows)} 条")
    return rows


class CompletionOnlyChatDataset(Dataset):
    """仅对 assistant 回答段（含 <|im_end|>）计算 loss，prompt 部分全部 mask 为 -100。"""

    def __init__(self, rows: List[Dict], tokenizer, max_length: int = 512):
        self.samples: List[Dict[str, List[int]]] = []
        skipped = 0
        for row in rows:
            msgs = row["messages"]
            prompt_msgs = msgs[:-1]
            answer_text = msgs[-1]["content"].strip()

            prompt_str = tokenizer.apply_chat_template(
                prompt_msgs, tokenize=False, add_generation_prompt=True
            )
            full_str = prompt_str + answer_text + "<|im_end|>\n"

            prompt_ids = tokenizer(prompt_str, add_special_tokens=False)["input_ids"]
            full_ids = tokenizer(full_str, add_special_tokens=False)["input_ids"]

            if len(full_ids) > max_length or len(full_ids) <= len(prompt_ids):
                skipped += 1
                continue

            labels = [-100] * len(prompt_ids) + full_ids[len(prompt_ids):]
            self.samples.append({
                "input_ids": full_ids,
                "attention_mask": [1] * len(full_ids),
                "labels": labels,
            })

        print(f"[dataset] 有效样本 {len(self.samples)} 条（跳过超长/异常 {skipped} 条）")

    def __len__(self) -> int:
        return len(self.samples)

    def __getitem__(self, idx: int) -> Dict[str, List[int]]:
        return self.samples[idx]


class PadCollator:
    def __init__(self, pad_token_id: int):
        self.pad_token_id = pad_token_id

    def __call__(self, batch: List[Dict[str, List[int]]]) -> Dict[str, torch.Tensor]:
        max_len = max(len(x["input_ids"]) for x in batch)
        input_ids, attention_mask, labels = [], [], []
        for x in batch:
            pad = max_len - len(x["input_ids"])
            input_ids.append(x["input_ids"] + [self.pad_token_id] * pad)
            attention_mask.append(x["attention_mask"] + [0] * pad)
            labels.append(x["labels"] + [-100] * pad)
        return {
            "input_ids": torch.tensor(input_ids, dtype=torch.long),
            "attention_mask": torch.tensor(attention_mask, dtype=torch.long),
            "labels": torch.tensor(labels, dtype=torch.long),
        }


def main() -> None:
    ap = argparse.ArgumentParser(description="typeoffline Qwen2.5-1.5B ASR 纠错与轻度润色 LoRA 微调")
    ap.add_argument("--base-model", default="Qwen/Qwen2.5-1.5B-Instruct")
    ap.add_argument("--train", default="training/data/train.jsonl")
    ap.add_argument("--val", default="training/data/val.jsonl")
    ap.add_argument("--out", default="training/output/qwen25-1.5b-asr-correct")
    ap.add_argument("--mix-public", type=int, default=0, help="可选：混入开源中文纠错样本条数（建议 3000–6000）")
    ap.add_argument("--epochs", type=float, default=3.0)
    ap.add_argument("--batch-size", type=int, default=8)
    ap.add_argument("--grad-accum", type=int, default=4)
    ap.add_argument("--lr", type=float, default=2e-4)
    ap.add_argument("--max-length", type=int, default=512)
    ap.add_argument("--lora-r", type=int, default=16)
    ap.add_argument("--lora-alpha", type=int, default=32)
    ap.add_argument("--lora-dropout", type=float, default=0.05)
    ap.add_argument("--qlora", action="store_true", help="开启 4-bit NF4 QLoRA（适配 8–16GB 显存显卡）")
    ap.add_argument("--merge", action="store_true", help="训练后自动合并 LoRA 权重到独立完整模型目录")
    ap.add_argument("--seed", type=int, default=20261204)
    args = ap.parse_args()

    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)

    use_bf16 = torch.cuda.is_available() and torch.cuda.get_device_capability(0)[0] >= 8
    dtype = torch.bfloat16 if use_bf16 else torch.float16
    import transformers as _tf
    dtype_kwarg = {"dtype": dtype} if int(_tf.__version__.split(".")[0]) >= 5 else {"torch_dtype": dtype}

    print(f"[init] base_model={args.base_model} qlora={args.qlora} dtype={dtype} transformers={_tf.__version__}")
    tokenizer = AutoTokenizer.from_pretrained(args.base_model, trust_remote_code=False)
    if tokenizer.pad_token_id is None:
        tokenizer.pad_token = tokenizer.eos_token

    train_rows = load_jsonl(Path(args.train))
    if args.mix_public > 0:
        try:
            train_rows.extend(load_public_csc_samples(args.mix_public, args.seed))
        except Exception as e:
            print(f"[mix-public] 开源语料加载跳过，继续使用 9000 条本地精标金融与通用语料: {e}")
    val_rows = load_jsonl(Path(args.val))

    train_ds = CompletionOnlyChatDataset(train_rows, tokenizer, args.max_length)
    val_ds = CompletionOnlyChatDataset(val_rows, tokenizer, args.max_length)

    quant_cfg = None
    if args.qlora:
        quant_cfg = BitsAndBytesConfig(
            load_in_4bit=True,
            bnb_4bit_quant_type="nf4",
            bnb_4bit_use_double_quant=True,
            bnb_4bit_compute_dtype=dtype,
        )

    model = AutoModelForCausalLM.from_pretrained(
        args.base_model,
        quantization_config=quant_cfg,
        device_map="auto",
        trust_remote_code=False,
        **dtype_kwarg,
    )
    model.config.use_cache = False
    if args.qlora:
        model = prepare_model_for_kbit_training(model, use_gradient_checkpointing=True)
    else:
        model.enable_input_require_grads()
        model.gradient_checkpointing_enable(gradient_checkpointing_kwargs={"use_reentrant": False})

    lora_cfg = LoraConfig(
        r=args.lora_r,
        lora_alpha=args.lora_alpha,
        lora_dropout=args.lora_dropout,
        bias="none",
        task_type="CAUSAL_LM",
        target_modules=["q_proj", "k_proj", "v_proj", "o_proj", "gate_proj", "up_proj", "down_proj"],
    )
    model = get_peft_model(model, lora_cfg)
    model.print_trainable_parameters()

    total_steps = math.ceil(len(train_ds) / (args.batch_size * args.grad_accum)) * int(math.ceil(args.epochs))
    targs = TrainingArguments(
        output_dir=str(out_dir / "checkpoints"),
        num_train_epochs=args.epochs,
        per_device_train_batch_size=args.batch_size,
        per_device_eval_batch_size=args.batch_size,
        gradient_accumulation_steps=args.grad_accum,
        learning_rate=args.lr,
        lr_scheduler_type="cosine",
        warmup_steps=max(10, int(total_steps * 0.06)),
        weight_decay=0.01,
        logging_steps=20,
        eval_strategy="epoch",
        save_strategy="epoch",
        save_total_limit=2,
        load_best_model_at_end=True,
        metric_for_best_model="eval_loss",
        bf16=use_bf16,
        fp16=not use_bf16 and torch.cuda.is_available(),
        optim="paged_adamw_8bit" if args.qlora else "adamw_torch",
        report_to="none",
        seed=args.seed,
        dataloader_num_workers=2,
    )
    print(f"[train] 预计总步数 ≈ {total_steps}")

    trainer = Trainer(
        model=model,
        args=targs,
        train_dataset=train_ds,
        eval_dataset=val_ds,
        data_collator=PadCollator(tokenizer.pad_token_id),
    )
    trainer.train()

    adapter_dir = out_dir / "lora_adapter"
    model.save_pretrained(str(adapter_dir))
    tokenizer.save_pretrained(str(adapter_dir))
    print(f"[save] LoRA 权重已保存: {adapter_dir}")

    if args.merge:
        print("[merge] 重新加载 FP16/BF16 基座并无损合并 LoRA 权重...")
        import gc
        del model
        del trainer
        gc.collect()
        torch.cuda.empty_cache()

        from peft import PeftModel
        base = AutoModelForCausalLM.from_pretrained(
            args.base_model, device_map="cpu", trust_remote_code=False, **dtype_kwarg
        )
        merged = PeftModel.from_pretrained(base, str(adapter_dir))
        merged = merged.merge_and_unload()
        merged_dir = out_dir / "merged_hf"
        merged.save_pretrained(str(merged_dir), safe_serialization=True)
        tokenizer.save_pretrained(str(merged_dir))
        print(f"[merge] 合并完成，可直接转为 GGUF: {merged_dir}")


if __name__ == "__main__":
    main()
