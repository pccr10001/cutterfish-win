$ErrorActionPreference = "Stop"

$shimDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent (Split-Path -Parent $shimDir)
$outDir = Join-Path $repoRoot "out\assets\asg_shim"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$ndkRoot = if ($env:ANDROID_NDK_HOME) { $env:ANDROID_NDK_HOME } else { Join-Path $env:LOCALAPPDATA "Android\Sdk\ndk" }
$clang = Get-ChildItem -Path $ndkRoot -Filter "x86_64-linux-android34-clang.cmd" -Recurse | Select-Object -Last 1
if (-not $clang) {
    throw "Android NDK x86_64 API 34 clang not found under $ndkRoot"
}

$realStub = Join-Path $outDir "libOpenglSystemCommon_real.so"
$shimOut = Join-Path $outDir "libOpenglSystemCommon_shim.so"

Write-Host "[1/2] Building dummy link stub libOpenglSystemCommon_real.so..."
& $clang.FullName -shared -fPIC -Wl,-soname,libOpenglSystemCommon_real.so -o $realStub (Join-Path $shimDir "real_stub.c")
if ($LASTEXITCODE -ne 0) { throw "Failed to build real_stub.c" }

Write-Host "[2/2] Building libOpenglSystemCommon_shim.so..."
& $clang.FullName -O2 -shared -fPIC -Wl,-soname,libOpenglSystemCommon.so `
    -o $shimOut (Join-Path $shimDir "asg_shim.c") -L $outDir -lOpenglSystemCommon_real -llog -ldl
if ($LASTEXITCODE -ne 0) { throw "Failed to build asg_shim.c" }

Write-Host "BUILT OK: $shimOut"
