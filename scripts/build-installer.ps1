#requires -Version 7.0
<#
.SYNOPSIS
    发布客户端并构建 Inno Setup 安装包。

.DESCRIPTION
    所有对外部目录的依赖都通过参数 / 环境变量 / 默认值注入，不再在 .iss 里写死路径。
    版本号直接从 src/HongguoClient/HongguoClient.csproj 读取，避免两处维护。

.EXAMPLE
    pwsh -File scripts/build-installer.ps1

.EXAMPLE
    pwsh -File scripts/build-installer.ps1 -BackendDir 'D:\backups\hongguo-backend' -SkipPublish
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$ClientDir,
    [string]$BackendDir = $env:HONGGUO_BACKEND_DIR,
    [string]$BackendConfig = $env:HONGGUO_BACKEND_CONFIG,
    [string]$BackendHongguo = $env:HONGGUO_BACKEND_HONGGUO,
    [string]$BackendGuestEpisodes = $env:HONGGUO_BACKEND_GUEST_EPISODES,
    [string]$OutputDir = $env:HONGGUO_INSTALLER_OUTPUT,
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root 'src\HongguoClient\HongguoClient.csproj'
$iss = Join-Path $root 'installer\HongguoClient.iss'

$devBackend = Join-Path (Split-Path -Parent $root) 'hongguo-reverse\dev\backend'
if (-not $ClientDir) {
    $ClientDir = Join-Path $root 'publish\app'
}
if (-not $BackendDir) {
    $BackendDir = Join-Path $env:LOCALAPPDATA '红果免费短剧\backend'
}
if (-not $BackendConfig) {
    $BackendConfig = Join-Path $devBackend 'config.json'
}
if (-not $BackendHongguo) {
    $BackendHongguo = Join-Path $devBackend 'hongguo.py'
}
if (-not $BackendGuestEpisodes) {
    $BackendGuestEpisodes = Join-Path $devBackend 'desktop_guest_episodes.py'
}
if (-not $OutputDir) {
    $OutputDir = Join-Path $root 'publish\installer'
}

function Assert-Exists([string]$path, [string]$what) {
    if (-not (Test-Path -LiteralPath $path)) {
        throw "$what 不存在: $path (用参数或 HONGGUO_* 环境变量指定)"
    }
}

Assert-Exists $BackendDir '后端运行时目录'
Assert-Exists $BackendConfig '后端 config.json'
Assert-Exists $BackendHongguo '后端 hongguo.py'
Assert-Exists $BackendGuestEpisodes '后端 desktop_guest_episodes.py'
Assert-Exists $iss '安装脚本'

[xml]$project = Get-Content -LiteralPath $csproj -Raw
$version = @($project.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ }) | Select-Object -First 1
if (-not $version) {
    throw "无法从 $csproj 读取 Version"
}

$iscc = (Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (-not $iscc) {
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    )
    $iscc = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
}
if (-not $iscc) {
    throw '未找到 ISCC.exe，请安装 Inno Setup 6 并加入 PATH。'
}

if (-not $SkipPublish) {
    Write-Host "publish $Configuration / $Runtime -> $ClientDir"
    & dotnet publish $csproj -c $Configuration -r $Runtime --self-contained true -o $ClientDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失败 (exit $LASTEXITCODE)"
    }
} else {
    Assert-Exists (Join-Path $ClientDir 'HongguoClient.exe') '客户端发布目录'
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

Write-Host "ISCC $version -> $OutputDir"
& $iscc `
    "/DAppVersion=$version" `
    "/DClientDir=$ClientDir" `
    "/DBackendDir=$BackendDir" `
    "/DBackendConfig=$BackendConfig" `
    "/DBackendHongguo=$BackendHongguo" `
    "/DBackendGuestEpisodes=$BackendGuestEpisodes" `
    "/DOutputDir=$OutputDir" `
    $iss
if ($LASTEXITCODE -ne 0) {
    throw "ISCC 失败 (exit $LASTEXITCODE)"
}

Write-Host "安装包已生成: $OutputDir"
