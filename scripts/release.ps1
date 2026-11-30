<#
.SYNOPSIS
    Vigil (systemautorun) 统一双轨发布入口（独立安装器 + THE SHADOW Manager 适配包）。
.DESCRIPTION
    遵循 THE SHADOW 全家桶统一打包规范：
      -Target standalone : 产出独立单文件安装程序 Vigil-Setup-<ver>-win-x64.exe + SHA256SUMS.txt
      -Target manager    : 产出 Zip64 归档与 .report.json（含 --shadow-self-test 探针校验）
      -Target all        : 一次 dotnet publish 同时产出 standalone 与 manager（默认）
#>
[CmdletBinding()]
param(
    [ValidateSet('standalone', 'manager', 'all')]
    [string]$Target = 'all',

    [string]$OutDir,
    [string]$ManagerOutDir,
    [string]$ShadowPackExe,
    [switch]$IncludeFrameworkDependent,
    [switch]$SkipBuild,
    [switch]$KeepIntermediate,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$RepoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))

[xml]$props = Get-Content -LiteralPath (Join-Path $RepoRoot 'Directory.Build.props')
$Version = ($props.Project.PropertyGroup.Version | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1).Trim()
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw '无法从 Directory.Build.props 读取版本号'
}

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $RepoRoot "dist-release\v$Version"
} else {
    $OutDir = [System.IO.Path]::GetFullPath($OutDir)
}

$StandaloneOut = Join-Path $OutDir 'standalone'
$ManagerOut = Join-Path $OutDir 'manager'
$PublishDir = Join-Path $RepoRoot 'artifacts\publish\win-x64'

if ([string]::IsNullOrWhiteSpace($ShadowPackExe)) {
    $candidates = @(
        $env:SHADOW_PACK_EXE,
        (Join-Path (Split-Path -Parent $RepoRoot) 'shadowstarter\src-tauri\target\release\shadow-pack.exe'),
        'C:\_MY_WORK\shadowstarter\src-tauri\target\release\shadow-pack.exe'
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    $ShadowPackExe = ($candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1)
}

function Write-Sha256Sums([string]$Directory) {
    $files = Get-ChildItem -LiteralPath $Directory -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object Name
    $lines = foreach ($f in $files) {
        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $f.FullName).Hash.ToLowerInvariant()
        "$hash *$($f.Name)"
    }
    [System.IO.File]::WriteAllLines(
        (Join-Path $Directory 'SHA256SUMS.txt'),
        [string[]]$lines,
        [System.Text.UTF8Encoding]::new($false)
    )
}

Write-Host "[vigil] version=$Version target=$Target out=$OutDir skipBuild=$SkipBuild dryRun=$DryRun"

if ($DryRun) {
    if (-not $SkipBuild) {
        Write-Host "[DryRun] publish    -> scripts/publish-native.ps1 -OutputDirectory $PublishDir"
    }
    if ($Target -in @('standalone', 'all')) {
        Write-Host "[DryRun] standalone -> scripts/build-installer.ps1 -> $StandaloneOut\Vigil-Setup-$Version-win-x64.exe"
        if ($IncludeFrameworkDependent) {
            Write-Host "[DryRun] standalone -> scripts/build-installer.ps1 -FrameworkDependent -> $StandaloneOut\Vigil-Setup-$Version-win-x64-fd.exe"
        }
    }
    if ($Target -in @('manager', 'all')) {
        Write-Host "[DryRun] manager    -> scripts/package-manager.ps1 -> $ManagerOut (shadow-pack=$ShadowPackExe)"
        if ($ManagerOutDir) { Write-Host "[DryRun] sync       -> $ManagerOutDir" }
    }
    exit 0
}

$createdPublish = $false
try {
    New-Item -ItemType Directory -Force -Path (Join-Path $RepoRoot 'artifacts') | Out-Null

    if (-not $SkipBuild -or -not (Test-Path -LiteralPath (Join-Path $PublishDir 'publish-manifest.json') -PathType Leaf)) {
        & (Join-Path $PSScriptRoot 'publish-native.ps1') -OutputDirectory $PublishDir
        if ($LASTEXITCODE -ne 0) { throw "publish-native.ps1 失败 (exit=$LASTEXITCODE)" }
        $createdPublish = $true
    }

    if ($Target -in @('standalone', 'all')) {
        New-Item -ItemType Directory -Force -Path $StandaloneOut | Out-Null
        & (Join-Path $PSScriptRoot 'build-installer.ps1') -PublishDirectory $PublishDir -OutputDirectory $StandaloneOut -SkipAppPublish
        if ($LASTEXITCODE -ne 0) { throw "build-installer.ps1 失败 (exit=$LASTEXITCODE)" }
        # Remove unversioned duplicate alias inside versioned release folder
        Remove-Item -LiteralPath (Join-Path $StandaloneOut 'Vigil-Setup.exe') -Force -ErrorAction SilentlyContinue

        if ($IncludeFrameworkDependent) {
            & (Join-Path $PSScriptRoot 'build-installer.ps1') -OutputDirectory $StandaloneOut -FrameworkDependent
            if ($LASTEXITCODE -ne 0) { throw "build-installer.ps1 -FrameworkDependent 失败 (exit=$LASTEXITCODE)" }
            Remove-Item -LiteralPath (Join-Path $StandaloneOut 'Vigil-Setup-fd.exe') -Force -ErrorAction SilentlyContinue
        }

        Write-Sha256Sums -Directory $StandaloneOut
        Write-Host "[vigil] standalone OK -> $StandaloneOut"
    }

    if ($Target -in @('manager', 'all')) {
        if ([string]::IsNullOrWhiteSpace($ShadowPackExe) -or -not (Test-Path -LiteralPath $ShadowPackExe -PathType Leaf)) {
            throw '找不到 shadow-pack.exe，请先在 shadowstarter 运行 scripts/release.ps1 -Target tools'
        }
        New-Item -ItemType Directory -Force -Path $ManagerOut | Out-Null
        & (Join-Path $PSScriptRoot 'package-manager.ps1') -OutDir $ManagerOut -ShadowPackExe $ShadowPackExe -PublishDirectory $PublishDir
        if ($LASTEXITCODE -ne 0) { throw "package-manager.ps1 失败 (exit=$LASTEXITCODE)" }
        Write-Host "[vigil] manager OK -> $ManagerOut"

        if (-not [string]::IsNullOrWhiteSpace($ManagerOutDir)) {
            $syncDir = [System.IO.Path]::GetFullPath($ManagerOutDir)
            if ($syncDir -ne [System.IO.Path]::GetFullPath($ManagerOut)) {
                New-Item -ItemType Directory -Force -Path $syncDir | Out-Null
                Get-ChildItem -LiteralPath $ManagerOut -File | Where-Object {
                    $_.Name -like "vigil-$Version-*"
                } | ForEach-Object {
                    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $syncDir $_.Name) -Force
                }
                Write-Host "[vigil] manager synced -> $syncDir"
            }
        }
    }
} finally {
    if ($createdPublish -and -not $KeepIntermediate -and (Test-Path -LiteralPath $PublishDir)) {
        Remove-Item -LiteralPath $PublishDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
