<#
.SYNOPSIS
  在 Windows 上构建 typeoffline 自包含发布目录、免安装便携版 zip、WiX MSI 安装包与 WiX Burn 单文件 setup.exe（含预留代码签名步骤）。

.PARAMETER Version
  发布版本号，默认 1.3.0。

.PARAMETER Edition
  模型打包范围：
    precision：高精度精简版（SenseVoice Small + Silero VAD + 语音专精纠错 SFT Qwen2.5-1.5B + 内置行业通用默认热词）
    full     ：全量对比版（含 Qwen3-ASR、SenseVoice Small、Zipformer CTC、流式预览 Zipformer、Silero VAD、轻度润色 Qwen2.5-0.5B-Instruct）
    official ：通用双模型版（含 Qwen3-ASR、SenseVoice Small、Silero VAD、轻度润色 Qwen2.5-0.5B-Instruct）
    eval     ：与 full 相同（兼容旧参数）
    none     ：不打包模型（仅用于快速测试发布流程）

.PARAMETER WithoutPolish
  不随包打包轻度润色 GGUF 模型（便于按“基础包 + 独立离线润色扩展包”分发）。

.PARAMETER OfflineRuntime
  强制从本机 .NET 8 SDK 的 shared/ 与 host/fxr/ 直接组装自包含目录（完全断网、不访问 nuget.org）。未传时若本地 NuGet 缓存缺少自包含运行时包也会自动启用。

.PARAMETER ModelsDir
  模型目录路径，默认仓库根目录下的 models\。

.PARAMETER WixDir
  WiX Toolset 3.14 的 bin 目录（含 candle.exe / light.exe），缺省自动从 WIX3_DIR / WIX / Program Files 查找。

.PARAMETER SkipTests
  跳过构建前的自动化单元测试。

.PARAMETER SkipMsi
  只生成发布目录与 portable.zip，不生成 MSI 与单文件 setup.exe。

.PARAMETER SkipSetup
  生成 MSI + app.cab，但跳过 WiX Burn 单文件 setup.exe 封装。

.PARAMETER EmbedCab
  传给 installer\build_msi.py 的 --embed-cab 参数（auto|yes|no，默认 auto）。

.PARAMETER SignCertPfx / SignCertPassword / SignCertSha1 / SignTimestampUrl
  代码签名参数（PRD M3 预留代码签名步骤）。不传时跳过签名并输出提示。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1 -Version 1.3.0 -Edition precision
#>
param(
  [string]$Version = '2.4.0',
  [ValidateSet('precision', 'full', 'official', 'eval', 'none')][string]$Edition = 'precision',
  [switch]$WithoutPolish,
  [switch]$OfflineRuntime,
  [string]$ModelsDir = '',
  [string]$WixDir = '',
  [switch]$SkipTests,
  [switch]$SkipMsi,
  [switch]$SkipSetup,
  [ValidateSet('auto', 'yes', 'no')][string]$EmbedCab = 'auto',
  [string]$SignCertPfx = $env:SIGN_CERT_PFX,
  [string]$SignCertPassword = $env:SIGN_CERT_PASSWORD,
  [string]$SignCertSha1 = $env:SIGN_CERT_SHA1,
  [string]$SignTimestampUrl = $env:SIGN_TIMESTAMP_URL
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $ModelsDir) { $ModelsDir = Join-Path $root 'models' }

function Resolve-Dotnet {
  $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
  if ($cmd) { return $cmd.Source }
  foreach ($p in @("$env:USERPROFILE\.dotnet\dotnet.exe", 'C:\Program Files\dotnet\dotnet.exe', (Join-Path $root '.tools\dotnet\dotnet.exe'))) {
    if (Test-Path $p) { return $p }
  }
  throw '未找到 dotnet CLI，请安装 .NET 8 SDK。'
}

