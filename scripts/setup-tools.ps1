<#
.SYNOPSIS
  在仓库的 .tools\ 目录下准备免安装的 .NET 8 SDK（win-x64）与 WiX Toolset 3.14.1（如系统已安装则直接复用）。
  全程不需要管理员权限。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\setup-tools.ps1
#>
param(
  [switch]$ForceLocal
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$tools = Join-Path $root '.tools'
New-Item -ItemType Directory -Force -Path $tools | Out-Null

function Find-Dotnet8 {
  if ($ForceLocal) { return $null }
  $candidates = @()
  $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
  if ($cmd) { $candidates += $cmd.Source }
  $candidates += @('C:\Program Files\dotnet\dotnet.exe', "$env:USERPROFILE\.dotnet\dotnet.exe", (Join-Path $tools 'dotnet\dotnet.exe'))
  foreach ($c in ($candidates | Select-Object -Unique)) {
    if ($c -and (Test-Path $c)) {
      $sdks = & $c --list-sdks 2>$null
      if ($sdks -match '^8\.') { return $c }
    }
  }
  return $null
}

function Find-Wix3 {
  if ($ForceLocal) { return $null }
  $candidates = @(
    $env:WIX3_DIR,
    $(if ($env:WIX) { Join-Path $env:WIX 'bin' }),
    (Join-Path $tools 'wix314'),
    'C:\Program Files (x86)\WiX Toolset v3.14\bin',
    'C:\Program Files (x86)\WiX Toolset v3.11\bin'
  )
  foreach ($c in $candidates) {
    if ($c -and (Test-Path (Join-Path $c 'candle.exe')) -and (Test-Path (Join-Path $c 'light.exe'))) {
      return $c
    }
  }
  return $null
}

# 1. .NET 8 SDK
$dotnet = Find-Dotnet8
if ($dotnet) {
  Write-Host "已检测到 .NET 8 SDK: $dotnet"
  & $dotnet --list-sdks | Where-Object { $_ -match '^8\.' }
} else {
  $dotnetDir = Join-Path $tools 'dotnet'
  $installer = Join-Path $tools 'dotnet-install.ps1'
  Write-Host '下载微软官方 dotnet-install.ps1 ...'
  & curl.exe -fSL --retry 3 -o $installer 'https://dot.net/v1/dotnet-install.ps1'
  if ($LASTEXITCODE -ne 0) { throw '下载 dotnet-install.ps1 失败' }
  Write-Host "安装便携版 .NET 8.0 SDK 到 $dotnetDir ..."
  & powershell -ExecutionPolicy Bypass -File $installer -Channel 8.0 -Architecture x64 -InstallDir $dotnetDir
  if ($LASTEXITCODE -ne 0) { throw '安装 .NET 8 SDK 失败' }
  $dotnet = Join-Path $dotnetDir 'dotnet.exe'
  Write-Host "完成 .NET 8 SDK: $dotnet"
  & $dotnet --list-sdks
}

# 2. WiX Toolset 3.14.1 binaries
$wix = Find-Wix3
if ($wix) {
  Write-Host "已检测到 WiX Toolset 3: $wix"
} else {
  $wixDir = Join-Path $tools 'wix314'
  $wixZip = Join-Path $tools 'wix314-binaries.zip'
  New-Item -ItemType Directory -Force -Path $wixDir | Out-Null
  Write-Host '下载 WiX Toolset 3.14.1 binaries ...'
  & curl.exe -fSL --retry 3 -o $wixZip 'https://github.com/wixtoolset/wix3/releases/download/wix3141rtm/wix314-binaries.zip'
  if ($LASTEXITCODE -ne 0) { throw '下载 wix314-binaries.zip 失败' }
  Write-Host "解压 WiX Toolset 到 $wixDir ..."
  & tar.exe -xf $wixZip -C $wixDir
  if ($LASTEXITCODE -ne 0) { throw '解压 wix314-binaries.zip 失败' }
  Remove-Item -Force $wixZip
  if (-not (Test-Path (Join-Path $wixDir 'candle.exe'))) { throw 'WiX 解压后缺少 candle.exe' }
  Write-Host "完成 WiX Toolset: $wixDir"
}

Write-Host '== 工具链准备完毕'
