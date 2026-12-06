# 一键出安装包：发布 → 编译 Inno Setup
# 用法： .\tools\Build-Installer.ps1 -Version 1.0.1
#Requires -Version 5.1
param(
    [string]$Version = '0.1.0',
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

# Inno Setup 常见安装位置
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) {
    throw '找不到 ISCC.exe，请先安装 Inno Setup 6'
}

Write-Host "[1/3] 生成图标…" -ForegroundColor Cyan
& (Join-Path $PSScriptRoot 'Make-Icon.ps1') | Out-Null

Write-Host "[2/3] 发布程序…" -ForegroundColor Cyan
& dotnet publish (Join-Path $root 'src\PetrelRoute') -c $Configuration -r win-x64 --self-contained false -o (Join-Path $root 'dist') --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败' }

Write-Host "[3/3] 编译安装包 (v$Version)…" -ForegroundColor Cyan
& $iscc "/DAppVersion=$Version" (Join-Path $root 'installer\PetrelRoute.iss')
if ($LASTEXITCODE -ne 0) { throw 'ISCC 编译失败' }

$setup = Get-ChildItem (Join-Path $root 'release') -Filter "PetrelRoute-Setup-$Version.exe" | Select-Object -First 1
if ($setup) {
    Write-Host ''
    Write-Host ("完成: {0}  ({1:N2} MB)" -f $setup.FullName, ($setup.Length / 1MB)) -ForegroundColor Green
} else {
    Write-Host '编译结束，但未找到产物' -ForegroundColor Yellow
}
