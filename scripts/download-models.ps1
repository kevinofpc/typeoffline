<#
.SYNOPSIS
  下载 PRD 6.4 节的全部模型到 models\，解压，并校验 SHA256（首次下载时记录到 scripts\models.sha256）。
  这是开发机上运行的脚本；产品运行时没有任何联网代码。
.PARAMETER Edition
  official：只下载最精简商用模型（Qwen3-ASR、Silero VAD）
  full    ：完整发版模型（Qwen3-ASR、Silero VAD、SenseVoice、Zipformer CTC、流式 Zipformer）
  eval    ：与 full 相同（兼容旧参数）
  all     ：PRD 6.4 节的全部模型（含只在基准测试里用的参照模型）
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\download-models.ps1 -Edition full
#>
param(
  [ValidateSet('official','full','eval','all')][string]$Edition = 'all',
  [string]$ModelsDir = (Join-Path $PSScriptRoot '..\models'),
  [switch]$IncludePolish
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$base = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models'
$official = @('silero_vad.onnx', 'sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25.tar.bz2')
$eval = $official + @('sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17.tar.bz2',
                      'sherpa-onnx-zipformer-ctc-zh-int8-2025-07-03.tar.bz2',
                      'sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30.tar.bz2')
$all = $eval + @('sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2025-09-09.tar.bz2',
                 'sherpa-onnx-funasr-nano-int8-2025-12-30.tar.bz2',
                 'sherpa-onnx-streaming-paraformer-bilingual-zh-en.tar.bz2')
$files = switch ($Edition) { 'official' { $official } 'full' { $eval } 'eval' { $eval } default { $all } }

New-Item -ItemType Directory -Force -Path $ModelsDir | Out-Null
$ModelsDir = (Resolve-Path $ModelsDir).Path
$shaFile = Join-Path $PSScriptRoot 'models.sha256'
$known = @{}
if (Test-Path $shaFile) {
  Get-Content $shaFile -Encoding UTF8 | Where-Object { $_ -and -not $_.StartsWith('#') } | ForEach-Object {
    $p = $_ -split '\s+', 2; $known[$p[1].Trim()] = $p[0].Trim().ToLower()
  }
}
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
foreach ($f in $files) {
  $dst = Join-Path $ModelsDir $f
  $dirName = $f -replace '\.tar\.bz2$', ''
  if ($f.EndsWith('.tar.bz2') -and (Test-Path (Join-Path $ModelsDir $dirName))) { Write-Host "已存在：$dirName"; continue }
  if (-not $f.EndsWith('.tar.bz2') -and (Test-Path $dst)) { Write-Host "已存在：$f"; continue }
  Write-Host "下载 $f ..."
  if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
    & curl.exe -fSL --retry 3 -C - -o "$dst.part" "$base/$f"
    if ($LASTEXITCODE -ne 0) { throw "下载失败：$f" }
  } else {
    Invoke-WebRequest -Uri "$base/$f" -OutFile "$dst.part" -UseBasicParsing
  }
  $hash = (Get-FileHash "$dst.part" -Algorithm SHA256).Hash.ToLower()
  if ($known.ContainsKey($f)) {
    if ($known[$f] -ne $hash) { Remove-Item "$dst.part"; throw "SHA256 校验失败：$f" }
    Write-Host "  SHA256 校验通过"
  } else {
    Add-Content -Path $shaFile -Value "$hash  $f" -Encoding UTF8
    Write-Host "  首次下载，已记录 SHA256"
  }
  Move-Item -Force "$dst.part" $dst
  if ($f.EndsWith('.tar.bz2')) {
    Write-Host "  解压 ..."
    tar -xjf $dst -C $ModelsDir
    if ($LASTEXITCODE -ne 0) { throw "解压失败：$f（需要 Windows 10 1803 以上自带的 tar.exe）" }
    Remove-Item $dst
  }
}

# v2.2.0 办公抗干扰（GTCRN 神经语音降噪 + 3D-Speaker CAM++ 中文声纹门控）
$audioGuardModels = @(
  @{ Name = 'gtcrn_simple.onnx'; Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/speech-enhancement-models/gtcrn_simple.onnx' },
  @{ Name = '3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx'; Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx' }
)
foreach ($am in $audioGuardModels) {
  $dst = Join-Path $ModelsDir $am.Name
  if (Test-Path $dst) { Write-Host "已存在：$($am.Name)"; continue }
  Write-Host "下载抗干扰/声纹模型 $($am.Name) ..."
  if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
    & curl.exe -fSL --retry 3 -C - -o "$dst.part" $am.Url
    if ($LASTEXITCODE -ne 0) { throw "下载失败：$($am.Name)" }
  } else {
    Invoke-WebRequest -Uri $am.Url -OutFile "$dst.part" -UseBasicParsing
  }
  $hash = (Get-FileHash "$dst.part" -Algorithm SHA256).Hash.ToLower()
  if ($known.ContainsKey($am.Name)) {
    if ($known[$am.Name] -ne $hash) { Remove-Item "$dst.part"; throw "SHA256 校验失败：$($am.Name)" }
    Write-Host "  SHA256 校验通过"
  } else {
    Add-Content -Path $shaFile -Value "$hash  $($am.Name)" -Encoding UTF8
    Write-Host "  首次下载，已记录 SHA256"
  }
  Move-Item -Force "$dst.part" $dst
}

if ($IncludePolish -or $Edition -eq 'all') {
  $polishDir = Join-Path $ModelsDir 'polish'
  New-Item -ItemType Directory -Force -Path $polishDir | Out-Null
  $polishModels = @(
    @{ Name = 'qwen2.5-0.5b-instruct-q4_k_m.gguf'; Url = 'https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct-GGUF/resolve/main/qwen2.5-0.5b-instruct-q4_k_m.gguf' },
    @{ Name = 'Qwen3-0.6B-Q4_K_M.gguf'; Url = 'https://huggingface.co/unsloth/Qwen3-0.6B-GGUF/resolve/main/Qwen3-0.6B-Q4_K_M.gguf' }
  )
  foreach ($pm in $polishModels) {
    $dst = Join-Path $polishDir $pm.Name
    if (Test-Path $dst) { Write-Host "已存在：polish\$($pm.Name)"; continue }
    Write-Host "下载轻度润色模型 $($pm.Name) ..."
    if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
      & curl.exe -fSL --retry 3 -C - -o "$dst.part" $pm.Url
      if ($LASTEXITCODE -ne 0) { throw "下载失败：$($pm.Name)" }
    } else {
      Invoke-WebRequest -Uri $pm.Url -OutFile "$dst.part" -UseBasicParsing
    }
    $hash = (Get-FileHash "$dst.part" -Algorithm SHA256).Hash.ToLower()
    if ($known.ContainsKey($pm.Name)) {
      if ($known[$pm.Name] -ne $hash) { Remove-Item "$dst.part"; throw "SHA256 校验失败：$($pm.Name)" }
      Write-Host "  SHA256 校验通过"
    } else {
      Add-Content -Path $shaFile -Value "$hash  $($pm.Name)" -Encoding UTF8
      Write-Host "  首次下载，已记录 SHA256"
    }
    Move-Item -Force "$dst.part" $dst
  }
}
Write-Host "完成，模型目录：$ModelsDir"
