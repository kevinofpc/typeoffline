<#
.SYNOPSIS
    typeoffline 确定性花园 · 一键实证验证脚本。
.DESCRIPTION
    顺序执行：
      1. 全量 Release -warnaserror 编译（0 警告 0 错误）
      2. VoiceInput.Text.Tests（单元 + 随机属性测试）
      3. VoiceInput.Core.Tests（快速单元 + HC-1/HC-3 + 架构守卫 + 编排并发测试）
      4. Python 语法 + ruff 静态检查 + 工程基线指标（audit-metrics.py）
      5. 离线无头 WPF 设置中心 4 页 PNG 渲染截图（artifacts/verify/，可用 -SkipUiCapture 跳过）
#>
[CmdletBinding()]
param(
    [switch]$SkipUiCapture,
    [switch]$IncludeSlowModels
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

$results = [System.Collections.Generic.List[object]]::new()
$overallSw = [System.Diagnostics.Stopwatch]::StartNew()

function Resolve-DotnetCommand {
    $embedded = Join-Path $repoRoot ".tools\dotnet\dotnet.exe"
    if (Test-Path $embedded) {
        return @{ Exe = $embedded; UseSandboxHome = $true }
    }
    return @{ Exe = "dotnet"; UseSandboxHome = $false }
}

function Invoke-DotnetStep {
    param([string]$Title, [string[]]$Arguments)
    $dn = Resolve-DotnetCommand
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    Write-Host "`n==> [$Title]" -ForegroundColor Cyan

    $saved = @{}
    if ($dn.UseSandboxHome) {
        $homeDir = Join-Path $repoRoot ".tools\dotnet-home"
        $envMap = @{
            DOTNET_CLI_HOME = $homeDir
            USERPROFILE     = $homeDir
            LOCALAPPDATA    = (Join-Path $homeDir "AppData\Local")
            APPDATA         = (Join-Path $homeDir "AppData\Roaming")
            NUGET_PACKAGES  = (Join-Path $repoRoot ".tools\nuget-cache")
        }
        foreach ($k in $envMap.Keys) {
            $saved[$k] = [Environment]::GetEnvironmentVariable($k, "Process")
            [Environment]::SetEnvironmentVariable($k, $envMap[$k], "Process")
        }
    }

    try {
        & $dn.Exe @Arguments
        $code = $LASTEXITCODE
    }
    finally {
        foreach ($k in $saved.Keys) {
            [Environment]::SetEnvironmentVariable($k, $saved[$k], "Process")
        }
        # 清理 .tools\dotnet 可能在工作区留下的空 NuGet 目录
        Get-ChildItem -Directory -Recurse -Filter "NuGet" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notlike "*\.tools\*" } |
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }

    $sw.Stop()
    $ok = ($code -eq 0)
    $results.Add([pscustomobject]@{ Step = $Title; Status = $(if ($ok) { "PASS" } else { "FAIL ($code)" }); Seconds = [Math]::Round($sw.Elapsed.TotalSeconds, 2) })
    if (-not $ok) {
        throw "验证步骤失败: $Title (exit=$code)"
    }
}

function Invoke-ShellStep {
    param([string]$Title, [scriptblock]$Body)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    Write-Host "`n==> [$Title]" -ForegroundColor Cyan
    & $Body
    $code = $LASTEXITCODE
    $sw.Stop()
    $ok = ($code -eq 0)
    $results.Add([pscustomobject]@{ Step = $Title; Status = $(if ($ok) { "PASS" } else { "FAIL ($code)" }); Seconds = [Math]::Round($sw.Elapsed.TotalSeconds, 2) })
    if (-not $ok) {
        throw "验证步骤失败: $Title (exit=$code)"
    }
}

$failed = $false
try {
    Invoke-DotnetStep "Build (Release -warnaserror)" @(
        "build", "typeoffline.sln", "-c", "Release",
        "-p:UseSharedCompilation=false", "-m:1", "-nologo", "-warnaserror"
    )

    Invoke-DotnetStep "VoiceInput.Text.Tests" @(
        "tests/VoiceInput.Text.Tests/bin/Release/net8.0/VoiceInput.Text.Tests.dll"
    )

    $coreArgs = @("tests/VoiceInput.Core.Tests/bin/Release/net8.0/VoiceInput.Core.Tests.dll")
    if (-not $IncludeSlowModels) {
        $coreArgs += "--exclude-trait=Category=SlowModel"
    }
    Invoke-DotnetStep "VoiceInput.Core.Tests" $coreArgs

    Invoke-ShellStep "Python syntax, ruff & audit-metrics" {
        python -c "
import py_compile, pathlib
files = []
for folder in ('scripts', 'installer', 'training'):
    files.extend(sorted(pathlib.Path(folder).rglob('*.py')))
for p in files:
    py_compile.compile(str(p), doraise=True)
print(f'Python syntax OK ({len(files)} files)')
"
        if ($LASTEXITCODE -ne 0) { return }
        python -m ruff --version *> $null
        if ($LASTEXITCODE -eq 0) {
            python -m ruff check scripts installer training
            if ($LASTEXITCODE -ne 0) { return }
        } else {
            Write-Host "ruff 未安装，跳过本地 ruff（云端 CI 会强制运行）" -ForegroundColor Yellow
            $global:LASTEXITCODE = 0
        }
        python scripts/audit-metrics.py
    }

    if (-not $SkipUiCapture) {
        $verifyDir = Join-Path $repoRoot "artifacts\verify"
        Invoke-DotnetStep "Build VerifyUi (offline WPF renderer)" @(
            "build", "tools/VerifyUi/VerifyUi.csproj", "-c", "Release",
            "-p:UseSharedCompilation=false", "-m:1", "-nologo", "-warnaserror"
        )
        Invoke-DotnetStep "Render SettingsWindow 4 Tabs PNG" @(
            "tools/VerifyUi/bin/Release/net8.0-windows/win-x64/VerifyUi.dll",
            $verifyDir
        )
    }
}
catch {
    $failed = $true
    Write-Host "`n[FAIL] $_" -ForegroundColor Red
}
finally {
    $overallSw.Stop()
    Write-Host "`n================ 验收摘要 (总耗时 $([Math]::Round($overallSw.Elapsed.TotalSeconds, 2))s) ================" -ForegroundColor Green
    $results | Format-Table -AutoSize
    Pop-Location
}

if ($failed) { exit 1 }
exit 0
