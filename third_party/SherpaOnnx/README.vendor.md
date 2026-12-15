# sherpa-onnx C# 绑定（内置源码）

- 来源：https://github.com/k2-fsa/sherpa-onnx  tag v2.0.1，目录 scripts/dotnet/*.cs
- 许可证：Apache-2.0（LICENSE.txt）
- 修改：
  1. OfflineStream.cs 中 SherpaOnnxOfflineStreamSetOption 的字符串参数由 LPStr 改为 LPUTF8Str。
     原因：Windows 上 LPStr 按系统 ANSI 代码页（中文系统为 GBK）编码，而 sherpa-onnx 期望 UTF-8，
     中文热词会被破坏。
  2. OfflineRecognizerResult.cs 暴露了底层结构体中已有的 Lang / Emotion / Event / YsLogProbs 只读字段，
     用于 SenseVoice 非人声事件（如 <|NOSPEECH|> / <|BGM|> / <|Coughing|>）与低置信度噪声幻觉拒识。
- 原生库（sherpa-onnx-c-api.dll / onnxruntime.dll）由 scripts/download-deps.ps1 下载
  sherpa-onnx-v2.0.1-win-x64-shared-MT-Release-no-tts.tar.bz2，版本必须与本源码一致（结构体布局相同）。
