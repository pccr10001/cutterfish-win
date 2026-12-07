<#
.SYNOPSIS
    Bootstraps or updates Cuttlefish Android 14 guest components by flashing
    cuttlefish-win-guest-flashable.zip directly over ADB.

.DESCRIPTION
    Use this script the FIRST TIME on a brand-new stock AOSP Cuttlefish Android 14
    image (before /system/xbin/cf-win-ctl and /vendor/bin/cf-flash-zip.sh exist).
    After this one-time flash and reboot, all future flashable ZIPs (including
    MindTheGapps, Widevine APEX ZIPs, and future updates) can be flashed directly
    via Android14Win's "安裝套件" button or drag-and-drop without ADB!
#>
param(
    [string]$ZipPath = "",
    [string]$Serial = "127.0.0.1:15555",
    [string]$AdbExe = "",
    [switch]$NoReboot
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($AdbExe)) {
    $sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:LOCALAPPDATA "Android\Sdk" }
    $cand = Join-Path $sdk "platform-tools\adb.exe"
    if (Test-Path $cand) {
        $AdbExe = $cand
    } else {
        $cmd = Get-Command adb.exe -ErrorAction SilentlyContinue
        if ($cmd) { $AdbExe = $cmd.Source }
    }
}
if (-not $AdbExe -or -not (Test-Path $AdbExe)) {
    throw "adb.exe not found. Install Android SDK Platform-Tools or pass -AdbExe <path>."
}

if ([string]::IsNullOrWhiteSpace($ZipPath)) {
    $candidates = @(
        (Join-Path $PSScriptRoot "..\guest-flashable\cuttlefish-win-guest-flashable.zip"),
        (Join-Path $PSScriptRoot "..\..\out\release\cuttlefish-win-guest-flashable.zip"),
        (Join-Path $PSScriptRoot "cuttlefish-win-guest-flashable.zip")
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { $ZipPath = (Resolve-Path $c).Path; break }
    }
}
if (-not $ZipPath -or -not (Test-Path $ZipPath)) {
    throw "cuttlefish-win-guest-flashable.zip not found. Pass -ZipPath <path>."
}

function Run-Adb {
    param([string[]]$AdbArgs)
    $old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    & $AdbExe @AdbArgs
    $rc = $LASTEXITCODE
    $ErrorActionPreference = $old
    if ($rc -ne 0) { throw "adb $($AdbArgs -join ' ') failed (exit $rc)" }
}

Write-Host "=== Connecting to Cuttlefish Android 14 ($Serial) ==="
$old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
& $AdbExe connect $Serial | Out-Host
& $AdbExe -s $Serial root | Out-Host
Start-Sleep -Seconds 2
& $AdbExe connect $Serial | Out-Null
& $AdbExe -s $Serial remount | Out-Host
$ErrorActionPreference = $old

Write-Host "=== Pushing $(Split-Path -Leaf $ZipPath) ==="
Run-Adb @("-s", $Serial, "push", $ZipPath, "/data/local/tmp/cf_guest_flash.zip")

Write-Host "=== Running META-INF/com/google/android/update-binary ==="
$flashCmd = @'
set -e
rm -rf /data/local/tmp/cf_bootflash
mkdir -p /data/local/tmp/cf_bootflash
unzip -o -q /data/local/tmp/cf_guest_flash.zip META-INF/com/google/android/update-binary -d /data/local/tmp/cf_bootflash
chmod 0755 /data/local/tmp/cf_bootflash/META-INF/com/google/android/update-binary
/system/bin/sh /data/local/tmp/cf_bootflash/META-INF/com/google/android/update-binary 3 1 /data/local/tmp/cf_guest_flash.zip
rm -rf /data/local/tmp/cf_bootflash /data/local/tmp/cf_guest_flash.zip
'@ -replace "`r`n", "`n"

Run-Adb @("-s", $Serial, "shell", $flashCmd)

if (-not $NoReboot) {
    Write-Host "=== Rebooting Android 14 to activate guest overlay ==="
    $old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    & $AdbExe -s $Serial shell "sync; reboot" 2>$null | Out-Null
    $ErrorActionPreference = $old
    Write-Host "Reboot triggered! After boot completes, Android14Win CTL + IME + ANGLE + asg_shim will be active."
} else {
    Write-Host "Flash completed (-NoReboot specified). Reboot Android 14 to activate changes."
}
