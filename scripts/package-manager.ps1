param(
    [string]$OutDir = "C:\_MY_WORK\shadowstarter\dist-catalog",
    [string]$ShadowPackExe = "C:\_MY_WORK\shadowstarter\src-tauri\target\release\shadow-pack.exe",
    [string]$PublishDirectory
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot

if (-not (Test-Path $ShadowPackExe)) {
    throw "找不到 shadow-pack.exe: $ShadowPackExe"
}

[xml]$props = Get-Content (Join-Path $RepoRoot "Directory.Build.props")
$Version = ($props.Project.PropertyGroup.Version | Select-Object -First 1).Trim()
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "无法从 Directory.Build.props 读取版本号"
}

$OwnPublishOut = [string]::IsNullOrWhiteSpace($PublishDirectory)
$PublishOut = if ($OwnPublishOut) {
    Join-Path $RepoRoot "artifacts\publish\win-x64-manager"
} else {
    [System.IO.Path]::GetFullPath($PublishDirectory)
}

if ($OwnPublishOut) {
    New-Item -ItemType Directory -Force -Path (Join-Path $RepoRoot "artifacts") | Out-Null
    if (Test-Path $PublishOut) {
        Remove-Item -Recurse -Force $PublishOut
    }

    & (Join-Path $PSScriptRoot "publish-native.ps1") -OutputDirectory $PublishOut
    if ($LASTEXITCODE -ne 0) {
        throw "publish-native.ps1 失败 (exit=$LASTEXITCODE)"
    }
} elseif (-not (Test-Path (Join-Path $PublishOut "Vigil.exe"))) {
    throw "指定的 PublishDirectory 中未找到 Vigil.exe: $PublishOut"
}

$Stage = Join-Path ([System.IO.Path]::GetTempPath()) ("vigil-mgr-" + [Guid]::NewGuid().ToString("N"))
try {
    $AppDir = Join-Path $Stage "app"
    New-Item -ItemType Directory -Force -Path $AppDir | Out-Null
    Copy-Item -Path (Join-Path $PublishOut "*") -Destination $AppDir -Recurse -Force

    $LicenseSrc = Join-Path $RepoRoot "LICENSE"
    if (Test-Path $LicenseSrc) {
        Copy-Item $LicenseSrc (Join-Path $AppDir "LICENSE") -Force
    } else {
        Set-Content -Path (Join-Path $AppDir "LICENSE") -Value "Vigil v$Version`nAll rights reserved." -Encoding UTF8
    }

    # Headless probe check outside repo (supports both piped stdout and SHADOW_PROBE_REPORT_FILE for WinExe)
    $ProbeFile = Join-Path $Stage "vigil-probe.json"
    $env:SHADOW_PROBE_REPORT_FILE = $ProbeFile
    $proc = Start-Process -FilePath (Join-Path $AppDir "Vigil.exe") -ArgumentList @("--shadow-self-test", "--json") -WorkingDirectory $AppDir -NoNewWindow -Wait -PassThru
    Remove-Item Env:SHADOW_PROBE_REPORT_FILE -ErrorAction SilentlyContinue
    if ($proc.ExitCode -ne 0) {
        throw "Vigil 无界面自检探针失败 ($($proc.ExitCode))"
    }
    $probeRaw = Get-Content $ProbeFile -Raw
    $probeJson = $probeRaw | ConvertFrom-Json
    if (-not $probeJson.ok -or $probeJson.productId -ne "vigil" -or $probeJson.version -ne $Version) {
        throw "Vigil 探针 JSON 校验失败: $probeRaw"
    }
    Write-Host "[vigil] staged self-test OK: $($probeRaw.Trim())"

    $GitCommit = (git -C $RepoRoot rev-parse HEAD 2>$null)
    if ([string]::IsNullOrWhiteSpace($GitCommit)) { $GitCommit = "local" }

    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    & $ShadowPackExe pack `
        --product vigil `
        --version $Version `
        --package app `
        --label "主程序" `
        --input $Stage `
        --license "app/LICENSE" `
        --commit $GitCommit `
        --out $OutDir
    if ($LASTEXITCODE -ne 0) {
        throw "shadow-pack 打包 Vigil 失败 (exit=$LASTEXITCODE)"
    }
} finally {
    if (Test-Path $Stage) { Remove-Item -Recurse -Force $Stage }
    if ($OwnPublishOut -and (Test-Path $PublishOut)) { Remove-Item -Recurse -Force $PublishOut }
}
