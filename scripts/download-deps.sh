#!/usr/bin/env bash
# 下载 sherpa-onnx v2.0.1 原生库到 native/win-x64 与 native/linux-x64（Linux 构建机/测试用）。
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
V=v2.0.1
T=$(mktemp -d)
for p in win-x64-shared-MT-Release-no-tts linux-x64-shared-no-tts; do
  n=sherpa-onnx-$V-$p
  curl -sSfL -o "$T/$n.tar.bz2" "https://github.com/k2-fsa/sherpa-onnx/releases/download/$V/$n.tar.bz2"
  h=$(sha256sum "$T/$n.tar.bz2" | cut -d' ' -f1); k=$(grep -E "  $n.tar.bz2\$" "$ROOT/scripts/models.sha256" | cut -d' ' -f1 || true)
  [ -z "$k" ] || [ "$k" = "$h" ] || { echo "SHA256 校验失败 $n"; exit 1; }
  tar -xjf "$T/$n.tar.bz2" -C "$T"
done
mkdir -p "$ROOT/native/win-x64" "$ROOT/native/linux-x64"
cp "$T"/sherpa-onnx-$V-win-x64-shared-MT-Release-no-tts/lib/{sherpa-onnx-c-api.dll,onnxruntime.dll,onnxruntime_providers_shared.dll} "$ROOT/native/win-x64/"
cp "$T"/sherpa-onnx-$V-linux-x64-shared-no-tts/lib/{libsherpa-onnx-c-api.so,libonnxruntime.so} "$ROOT/native/linux-x64/"
rm -rf "$T"
echo "完成"
