#!/usr/bin/env bash
# Linux/Colab/AutoDL 一键合并导出 Q4_K_M GGUF（含可选 iMatrix 中文重要性校准）
# 用法: bash training/export_gguf.sh training/output/qwen25-1.5b-asr-correct/merged_hf /path/to/llama.cpp [imatrix]
set -euo pipefail

MERGED_DIR="${1:?请传入 merged_hf 目录}"
LLAMA_DIR="${2:?请传入 llama.cpp 源码/编译目录}"
USE_IMATRIX="${3:-no}"
OUT_GGUF="models/polish/qwen2.5-1.5b-asr-correct-q4_k_m.gguf"

mkdir -p "$(dirname "$OUT_GGUF")"
F16_GGUF="$(dirname "$MERGED_DIR")/model-f16.gguf"

echo "== 1/3 转换为 FP16 GGUF: $F16_GGUF"
python3 "$LLAMA_DIR/convert_hf_to_gguf.py" "$MERGED_DIR" --outfile "$F16_GGUF" --outtype f16

QUANT_BIN="$LLAMA_DIR/build/bin/llama-quantize"
[ -x "$QUANT_BIN" ] || QUANT_BIN="$LLAMA_DIR/llama-quantize"

IMATRIX_ARGS=()
if [ "$USE_IMATRIX" = "imatrix" ]; then
  IM_BIN="$LLAMA_DIR/build/bin/llama-imatrix"
  [ -x "$IM_BIN" ] || IM_BIN="$LLAMA_DIR/llama-imatrix"
  CALIB_TXT="$(dirname "$MERGED_DIR")/calib_zh.txt"
  IM_FILE="$(dirname "$MERGED_DIR")/imatrix.dat"
  python3 - <<'PY' "$CALIB_TXT"
import json, sys
rows = [json.loads(l) for l in open("training/data/val.jsonl", encoding="utf-8")]
with open(sys.argv[1], "w", encoding="utf-8") as f:
    for r in rows[:400]:
        f.write(r["messages"][1]["content"] + "\n" + r["messages"][2]["content"] + "\n")
PY
  echo "== 2/3 计算中文重要性校准矩阵 (iMatrix)"
  "$IM_BIN" -m "$F16_GGUF" -f "$CALIB_TXT" -o "$IM_FILE" --chunks 64
  IMATRIX_ARGS=(--imatrix "$IM_FILE")
fi

echo "== 3/3 量化输出 Q4_K_M: $OUT_GGUF"
"$QUANT_BIN" "${IMATRIX_ARGS[@]}" "$F16_GGUF" "$OUT_GGUF" Q4_K_M
sha256sum "$OUT_GGUF"
