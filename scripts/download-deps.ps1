<#
.SYNOPSIS
  下载 sherpa-onnx v2.0.1 与 llama.cpp b12921 的 Windows 纯 CPU 原生库到 native\win-x64\。
  llama.cpp 仅提取进程内推理所需 DLL（llama.dll、ggml*.dll、libomp.dll），显式排除 ggml-rpc.dll 与 llama-server 等含网络组件的文件。
#>
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '..'
$dst = Join-Path $root 'native\win-x64'
New-Item -ItemType Directory -Force -Path $dst | Out-Null
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$shaFile = Join-Path $PSScriptRoot 'models.sha256'
function Verify-Sha256([string]$FilePath, [string]$KeyName) {
  $line = Get-Content $shaFile | Where-Object { $_ -match "  $([regex]::Escape($KeyName))$" } | Select-Object -First 1
  if ($line) {
    $expected = ($line -split '\s+')[0].Trim().ToLower()
    $actual = (Get-FileHash $FilePath -Algorithm SHA256).Hash.ToLower()
    if ($expected -ne $actual) { throw "SHA256 校验失败：$KeyName" }
  }
}

# 1. sherpa-onnx v2.0.1（MT 静态 VC 运行库）
$ver = 'v2.0.1'
$name = "sherpa-onnx-$ver-win-x64-shared-MT-Release-no-tts"
$tmp = Join-Path $env:TEMP "$name.tar.bz2"
Invoke-WebRequest -Uri "https://github.com/k2-fsa/sherpa-onnx/releases/download/$ver/$name.tar.bz2" -OutFile $tmp -UseBasicParsing
Verify-Sha256 $tmp "$name.tar.bz2"
$x = Join-Path $env:TEMP $name
tar -xjf $tmp -C $env:TEMP
Copy-Item (Join-Path $x 'lib\sherpa-onnx-c-api.dll'), (Join-Path $x 'lib\onnxruntime.dll'), (Join-Path $x 'lib\onnxruntime_providers_shared.dll') $dst -Force

# 2. llama.cpp b12921（纯进程内动态库：CPU + 可选 Vulkan 核显/独显后端，MIT 许可；严格排除 ggml-rpc.dll / llama-server*）
$llamaTag = 'b12921'
$llamaZipName = "llama-$llamaTag-bin-win-vulkan-x64.zip"
$llamaTmp = Join-Path $env:TEMP $llamaZipName
Invoke-WebRequest -Uri "https://github.com/ggml-org/llama.cpp/releases/download/$llamaTag/$llamaZipName" -OutFile $llamaTmp -UseBasicParsing
Verify-Sha256 $llamaTmp $llamaZipName
$llamaExt = Join-Path $env:TEMP "llama-$llamaTag-vk"
if (Test-Path $llamaExt) { Remove-Item -Recurse -Force $llamaExt }
New-Item -ItemType Directory -Force -Path $llamaExt | Out-Null
tar -xf $llamaTmp -C $llamaExt
Get-ChildItem -Path $llamaExt -Filter '*.dll' | Where-Object {
  $_.Name -in @('llama.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-vulkan.dll', 'libomp.dll') -or $_.Name -like 'ggml-cpu-*.dll'
} | Copy-Item -Destination $dst -Force

Write-Host "完成：$dst"