function Resolve-SignTool {
  $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
  if ($cmd) { return $cmd.Source }
  $kits = 'C:\Program Files (x86)\Windows Kits\10\bin'
  if (Test-Path $kits) {
    $found = Get-ChildItem -Path $kits -Recurse -Filter 'signtool.exe' -ErrorAction SilentlyContinue |
             Where-Object { $_.FullName -match '\\x64\\' } |
             Sort-Object FullName -Descending | Select-Object -First 1
    if ($found) { return $found.FullName }
  }
  return $null
}

function Invoke-CodeSign([string[]]$Files) {
  if (-not $SignCertPfx -and -not $SignCertSha1) {
    Write-Host '== 代码签名：未配置证书，已跳过（预留步骤，可通过 -SignCertPfx / -SignCertSha1 或环境变量启用）'
    return
  }
  $signtool = Resolve-SignTool
  if (-not $signtool) { throw '已配置签名证书，但未找到 signtool.exe（请安装 Windows SDK）。' }
  foreach ($f in $Files) {
    if (-not (Test-Path $f)) { continue }
    $sargs = @('sign', '/fd', 'SHA256', '/d', 'typeoffline')
    if ($SignCertPfx) {
      $sargs += @('/f', $SignCertPfx)
      if ($SignCertPassword) { $sargs += @('/p', $SignCertPassword) }
    } else {
      $sargs += @('/sha1', $SignCertSha1)
    }
    if ($SignTimestampUrl) { $sargs += @('/tr', $SignTimestampUrl, '/td', 'SHA256') }
    $sargs += $f
    & $signtool @sargs
    if ($LASTEXITCODE -ne 0) { throw "代码签名失败：$f" }
    Write-Host "   已签名：$(Split-Path -Leaf $f)"
  }
}

function Copy-ModelSubset([string]$ModelDirName, [string[]]$Items, [string]$TargetModelsDir) {
  $srcDir = Join-Path $ModelsDir $ModelDirName
  if (-not (Test-Path $srcDir)) { throw "缺少模型目录：$srcDir（请先运行 scripts\download-models.ps1）" }
  $dstDir = Join-Path $TargetModelsDir $ModelDirName
  New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
  foreach ($it in $Items) {
    $srcItem = Join-Path $srcDir $it
    if (-not (Test-Path $srcItem)) {
      if ($it -in @('README.md', 'LICENSE')) { continue }
      throw "缺少模型文件：$srcItem"
    }
    Copy-Item -Path $srcItem -Destination $dstDir -Recurse -Force
  }
}

$dotnet = Resolve-Dotnet
$dotnetRoot = Split-Path -Parent $dotnet
Write-Host "== 使用 dotnet: $dotnet"
$localNuget = Join-Path $root '.tools\nuget-cache'
if (-not $env:NUGET_PACKAGES -and (Test-Path $localNuget)) { $env:NUGET_PACKAGES = $localNuget }

# 检测是否具备离线组装自包含运行时所需的本地 shared/ 与 host/fxr/
$rtPackCached = $env:NUGET_PACKAGES -and (Test-Path (Join-Path $env:NUGET_PACKAGES 'microsoft.windowsdesktop.app.runtime.win-x64'))
$hasLocalShared = (Test-Path (Join-Path $dotnetRoot 'shared\Microsoft.NETCore.App')) -and
                  (Test-Path (Join-Path $dotnetRoot 'shared\Microsoft.WindowsDesktop.App')) -and
                  (Test-Path (Join-Path $dotnetRoot 'host\fxr'))
$useOfflineAssembly = $OfflineRuntime -or ((-not $rtPackCached) -and $hasLocalShared)

