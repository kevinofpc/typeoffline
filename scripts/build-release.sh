#!/usr/bin/env bash
# 在 Linux 构建机上交叉编译 Windows x64 发布包（不需要访问 nuget.org）。
#
# 产物：dist/typeoffline/      免安装目录（FR-41 zip 版的内容）
#
# 依赖：
#   DOTNET_WIN_RUNTIME  Windows 版 .NET 8 运行库目录（含 shared/Microsoft.NETCore.App、shared/Microsoft.WindowsDesktop.App、host/fxr）
#   MODELS_DIR          模型目录（scripts/download-models.* 下载），可选；不设置则不打包模型
#   EDITION             full（默认，含 Qwen3-ASR、SenseVoice、Zipformer CTC、流式预览、Silero VAD）| official（仅 Qwen3-ASR + Silero VAD）| eval（同 full）
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
VERSION="${VERSION:-1.1.0}"
EDITION="${EDITION:-full}"
RT="${DOTNET_WIN_RUNTIME:?请设置 DOTNET_WIN_RUNTIME}"
OUT="$ROOT/dist/typeoffline"
FD="$ROOT/dist/_fd"
rm -rf "$OUT" "$FD"
mkdir -p "$OUT" "$FD"

echo "== 编译（framework-dependent, win-x64）"
dotnet publish "$ROOT/src/VoiceInput.App/VoiceInput.App.csproj" -c Release -r win-x64 --self-contained false -p:Version=$VERSION -o "$FD/app" -nologo -v q
dotnet publish "$ROOT/src/VoiceInput.Bench/VoiceInput.Bench.csproj" -c Release -r win-x64 --self-contained false -p:Version=$VERSION -o "$FD/bench" -nologo -v q

echo "== 组装自包含目录"
NETCORE=$(ls -d "$RT"/shared/Microsoft.NETCore.App/8.* | sort -V | tail -1)
DESKTOP=$(ls -d "$RT"/shared/Microsoft.WindowsDesktop.App/8.* | sort -V | tail -1)
FXR=$(ls -d "$RT"/host/fxr/8.* | sort -V | tail -1)
RTVER=$(basename "$NETCORE")
cp -a "$NETCORE"/. "$OUT"/
cp -a "$DESKTOP"/. "$OUT"/
cp -a "$FXR"/hostfxr.dll "$OUT"/
rm -f "$OUT"/*.deps.json "$OUT"/Microsoft.NETCore.App.runtimeconfig.json
cp -a "$FD/bench"/. "$OUT"/
cp -a "$FD/app"/. "$OUT"/
# 自包含：runtimeconfig 写 includedFrameworks；deps.json 重新生成（列出目录内全部程序集）
rm -f "$OUT"/typeoffline.deps.json "$OUT"/VoiceInput.Bench.deps.json
python3 - "$OUT" "$RTVER" <<'PY'
import json, sys, os
out, ver = sys.argv[1], sys.argv[2]
for name, fws in (("typeoffline", ["Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App"]), ("VoiceInput.Bench", ["Microsoft.NETCore.App"])):
    p = os.path.join(out, name + ".runtimeconfig.json")
    cfg = json.load(open(p, encoding="utf-8"))
    ro = cfg["runtimeOptions"]
    ro.pop("framework", None); ro.pop("frameworks", None)
    ro["includedFrameworks"] = [{"name": f, "version": ver} for f in fws]
    props = ro.setdefault("configProperties", {})
    props["System.Globalization.Invariant"] = False
    json.dump(cfg, open(p, "w", encoding="utf-8"), indent=2)
PY
rm -f "$OUT"/*.pdb "$OUT"/*.so
for app in typeoffline VoiceInput.Bench; do python3 "$ROOT/scripts/gen_selfcontained_deps.py" "$OUT" "$app" "$RTVER" "$VERSION"; done

echo "== 文档与许可证"
mkdir -p "$OUT/docs" "$OUT/licenses"
cp "$ROOT"/docs/*.md "$OUT/docs/" 2>/dev/null || true
cp "$ROOT/THIRD_PARTY_NOTICES.md" "$OUT/" 2>/dev/null || cp "$ROOT/docs/THIRD_PARTY_NOTICES.md" "$OUT/" 2>/dev/null || true
cp "$ROOT/third_party/SherpaOnnx/LICENSE.txt" "$OUT/licenses/sherpa-onnx-LICENSE.txt"
cp "$ROOT/third_party/NAudio/LICENSE.txt" "$OUT/licenses/NAudio-LICENSE.txt"
cp "$ROOT"/third_party/licenses/* "$OUT/licenses/" 2>/dev/null || true
cp "$ROOT/installer/policy.sample.json" "$OUT/docs/" 2>/dev/null || true
cp "$ROOT/scripts/download-models.ps1" "$OUT/" 2>/dev/null || true

if [ -n "${MODELS_DIR:-}" ]; then
  echo "== 模型（$EDITION）"
  mkdir -p "$OUT/models"
  cp "$MODELS_DIR/silero_vad.onnx" "$OUT/models/"
  copy_model() { [ -d "$MODELS_DIR/$1" ] && { mkdir -p "$OUT/models/$1"; shift_dir="$1"; shift; for f in "$@"; do cp -a "$MODELS_DIR/$shift_dir/$f" "$OUT/models/$shift_dir/"; done; }; }
  copy_model sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25 conv_frontend.onnx encoder.int8.onnx decoder.int8.onnx tokenizer README.md
  if [ "$EDITION" = "full" ] || [ "$EDITION" = "eval" ]; then
    copy_model sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17 model.int8.onnx tokens.txt README.md LICENSE
    copy_model sherpa-onnx-zipformer-ctc-zh-int8-2025-07-03 model.int8.onnx tokens.txt README.md
    copy_model sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30 encoder.int8.onnx decoder.onnx joiner.int8.onnx tokens.txt README.md
  fi
fi
# 便携模式标记由 zip 版加上（MSI 安装版不带），数据放在程序目录 data\ 下
echo "== 完成：$OUT"
du -sh "$OUT"
