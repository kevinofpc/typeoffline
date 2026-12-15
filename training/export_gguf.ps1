<#
.SYNOPSIS
  将 LoRA 合并后的 HuggingFace 模型转为 Q4_K_M GGUF（支持可选 iMatrix 中文重要性矩阵校准），
  自动复制到 models\polish\qwen2.5-1.5b-asr-correct-q4_k_m.gguf，并执行 typeoffline 全量验收基准。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File training\export_gguf.ps1 `
    -MergedDir training\output\qwen25-1.5b-asr-correct\merged_hf `
    -LlamaCppDir D:\tools\llama.cpp `
    -UseImatrix
#>
param(
  [Parameter(Mandatory)][string]$MergedDir,
  [Parameter(Mandatory)][string]$LlamaCppDir,
  [string]$OutFile = 'models\polish\qwen2.5-1.5b-asr-correct-q4_k_m.gguf',
  [string]$QuantType = 'Q4_K_M',
  [switch]$UseImatrix,
  [switch]$SkipBench
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outPath = if ([System.IO.Path]::IsPathRooted($OutFile)) { $OutFile } else { Join-Path $root $OutFile }
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $outPath) | Out-Null

$convPy = Join-Path $LlamaCppDir 'convert_hf_to_gguf.py'
if (-not (Test-Path $convPy)) { throw "未找到 convert_hf_to_gguf.py: $convPy" }

$quantExe = @(
  (Join-Path $LlamaCppDir 'build\bin\Release\llama-quantize.exe'),
  (Join-Path $LlamaCppDir 'build\bin\llama-quantize.exe'),
  (Join-Path $LlamaCppDir 'llama-quantize.exe')
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $quantExe) { throw "未找到 llama-quantize.exe，请先编译或下载 llama.cpp 发行版" }

$f16Path = Join-Path (Split-Path -Parent $MergedDir) 'model-f16.gguf'
Write-Host "== 1/4 转换 HF 模型至 FP16 GGUF: $f16Path"
python $convPy $MergedDir --outfile $f16Path --outtype f16
if ($LASTEXITCODE -ne 0) { throw 'convert_hf_to_gguf 失败' }

$imatrixArgs = @()
if ($UseImatrix) {
  $imExe = @(
    (Join-Path $LlamaCppDir 'build\bin\Release\llama-imatrix.exe'),
    (Join-Path $LlamaCppDir 'build\bin\llama-imatrix.exe'),
    (Join-Path $LlamaCppDir 'llama-imatrix.exe')
  ) | Where-Object { Test-Path $_ } | Select-Object -First 1
  if (-not $imExe) { throw '指定了 -UseImatrix 但未找到 llama-imatrix.exe' }

  $calibTxt = Join-Path (Split-Path -Parent $MergedDir) 'calib_zh.txt'
  $valJsonl = Join-Path $root 'training\data\val.jsonl'
  python -c "import json; rows=[json.loads(l) for l in open(r'$valJsonl',encoding='utf-8')]; open(r'$calibTxt','w',encoding='utf-8').write('\n'.join(r['messages'][1]['content']+'\n'+r['messages'][2]['content'] for r in rows[:400]))"
  $imFile = Join-Path (Split-Path -Parent $MergedDir) 'imatrix.dat'
  Write-Host "== 2/4 计算中文重要性校准矩阵 (iMatrix): $imFile"
  & $imExe -m $f16Path -f $calibTxt -o $imFile --chunks 64 -ngl 0
  if ($LASTEXITCODE -ne 0) { throw 'llama-imatrix 失败' }
  $imatrixArgs = @('--imatrix', $imFile)
} else {
  Write-Host '== 2/4 跳过 iMatrix（可加 -UseImatrix 开启中文校准进一步保精度）'
}

Write-Host "== 3/4 量化为 $QuantType : $outPath"
& $quantExe @imatrixArgs $f16Path $outPath $QuantType
if ($LASTEXITCODE -ne 0) { throw 'llama-quantize 失败' }

$hash = (Get-FileHash -Algorithm SHA256 $outPath).Hash.ToLowerInvariant()
Write-Host "   SHA-256: $hash  $(Split-Path -Leaf $outPath)"

if (-not $SkipBench) {
  $dotnet = if (Test-Path (Join-Path $root '.tools\dotnet\dotnet.exe')) { Join-Path $root '.tools\dotnet\dotnet.exe' } else { 'dotnet' }
  $bench = Join-Path $root 'src\VoiceInput.Bench\bin\Release\net8.0\VoiceInput.Bench.dll'
  if (-not (Test-Path $bench)) {
    Write-Host '   提示：尚未编译 Release 版 VoiceInput.Bench，跳过自动验收评测'
    exit 0
  }
  $modelId = [System.IO.Path]::GetFileNameWithoutExtension($outPath).ToLowerInvariant()
  $reportDir = Join-Path $root "artifacts\eval-$modelId"
  New-Item -ItemType Directory -Force -Path $reportDir | Out-Null

  Write-Host "== 4/4 执行三项留出基准验收（30 句同音 + 100 句扩展 + 40 句 M0 润色与叠加内存）"
  & $dotnet $bench homophone-bench --cases (Join-Path $root 'corpus\homophone\cases.json') --models (Join-Path $root 'models') --polish-model $modelId --threads 4 --lookup on --out $reportDir
  & $dotnet $bench homophone-bench --cases (Join-Path $root 'training\data\test_100.json') --models (Join-Path $root 'models') --polish-model $modelId --threads 4 --lookup on --out (Join-Path $reportDir 'test100')
  & $dotnet $bench polish-bench --corpus (Join-Path $root 'corpus') --models (Join-Path $root 'models') --polish-model $modelId --asr sensevoice-small,paraformer-zh --threads 4 --lookup on --out (Join-Path $reportDir 'polish40')
}