$distRoot = Join-Path $root 'dist'
$outDir = Join-Path $distRoot 'typeoffline'
$binDir = Join-Path $outDir 'bin'
$nativeDir = Join-Path $outDir 'native'
$assetsDir = Join-Path $outDir 'assets'
$toolsDir = Join-Path $outDir 'tools'
$docsOut = Join-Path $outDir 'docs'
$licOut = Join-Path $outDir 'licenses'
$stageBench = Join-Path $distRoot '_bench'
$stageApp = Join-Path $distRoot '_app'
if (Test-Path $outDir) { Remove-Item -Recurse -Force $outDir }
if (Test-Path $stageBench) { Remove-Item -Recurse -Force $stageBench }
if (Test-Path $stageApp) { Remove-Item -Recurse -Force $stageApp }
New-Item -ItemType Directory -Force -Path $outDir, $binDir, $nativeDir, $assetsDir, $toolsDir, $docsOut, $licOut | Out-Null

$rtVer = ''
if ($useOfflineAssembly) {
  Write-Host "== 离线自包含发布（Release, win-x64, Version=$Version，复用本地 .NET 8 运行库）"
  New-Item -ItemType Directory -Force -Path $localNuget | Out-Null
  & $dotnet restore (Join-Path $root 'typeoffline.sln') --source $localNuget -m:1 -nologo
  if ($LASTEXITCODE -ne 0) { throw '离线 restore 失败' }

  & $dotnet publish (Join-Path $root 'src\VoiceInput.Bench\VoiceInput.Bench.csproj') -c Release --self-contained false --no-restore "-p:Version=$Version" -p:UseSharedCompilation=false -m:1 -o $stageBench -nologo
  if ($LASTEXITCODE -ne 0) { throw 'VoiceInput.Bench 发布失败' }

  & $dotnet publish (Join-Path $root 'src\VoiceInput.App\VoiceInput.App.csproj') -c Release -r win-x64 --self-contained false --no-restore "-p:Version=$Version" -p:UseSharedCompilation=false -m:1 -o $stageApp -nologo
  if ($LASTEXITCODE -ne 0) { throw 'VoiceInput.App 发布失败' }

  $netcoreDir = Get-ChildItem (Join-Path $dotnetRoot 'shared\Microsoft.NETCore.App') -Directory -Filter '8.*' | Sort-Object Name | Select-Object -Last 1
  $desktopDir = Get-ChildItem (Join-Path $dotnetRoot 'shared\Microsoft.WindowsDesktop.App') -Directory -Filter '8.*' | Sort-Object Name | Select-Object -Last 1
  $fxrDir = Get-ChildItem (Join-Path $dotnetRoot 'host\fxr') -Directory -Filter '8.*' | Sort-Object Name | Select-Object -Last 1
  if (-not $netcoreDir -or -not $desktopDir -or -not $fxrDir) { throw '本地 .NET 8 shared/fxr 运行库不完整' }
  $rtVer = $netcoreDir.Name
  Write-Host "== 组装自包含运行库至 bin\（.NET $rtVer）"
  Copy-Item -Path (Join-Path $netcoreDir.FullName '*') -Destination $binDir -Recurse -Force
  Copy-Item -Path (Join-Path $desktopDir.FullName '*') -Destination $binDir -Recurse -Force
  Copy-Item -Path (Join-Path $fxrDir.FullName 'hostfxr.dll') -Destination $binDir -Force
  Get-ChildItem -Path $binDir -Filter '*.deps.json' | Remove-Item -Force
  foreach ($junk in @('.version', 'Microsoft.NETCore.App.runtimeconfig.json', 'Microsoft.WindowsDesktop.App.runtimeconfig.json')) {
    $jp = Join-Path $binDir $junk
    if (Test-Path $jp) { Remove-Item -Force $jp }
  }

  Write-Host '== 合并发布产物至 bin\'
  Copy-Item -Path (Join-Path $stageBench '*') -Destination $binDir -Recurse -Force
  Copy-Item -Path (Join-Path $stageApp '*') -Destination $binDir -Recurse -Force
  Get-ChildItem -Path $binDir -Filter '*.pdb' -Recurse | Remove-Item -Force
  Get-ChildItem -Path $binDir -Filter '*.so' -Recurse | Remove-Item -Force
  Remove-Item -Recurse -Force $stageBench, $stageApp
} else {
  Write-Host "== 自包含发布（Release, win-x64, Version=$Version）"
  & $dotnet publish (Join-Path $root 'src\VoiceInput.Bench\VoiceInput.Bench.csproj') -c Release -r win-x64 --self-contained true "-p:Version=$Version" -p:UseSharedCompilation=false -m:1 -o $stageBench -nologo
  if ($LASTEXITCODE -ne 0) { throw 'VoiceInput.Bench 发布失败' }

  & $dotnet publish (Join-Path $root 'src\VoiceInput.App\VoiceInput.App.csproj') -c Release -r win-x64 --self-contained true "-p:Version=$Version" -p:UseSharedCompilation=false -m:1 -o $stageApp -nologo
  if ($LASTEXITCODE -ne 0) { throw 'VoiceInput.App 发布失败' }

  Write-Host '== 合并发布产物至 bin\'
  Copy-Item -Path (Join-Path $stageBench '*') -Destination $binDir -Recurse -Force
  Copy-Item -Path (Join-Path $stageApp '*') -Destination $binDir -Recurse -Force
  Get-ChildItem -Path $binDir -Filter '*.pdb' -Recurse | Remove-Item -Force
  Get-ChildItem -Path $binDir -Filter '*.so' -Recurse | Remove-Item -Force
  Remove-Item -Recurse -Force $stageBench, $stageApp
}

