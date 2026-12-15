#!/usr/bin/env bash
# 与 download-models.ps1 相同，供 Linux 构建机使用。用法：scripts/download-models.sh [official|full|eval|all] [模型目录]
set -euo pipefail
EDITION="${1:-all}"
DIR="${2:-$(dirname "$0")/../models}"
BASE=https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models
SHA="$(dirname "$0")/models.sha256"
OFFICIAL="silero_vad.onnx sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25.tar.bz2"
EVAL="$OFFICIAL sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17.tar.bz2 sherpa-onnx-zipformer-ctc-zh-int8-2025-07-03.tar.bz2 sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30.tar.bz2"
ALL="$EVAL sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2025-09-09.tar.bz2 sherpa-onnx-funasr-nano-int8-2025-12-30.tar.bz2 sherpa-onnx-streaming-paraformer-bilingual-zh-en.tar.bz2"
case "$EDITION" in official) FILES=$OFFICIAL;; full|eval) FILES=$EVAL;; *) FILES=$ALL;; esac
mkdir -p "$DIR"
for f in $FILES; do
  d="${f%.tar.bz2}"
  if [[ "$f" == *.tar.bz2 && -d "$DIR/$d" ]] || [[ "$f" != *.tar.bz2 && -f "$DIR/$f" ]]; then echo "已存在：$f"; continue; fi
  echo "下载 $f"
  curl -sSfL --retry 3 -o "$DIR/$f.part" "$BASE/$f"
  h=$(sha256sum "$DIR/$f.part" | cut -d' ' -f1)
  k=$(grep -E "  $f\$" "$SHA" | cut -d' ' -f1 || true)
  if [ -n "$k" ]; then [ "$k" = "$h" ] || { rm "$DIR/$f.part"; echo "SHA256 校验失败：$f"; exit 1; }; echo "  SHA256 校验通过"
  else echo "$h  $f" >> "$SHA"; echo "  首次下载，已记录 SHA256"; fi
  mv "$DIR/$f.part" "$DIR/$f"
  if [[ "$f" == *.tar.bz2 ]]; then tar -xjf "$DIR/$f" -C "$DIR" && rm "$DIR/$f"; fi
done
echo "完成：$DIR"
