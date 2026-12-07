$ErrorActionPreference = "Stop"

$ctlDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent (Split-Path -Parent $ctlDir)
$outDir = Join-Path $repoRoot "out\assets"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$ndkRoot = if ($env:ANDROID_NDK_HOME) { $env:ANDROID_NDK_HOME } else { Join-Path $env:LOCALAPPDATA "Android\Sdk\ndk" }
$clang = Get-ChildItem -Path $ndkRoot -Filter "x86_64-linux-android34-clang.cmd" -Recurse | Select-Object -Last 1
if (-not $clang) {
    $clang = Get-ChildItem -Path $ndkRoot -Filter "x86_64-linux-android33-clang.cmd" -Recurse | Select-Object -Last 1
}
if (-not $clang) {
    throw "Android NDK x86_64 clang not found under $ndkRoot"
}

$src = Join-Path $ctlDir "cf_win_ctl.c"
$outBin = Join-Path $outDir "cf-win-ctl"

Write-Host "Building cf-win-ctl with $($clang.FullName)..."
& $clang.FullName -O2 -Wall -Wextra -fPIE -pie -o $outBin $src -pthread
if ($LASTEXITCODE -ne 0) { throw "cf-win-ctl compilation failed" }

Get-Item $outBin | Select-Object FullName, Length, LastWriteTime | Out-String | Write-Host
Write-Host "BUILT OK: $outBin"