Write-Host '== 零精度损失工程瘦身（移除非中文语言包、WinForms/网络/数据库死运行库与冗余 CPU 变体）'
# 1) 仅保留简体中文卫星资源目录（bin\zh-Hans），移除 12 国多余语言包（~14.3 MB）
foreach ($cult in @('cs', 'de', 'es', 'fr', 'it', 'ja', 'ko', 'pl', 'pt-BR', 'ru', 'tr', 'zh-Hant')) {
  $cp = Join-Path $binDir $cult
  if (Test-Path $cp) { Remove-Item -Recurse -Force $cp }
}
# 2) 移除已彻底淘汰的 WinForms、System.Drawing、VB、网络（强化 HC-1）、数据库、调试器符号死 DLL（~35+ MB）
$prunePatterns = @(
  'System.Windows.Forms*.dll',
  'System.Drawing*.dll',
  'System.Windows.Controls.Ribbon.dll',
  'WindowsFormsIntegration.dll',
  'Microsoft.VisualBasic*.dll',
  'System.Design.dll',
  'System.DirectoryServices.dll',
  'System.Diagnostics.EventLog*.dll',
  'System.Security.Cryptography.Pkcs.dll',
  'System.Security.Cryptography.Xml.dll',
  'System.CodeDom.dll',
  'System.Data*.dll',
  'System.Net.Http*.dll',
  'System.Net.Sockets.dll',
  'System.Net.Quic.dll',
  'System.Net.Mail.dll',
  'System.Net.Security.dll',
  'System.Net.Requests.dll',
  'System.Net.WebClient.dll',
  'System.Net.WebProxy.dll',
  'System.Net.WebSockets*.dll',
  'System.Net.Ping.dll',
  'System.Net.NameResolution.dll',
  'System.Net.NetworkInformation.dll',
  'System.Net.ServicePoint.dll',
  'Microsoft.DiaSymReader.Native.amd64.dll',
  'mscordaccore*.dll',
  'mscordbi.dll',
  'createdump.exe',
  # 3) 精简冷门/老旧 CPU 变体（完整保留 universal x64、haswell AVX2、icelake/alderlake/zen4/sapphirerapids 与 vulkan）
  'ggml-cpu-piledriver.dll',
  'ggml-cpu-sandybridge.dll',
  'ggml-cpu-ivybridge.dll',
  'ggml-cpu-sse42.dll',
  'ggml-cpu-skylakex.dll',
  'ggml-cpu-cascadelake.dll',
  'ggml-cpu-cannonlake.dll',
  'ggml-cpu-cooperlake.dll'
)
$prunedCount = 0
$prunedBytes = 0L
foreach ($pat in $prunePatterns) {
  foreach ($item in (Get-ChildItem -Path $binDir -Filter $pat -File -ErrorAction SilentlyContinue)) {
    $prunedBytes += $item.Length
    Remove-Item -Force $item.FullName
    $prunedCount++
  }
}
Write-Host ("   已裁剪冗余文件 {0} 个（约 {1:N1} MB，+ 12 国多余语言包 ~14.3 MB）" -f $prunedCount, ($prunedBytes / 1MB))

Write-Host '== 整洁目录分类归拢（根目录零散落 DLL：bin\ 运行库 · native\ AI 引擎 · assets\ 资源 · tools\ 工具）'
# 1) AI 推理原生引擎 DLL 独立归入 native\
$nativePatterns = @('llama.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-vulkan.dll', 'ggml-cpu-*.dll', 'libomp.dll', 'onnxruntime.dll', 'onnxruntime_providers_shared.dll', 'sherpa-onnx-c-api.dll')
$nativeMoved = 0
foreach ($pat in $nativePatterns) {
  foreach ($nf in (Get-ChildItem -Path $binDir -Filter $pat -File -ErrorAction SilentlyContinue)) {
    Move-Item -Path $nf.FullName -Destination (Join-Path $nativeDir $nf.Name) -Force
    $nativeMoved++
  }
}
Write-Host "   已归拢 AI 原生引擎库 $nativeMoved 个 -> native\"

# 2) 内置静态资源归入 assets\
$binAssets = Join-Path $binDir 'Assets'
if (Test-Path $binAssets) {
  Copy-Item -Path (Join-Path $binAssets '*') -Destination $assetsDir -Recurse -Force
  Remove-Item -Recurse -Force $binAssets
}

# 3) 主程序入口移至根目录 typeoffline.exe，命令行压测工具移至 tools\VoiceInput.Bench.exe，并改写官方 .NET AppHost 内嵌入口路径
$rootExe = Join-Path $outDir 'typeoffline.exe'
Move-Item -Path (Join-Path $binDir 'typeoffline.exe') -Destination $rootExe -Force
& python (Join-Path $root 'scripts\patch_apphost.py') $rootExe 'typeoffline.dll' 'bin\typeoffline.dll'
if ($LASTEXITCODE -ne 0) { throw '改写 typeoffline.exe AppHost 入口路径失败' }

$benchExe = Join-Path $toolsDir 'VoiceInput.Bench.exe'
Move-Item -Path (Join-Path $binDir 'VoiceInput.Bench.exe') -Destination $benchExe -Force
& python (Join-Path $root 'scripts\patch_apphost.py') $benchExe 'VoiceInput.Bench.dll' '..\bin\VoiceInput.Bench.dll'
if ($LASTEXITCODE -ne 0) { throw '改写 tools\VoiceInput.Bench.exe AppHost 入口路径失败' }

if ($useOfflineAssembly) {
  # 改写 bin\ 下的 runtimeconfig.json 为 includedFrameworks 并重新生成精简准确的 bin\*.deps.json
  foreach ($appSpec in @(
    @{ Name = 'typeoffline'; Frameworks = @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App') },
    @{ Name = 'VoiceInput.Bench'; Frameworks = @('Microsoft.NETCore.App') }
  )) {
    $rcPath = Join-Path $binDir ($appSpec.Name + '.runtimeconfig.json')
    $rcObj = Get-Content -Path $rcPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $ro = $rcObj.runtimeOptions
    if ($ro.PSObject.Properties['framework']) { $ro.PSObject.Properties.Remove('framework') }
    if ($ro.PSObject.Properties['frameworks']) { $ro.PSObject.Properties.Remove('frameworks') }
    $inc = @($appSpec.Frameworks | ForEach-Object { [ordered]@{ name = $_; version = $rtVer } })
    $ro | Add-Member -NotePropertyName 'includedFrameworks' -NotePropertyValue $inc -Force
    if (-not $ro.PSObject.Properties['configProperties']) {
      $ro | Add-Member -NotePropertyName 'configProperties' -NotePropertyValue ([PSCustomObject]@{}) -Force
    }
    $ro.configProperties | Add-Member -NotePropertyName 'System.Globalization.Invariant' -NotePropertyValue $false -Force
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($rcPath, ($rcObj | ConvertTo-Json -Depth 10), $utf8NoBom)

    $depsPath = Join-Path $binDir ($appSpec.Name + '.deps.json')
    if (Test-Path $depsPath) { Remove-Item -Force $depsPath }
    & python (Join-Path $root 'scripts\gen_selfcontained_deps.py') $binDir $appSpec.Name $rtVer $Version
    if ($LASTEXITCODE -ne 0) { throw "生成 $($appSpec.Name).deps.json 失败" }
  }
}

Write-Host '== 复制文档、工具脚本与许可证'
if (Test-Path (Join-Path $root 'README.md')) { Copy-Item (Join-Path $root 'README.md') $outDir -Force }
Get-ChildItem -Path (Join-Path $root 'docs') -Filter '*.md' -ErrorAction SilentlyContinue | Copy-Item -Destination $docsOut -Force
Copy-Item (Join-Path $root 'third_party\SherpaOnnx\LICENSE.txt') (Join-Path $licOut 'sherpa-onnx-LICENSE.txt') -Force
Copy-Item (Join-Path $root 'third_party\NAudio\LICENSE.txt') (Join-Path $licOut 'NAudio-LICENSE.txt') -Force
Get-ChildItem -Path (Join-Path $root 'third_party\licenses') -File -ErrorAction SilentlyContinue | Copy-Item -Destination $licOut -Force
if (Test-Path (Join-Path $root 'installer\policy.sample.json')) {
  Copy-Item (Join-Path $root 'installer\policy.sample.json') $docsOut -Force
}
if (Test-Path (Join-Path $root 'docs\lexicon_enterprise_sample.txt')) {
  Copy-Item (Join-Path $root 'docs\lexicon_enterprise_sample.txt') $docsOut -Force
}
Copy-Item (Join-Path $root 'scripts\download-models.ps1') $toolsDir -Force
if (Test-Path (Join-Path $root 'scripts\models.sha256')) {
  Copy-Item (Join-Path $root 'scripts\models.sha256') $toolsDir -Force
}

if ($Edition -eq 'precision') {
  $builtinLexSrc = Join-Path $root 'docs\lexicon_finance_default.txt'
  if (-not (Test-Path $builtinLexSrc)) { throw "缺少内置行业通用默认热词文件：$builtinLexSrc" }
  $lexOut = Join-Path $outDir 'lexicon'
  New-Item -ItemType Directory -Force -Path $lexOut | Out-Null
  Copy-Item $builtinLexSrc (Join-Path $lexOut 'default_hotwords.txt') -Force
  Write-Host '== 已随包内置行业通用默认热词：lexicon\default_hotwords.txt'
}

if (-not $SkipTests) {
  Write-Host '== 运行自动化测试（含无联网程序集扫描与整洁安装目录校验）'
  $env:OVI_PUBLISH_DIR = $outDir
  if (Test-Path $ModelsDir) { $env:OVI_MODELS_DIR = $ModelsDir }
  $textTestDll = Join-Path $root 'tests\VoiceInput.Text.Tests\bin\Release\net8.0\VoiceInput.Text.Tests.dll'
  $coreTestDll = Join-Path $root 'tests\VoiceInput.Core.Tests\bin\Release\net8.0\VoiceInput.Core.Tests.dll'
  & $dotnet build (Join-Path $root 'typeoffline.sln') -c Release --no-restore "-p:Version=$Version" -p:UseSharedCompilation=false -m:1 -nologo
  if ($LASTEXITCODE -ne 0) { throw '测试工程编译失败' }
  & $dotnet $textTestDll
  if ($LASTEXITCODE -ne 0) { throw 'VoiceInput.Text.Tests 测试失败' }
  & $dotnet $coreTestDll
  if ($LASTEXITCODE -ne 0) { throw 'VoiceInput.Core.Tests 测试失败' }
}

if ($Edition -ne 'none') {
  Write-Host "== 复制模型（Edition=$Edition, IncludePolish=$(-not $WithoutPolish)）"
  $targetModels = Join-Path $outDir 'models'
  New-Item -ItemType Directory -Force -Path $targetModels | Out-Null
  $vad = Join-Path $ModelsDir 'silero_vad.onnx'
  if (-not (Test-Path $vad)) { throw "缺少 VAD 模型：$vad" }
  Copy-Item $vad $targetModels -Force
  # v2.2.0 办公抗干扰模型：GTCRN 神经语音降噪（~0.5MB）+ 3D-Speaker CAM++ 中文声纹门控（~27MB）
  foreach ($aux in @('gtcrn_simple.onnx', '3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx')) {
    $auxSrc = Join-Path $ModelsDir $aux
    if (Test-Path $auxSrc) { Copy-Item $auxSrc $targetModels -Force }
    elseif ($Edition -eq 'precision') { throw "缺少 v2.2.0 抗干扰/声纹模型：$auxSrc" }
  }
  # SenseVoice Small（v2.3.0 precision 版移除默认关闭的 StreamingZipformer 立省 ~160 MB，专注全时在线抗噪 + 整段极速语义优化）
  Copy-ModelSubset 'sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17' @('model.int8.onnx', 'tokens.txt', 'README.md', 'LICENSE') $targetModels
  if ($Edition -in @('full', 'eval')) {
    Copy-ModelSubset 'sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30' @('encoder.int8.onnx', 'decoder.onnx', 'joiner.int8.onnx', 'tokens.txt', 'README.md') $targetModels
  }
  if ($Edition -in @('full', 'official', 'eval')) {
    Copy-ModelSubset 'sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25' @('conv_frontend.onnx', 'encoder.int8.onnx', 'decoder.int8.onnx', 'tokenizer', 'README.md') $targetModels
  }
  if ($Edition -in @('full', 'eval')) {
    Copy-ModelSubset 'sherpa-onnx-zipformer-ctc-zh-int8-2025-07-03' @('model.int8.onnx', 'tokens.txt', 'README.md') $targetModels
  }
  if (-not $WithoutPolish) {
    $polishName = if ($Edition -eq 'precision') { 'qwen2.5-1.5b-asr-correct-q4_k_m.gguf' } else { 'qwen2.5-0.5b-instruct-q4_k_m.gguf' }
    $polishSrc = Join-Path $ModelsDir ("polish\$polishName")
    if (-not (Test-Path $polishSrc)) { throw "缺少轻度润色/语音纠错模型：$polishSrc" }
    $polishDst = Join-Path $targetModels 'polish'
    New-Item -ItemType Directory -Force -Path $polishDst | Out-Null
    Copy-Item $polishSrc $polishDst -Force
  }
}

# 签名自有可执行文件与类库（AppHost 路径改写完成后再签名，确保 Authenticode 哈希完整有效）
$toSign = @(
  $rootExe,
  $benchExe,
  (Join-Path $binDir 'typeoffline.dll'),
  (Join-Path $binDir 'VoiceInput.Bench.dll'),
  (Join-Path $binDir 'VoiceInput.Core.dll'),
  (Join-Path $binDir 'VoiceInput.Platform.dll'),
  (Join-Path $binDir 'VoiceInput.Text.dll')
)
Invoke-CodeSign $toSign

Write-Host '== 打包免安装便携版 zip（FR-41）'
$zipPath = Join-Path $distRoot "typeoffline-$Version-win-x64-portable.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
$portableMarker = Join-Path $outDir 'portable.txt'
Set-Content -Path $portableMarker -Value "Portable mode enabled. User data is stored in .\data\`n" -Encoding UTF8
Push-Location $distRoot
try {
  # 使用 Windows 自带 tar.exe 生成 zip，支持 >2GB 归档且速度快于 Compress-Archive
  & tar.exe -a -c -f $zipPath 'typeoffline'
  if ($LASTEXITCODE -ne 0) { throw '生成 portable.zip 失败' }
} finally {
  Pop-Location
  if (Test-Path $portableMarker) { Remove-Item -Force $portableMarker }
}
Write-Host ("   zip: {0} ({1:N1} MB)" -f $zipPath, ((Get-Item $zipPath).Length / 1MB))

$deliverables = @($zipPath)

if (-not $SkipMsi) {
  Write-Host '== 打包 WiX MSI 安装包（FR-40）'
  if ($WixDir) { $env:WIX3_DIR = $WixDir }
  $msiPath = Join-Path $distRoot "typeoffline-$Version-win-x64.msi"
  $pyArgs = @((Join-Path $root 'installer\build_msi.py'), $outDir, $msiPath, $Version, '--embed-cab', $EmbedCab)
  if ($SignCertPfx) { $pyArgs += @('--sign-cert', $SignCertPfx) }
  if ($SignCertPassword) { $pyArgs += @('--sign-pass', $SignCertPassword) }
  if ($SignCertSha1) { $pyArgs += @('--sign-sha1', $SignCertSha1) }
  if ($SignTimestampUrl) { $pyArgs += @('--sign-timestamp', $SignTimestampUrl) }
  & python @pyArgs
  if ($LASTEXITCODE -ne 0) { throw 'MSI 构建失败' }
  $deliverables += $msiPath
  foreach ($cab in (Get-ChildItem -Path $distRoot -Filter 'app*.cab' | Sort-Object Name)) {
    $deliverables += $cab.FullName
  }
  if (-not $SkipSetup) {
    Write-Host '== 打包 WiX Burn 单文件安装程序（含产品图标、纯离线零联网）'
    $setupPath = Join-Path $distRoot "typeoffline-$Version-setup.exe"
    $bundleArgs = @((Join-Path $root 'installer\build_bundle.py'), $msiPath, $setupPath, $Version)
    if ($SignCertPfx) { $bundleArgs += @('--sign-cert', $SignCertPfx) }
    if ($SignCertPassword) { $bundleArgs += @('--sign-pass', $SignCertPassword) }
    if ($SignCertSha1) { $bundleArgs += @('--sign-sha1', $SignCertSha1) }
    if ($SignTimestampUrl) { $bundleArgs += @('--sign-timestamp', $SignTimestampUrl) }
    & python @bundleArgs
    if ($LASTEXITCODE -ne 0) { throw '单文件 setup.exe 构建失败' }
    $deliverables += $setupPath
  }
}

Write-Host '== 计算交付物 SHA-256'
$shaLines = foreach ($d in $deliverables) {
  $h = (Get-FileHash -Path $d -Algorithm SHA256).Hash.ToLower()
  "$h  $(Split-Path -Leaf $d)"
}
$shaFile = Join-Path $distRoot "SHA256SUMS-$Version.txt"
Set-Content -Path $shaFile -Value $shaLines -Encoding UTF8
$shaLines | ForEach-Object { Write-Host "   $_" }
Write-Host "== 发布构建完成：$distRoot"
