# Provision Cuttlefish Android 14 (cfvmm.exe + AEHD v2.2 + RTX 4070 Ti SUPER) with:
#   1. Widevine L3 vendor APEX
#   2. Intel Houdini 14.0 (arm64-v8a + armeabi-v7a/armeabi)
#   3. Root Control Bridge (cf-win-ctl) + Live Flashable ZIP Engine (cf-flash-zip.sh)
#   4. MindTheGapps 14.0.0 x86_64 (Google Play Store + GMS)
#   5. Windows Host Chinese IME Bridge (HostImeBridge.apk)
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$runtimeRoot = if ($env:CUTTLEFISH_WIN_ROOT) { $env:CUTTLEFISH_WIN_ROOT } else { Join-Path $repoRoot "runtime" }
$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { "$env:LOCALAPPDATA\Android\Sdk" }
$adb = "$sdk\platform-tools\adb.exe"
$bin = Join-Path $runtimeRoot "crosvm-bin"
$run = Join-Path $runtimeRoot "cf-img\run"
$assets = Join-Path $runtimeRoot "assets"
$ctlSrc = Join-Path $repoRoot "src\android-ctl"
$art = Join-Path $runtimeRoot "artifacts"
New-Item -ItemType Directory -Force -Path $art | Out-Null
$serial = "127.0.0.1:15555"

function Stop-CfVmm {
    Get-Process cfvmm -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
    $old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    & $adb disconnect $serial 2>$null | Out-Null
    $ErrorActionPreference = $old
}

function Start-CfVmm {
    Stop-CfVmm
    $env:PATH = "$bin;$env:PATH"
    $env:CROSVM_HOSTFWD = "15555:5555"
    $argStr = "run-mp --cpus 8 --mem 9216 --kernel-log-file `"$run\kernel.log`" --initrd `"$run\initrd.img`" --params `"console=hvc0 earlycon=uart8250,io,0x3f8,115200 root=/dev/ram0 androidboot.hardware=cutf_cvm androidboot.selinux=permissive nopv no_timer_check clocksource=tsc tsc=reliable androidboot.hardware.egl=angle androidboot.hardware.vulkan=ranchu androidboot.opengles.version=196610`" --rwdisk `"$run\os_disk.img`" --gpu `"backend=gfxstream,egl=false,gles=false,glx=false,surfaceless=false,vulkan=true,wsi=vk,renderer-features=Minigbm:enabled,max-num-displays=1,displays=[[mode=windowed[720,1080]]]`" --multi-touch `"path=touch0,width=720,height=1080`" --display-window-keyboard `"$run\kernel`""
    $p = Start-Process -FilePath "$bin\cfvmm.exe" -ArgumentList $argStr -RedirectStandardOutput "$run\vmm_out.log" -RedirectStandardError "$run\vmm_err.log" -PassThru
    $t0 = Get-Date
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 1
        if ($p.HasExited) { throw "cfvmm exited early rc=$($p.ExitCode)" }
        $old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
        $null = & $adb connect $serial 2>&1
        $bc = (& $adb -s $serial shell getprop sys.boot_completed 2>$null) -join ""
        $ErrorActionPreference = $old
        if ($bc.Trim() -eq "1") {
            Write-Host "cfvmm BOOTED in $([int]((Get-Date)-$t0).TotalSeconds)s"
            return $p
        }
    }
    throw "Timeout waiting for Cuttlefish boot"
}

function Invoke-Adb {
    param([Parameter(ValueFromRemainingArguments=$true)][string[]]$AdbArgs)
    $old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    & $adb -s $serial @AdbArgs
    $rc = $LASTEXITCODE
    $ErrorActionPreference = $old
    if ($rc -ne 0) { throw "adb $($AdbArgs -join ' ') failed (exit $rc)" }
}

function Run-AdbOut {
    param([string[]]$AdbArgs)
    $old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    $out = (& $adb -s $serial @AdbArgs 2>&1 | Out-String)
    $ErrorActionPreference = $old
    return $out
}

Write-Host "=== Boot 1: Capture Home + Camera2 & Provision All Components ==="
$vmm = Start-CfVmm
Start-Sleep -Seconds 3

# Ensure unlocked Home screen & capture Home + Camera2
$old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
& $adb -s $serial shell "wm dismiss-keyguard; input keyevent 3; settings put system screen_off_timeout 2147483647; svc power stayon true" | Out-Null
Start-Sleep -Seconds 2
& $adb -s $serial shell "timeout 6 screencap -p /data/local/tmp/sc_home.png; ls -l /data/local/tmp/sc_home.png"
& $adb -s $serial pull /data/local/tmp/sc_home.png "$art\android_sc_home.png" 2>&1 | Out-Host

& $adb -s $serial shell "pm grant com.android.camera2 android.permission.CAMERA 2>/dev/null; pm grant com.android.camera2 android.permission.RECORD_AUDIO 2>/dev/null; pm grant com.android.camera2 android.permission.ACCESS_FINE_LOCATION 2>/dev/null; am start -n com.android.camera2/com.android.camera.CameraActivity"
Start-Sleep -Seconds 3
& $adb -s $serial shell "timeout 6 screencap -p /data/local/tmp/sc_cam.png; ls -l /data/local/tmp/sc_cam.png"
& $adb -s $serial pull /data/local/tmp/sc_cam.png "$art\android_sc_camera.png" 2>&1 | Out-Host
& $adb -s $serial shell "input keyevent 3"
$ErrorActionPreference = $old

Write-Host "=== Enable root + remount RW (overlayfs) ==="
Run-AdbOut @("root") | Out-Host
Start-Sleep -Seconds 2
Run-AdbOut @("connect", $serial) | Out-Null
Run-AdbOut @("remount") | Out-Host

Write-Host "=== Inspect Cuttlefish partition space & ABI/Zygote ==="
Invoke-Adb shell 'df -h /mnt/scratch /system /vendor /product /system_ext; echo ZYGOTE=$(getprop ro.zygote); echo ABI=$(getprop ro.product.cpu.abilist); echo ABI32=$(getprop ro.product.cpu.abilist32); echo ABI64=$(getprop ro.product.cpu.abilist64)'

Write-Host "=== 1. Install Widevine L3 vendor APEX ==="
Invoke-Adb shell "mkdir -p /vendor/apex && chmod 0755 /vendor/apex && chown 0:2000 /vendor/apex && chcon u:object_r:vendor_apex_file:s0 /vendor/apex"
Invoke-Adb push "$assets\com.google.android.widevine.nonupdatable.apex" "/vendor/apex/com.google.android.widevine.nonupdatable.apex"
Invoke-Adb shell "chmod 0644 /vendor/apex/com.google.android.widevine.nonupdatable.apex && chown 0:0 /vendor/apex/com.google.android.widevine.nonupdatable.apex && chcon u:object_r:vendor_apex_file:s0 /vendor/apex/com.google.android.widevine.nonupdatable.apex"

Write-Host "=== 2. Install Intel Houdini 14.0 (arm64-v8a + armeabi-v7a) ==="
$houdiniTar = "$assets\houdini14_system.tar"
if (-not (Test-Path $houdiniTar)) {
    Push-Location "$assets\houdini14\14.0"
    tar -cf $houdiniTar system
    Pop-Location
}
Invoke-Adb push $houdiniTar "/data/local/tmp/houdini14_system.tar"

$houdiniSetupSh = @'
set -e
tar -xf /data/local/tmp/houdini14_system.tar -C /
rm -f /data/local/tmp/houdini14_system.tar

# Strip CRLF from binfmt_misc files and copy to /vendor/etc/binfmt_misc too
mkdir -p /vendor/etc/binfmt_misc
for f in /system/etc/binfmt_misc/*; do
    [ -f "$f" ] || continue
    tr -d '\r\n' < "$f" > "${f}.clean"
    mv -f "${f}.clean" "$f"
done
cp -af /system/etc/binfmt_misc/* /vendor/etc/binfmt_misc/

# Copy ARM/ARM64 cpuinfo templates expected by Houdini 14 (/system/etc/cpuinfo.arm*.txt)
if [ -f /system/lib/arm/cpuinfo ]; then
    cp -f /system/lib/arm/cpuinfo /system/etc/cpuinfo.arm.txt
    chmod 0644 /system/etc/cpuinfo.arm.txt
    chown 0:0 /system/etc/cpuinfo.arm.txt
fi
if [ -f /system/lib64/arm64/cpuinfo ]; then
    cp -f /system/lib64/arm64/cpuinfo /system/etc/cpuinfo.arm64.txt
    chmod 0644 /system/etc/cpuinfo.arm64.txt
    chown 0:0 /system/etc/cpuinfo.arm64.txt
fi

# Linkerconfig patch helper so /system/${LIB}/arm64 and /system/${LIB}/arm are permitted before zygote starts
cat >/system/xbin/cf-houdini-linker.sh <<'LKEOF'
#!/system/bin/sh
for CFG in /linkerconfig/ld.config.txt /linkerconfig/default/ld.config.txt; do
    if [ -f "$CFG" ] && ! grep -q '/system/${LIB}/arm64' "$CFG"; then
        sed -i 's|namespace\.default\.permitted\.paths += /system/\${LIB}/hw|namespace.default.permitted.paths += /system/${LIB}/hw\nnamespace.default.permitted.paths += /system/${LIB}/arm64\nnamespace.default.permitted.paths += /system/${LIB}/arm|g' "$CFG"
        sed -i 's|namespace\.system\.permitted\.paths += /system/\${LIB}/hw|namespace.system.permitted.paths += /system/${LIB}/hw\nnamespace.system.permitted.paths += /system/${LIB}/arm64\nnamespace.system.permitted.paths += /system/${LIB}/arm|g' "$CFG"
    fi
done
LKEOF
chmod 0755 /system/xbin/cf-houdini-linker.sh
chown 0:2000 /system/xbin/cf-houdini-linker.sh
chcon u:object_r:su_exec:s0 /system/xbin/cf-houdini-linker.sh

ZYGOTE="$(getprop ro.zygote)"
echo "Detected ro.zygote=$ZYGOTE"

if [ "$ZYGOTE" = "zygote64_32" ] || [ -x /system/bin/app_process32 ]; then
    HAS32=1
else
    HAS32=0
fi
echo "HAS32=$HAS32"

cat >/system/etc/init/houdini.rc <<'HRCEOF'
# Enable Intel Houdini 14 native bridge (arm64-v8a + armeabi-v7a) on Cuttlefish x86_64
on early-init
    mount binfmt_misc binfmt_misc /proc/sys/fs/binfmt_misc

on post-fs
    exec u:r:su:s0 root root -- /system/bin/sh /system/xbin/cf-houdini-linker.sh

on post-fs-data
    exec u:r:su:s0 root root -- /system/bin/sh /system/xbin/cf-houdini-linker.sh

on zygote-start
    exec u:r:su:s0 root root -- /system/bin/sh /system/xbin/cf-houdini-linker.sh

on property:ro.enable.native.bridge.exec=1
    copy /system/etc/binfmt_misc/arm_exe /proc/sys/fs/binfmt_misc/register
    copy /system/etc/binfmt_misc/arm_dyn /proc/sys/fs/binfmt_misc/register

on property:ro.enable.native.bridge.exec64=1
    copy /system/etc/binfmt_misc/arm64_exe /proc/sys/fs/binfmt_misc/register
    copy /system/etc/binfmt_misc/arm64_dyn /proc/sys/fs/binfmt_misc/register
HRCEOF

chmod 0755 /system/bin/houdini /system/bin/houdini64
chown 0:2000 /system/bin/houdini /system/bin/houdini64
chmod 0644 /system/lib/libhoudini.so /system/lib64/libhoudini.so
chown 0:0 /system/lib/libhoudini.so /system/lib64/libhoudini.so
find /system/lib/arm /system/lib64/arm64 -type d -exec chmod 0755 {} + -exec chown 0:0 {} +
find /system/lib/arm /system/lib64/arm64 -type f -exec chmod 0644 {} + -exec chown 0:0 {} +
chmod 0644 /system/etc/binfmt_misc/* /vendor/etc/binfmt_misc/* /system/etc/init/houdini.rc
chown 0:0 /system/etc/binfmt_misc/* /vendor/etc/binfmt_misc/* /system/etc/init/houdini.rc
restorecon -RF /system/bin/houdini /system/bin/houdini64 /system/lib/libhoudini.so /system/lib64/libhoudini.so /system/lib/arm /system/lib64/arm64 /system/etc/binfmt_misc /vendor/etc/binfmt_misc /system/etc/init/houdini.rc /system/etc/cpuinfo.arm.txt /system/etc/cpuinfo.arm64.txt 2>/dev/null || true

patch_prop() {
    FILE="$1"; KEY="$2"; VAL="$3"
    [ -f "$FILE" ] || return 0
    if grep -q "^${KEY}=" "$FILE"; then
        sed -i "s|^${KEY}=.*|${KEY}=${VAL}|g" "$FILE"
    else
        echo "${KEY}=${VAL}" >> "$FILE"
    fi
}

patch_prop /system/build.prop "ro.dalvik.vm.native.bridge" "libhoudini.so"
patch_prop /system/build.prop "ro.dalvik.vm.isa.arm64" "x86_64"
patch_prop /system/build.prop "ro.enable.native.bridge.exec64" "1"
patch_prop /system/build.prop "persist.sys.nativebridge" "1"
patch_prop /system/build.prop "qemu.hw.mainkeys" "1"
patch_prop /vendor/build.prop "qemu.hw.mainkeys" "1"

if [ "$HAS32" -eq 1 ]; then
    patch_prop /system/build.prop "ro.dalvik.vm.isa.arm" "x86"
    patch_prop /system/build.prop "ro.enable.native.bridge.exec" "1"
    ABILIST="x86_64,x86,arm64-v8a,armeabi-v7a,armeabi"
    ABI64="x86_64,arm64-v8a"
    ABI32="x86,armeabi-v7a,armeabi"
    patch_prop /system/build.prop "ro.product.cpu.abilist" "$ABILIST"
    patch_prop /system/build.prop "ro.product.cpu.abilist64" "$ABI64"
    patch_prop /system/build.prop "ro.product.cpu.abilist32" "$ABI32"
    patch_prop /vendor/build.prop "ro.vendor.product.cpu.abilist" "$ABILIST"
    patch_prop /vendor/build.prop "ro.vendor.product.cpu.abilist64" "$ABI64"
    patch_prop /vendor/build.prop "ro.vendor.product.cpu.abilist32" "$ABI32"
    patch_prop /system_ext/etc/build.prop "ro.product.system_ext.cpu.abilist" "$ABILIST"
    patch_prop /system/system_ext/etc/build.prop "ro.product.system_ext.cpu.abilist" "$ABILIST"
    patch_prop /product/etc/build.prop "ro.product.product.cpu.abilist" "$ABILIST"
    patch_prop /odm/etc/build.prop "ro.odm.product.cpu.abilist" "$ABILIST"
else
    ABILIST="x86_64,arm64-v8a"
    patch_prop /system/build.prop "ro.product.cpu.abilist" "$ABILIST"
    patch_prop /system/build.prop "ro.product.cpu.abilist64" "$ABILIST"
    patch_prop /vendor/build.prop "ro.vendor.product.cpu.abilist" "$ABILIST"
    patch_prop /vendor/build.prop "ro.vendor.product.cpu.abilist64" "$ABILIST"
    patch_prop /system_ext/etc/build.prop "ro.product.system_ext.cpu.abilist" "$ABILIST"
    patch_prop /system/system_ext/etc/build.prop "ro.product.system_ext.cpu.abilist" "$ABILIST"
    patch_prop /product/etc/build.prop "ro.product.product.cpu.abilist" "$ABILIST"
fi
echo "Houdini 14 installed! ABILIST=$ABILIST"
'@

$tmpH = "$env:TEMP\cf_houdini_setup.sh"
[IO.File]::WriteAllText($tmpH, ($houdiniSetupSh -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
Invoke-Adb push $tmpH "/data/local/tmp/cf_houdini_setup.sh"
Invoke-Adb shell "sh /data/local/tmp/cf_houdini_setup.sh && rm -f /data/local/tmp/cf_houdini_setup.sh"
Remove-Item $tmpH -Force -ErrorAction SilentlyContinue

Write-Host "=== 3. Install cf-win-ctl + cf-flash-zip.sh + Fix Touchscreen Display Association ==="
Invoke-Adb shell "mkdir -p /system/xbin /vendor/usr/idc /system/usr/idc && chmod 0755 /system/xbin"
Invoke-Adb shell "printf 'device.internal = 1\ntouch.deviceType = touchScreen\ntouch.orientationAware = 1\n' > /vendor/usr/idc/Crosvm_Virtio_Multitouch_Touchscreen_0.idc && cp -f /vendor/usr/idc/Crosvm_Virtio_Multitouch_Touchscreen_0.idc /system/usr/idc/ && chmod 0644 /vendor/usr/idc/Crosvm_Virtio_Multitouch_Touchscreen_0.idc /system/usr/idc/Crosvm_Virtio_Multitouch_Touchscreen_0.idc && rm -f /vendor/apex/com.google.cf.input.config.apex"
Invoke-Adb push "$assets\cf-win-ctl" "/system/xbin/cf-win-ctl"

$tmpFlash = "$env:TEMP\cf-flash-zip.sh"
[IO.File]::WriteAllText($tmpFlash, ((Get-Content "$ctlSrc\cf-flash-zip.sh" -Raw) -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
Invoke-Adb push $tmpFlash "/vendor/bin/cf-flash-zip.sh"
Remove-Item $tmpFlash -Force -ErrorAction SilentlyContinue

$ctlRc = @"
service cf-win-ctl /system/bin/sh -c "exec /system/xbin/cf-win-ctl"
    class late_start
    user root
    group root system inet
    seclabel u:r:su:s0
"@
$tmpRc = "$env:TEMP\cf-win-ctl.rc"
[IO.File]::WriteAllText($tmpRc, ($ctlRc -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
Invoke-Adb push $tmpRc "/system/etc/init/cf-win-ctl.rc"
Remove-Item $tmpRc -Force -ErrorAction SilentlyContinue

Invoke-Adb shell "chmod 0755 /system/xbin/cf-win-ctl /vendor/bin/cf-flash-zip.sh && chown 0:2000 /system/xbin/cf-win-ctl /vendor/bin/cf-flash-zip.sh && chcon u:object_r:su_exec:s0 /system/xbin/cf-win-ctl && chmod 0644 /system/etc/init/cf-win-ctl.rc && chown 0:0 /system/etc/init/cf-win-ctl.rc && restorecon -RF /vendor/bin/cf-flash-zip.sh /system/etc/init/cf-win-ctl.rc"

Write-Host "=== 3b. Install 3D OpenGL AddressSpaceStream Fast Shim + Dynamic PM QoS ==="
$asgShimDir = Join-Path $assets "asg_shim"
if (Test-Path (Join-Path $asgShimDir "libOpenglSystemCommon_shim.so")) {
    Invoke-Adb shell "if [ ! -f /vendor/lib64/libOpenglSystemCommon_real.so ]; then cp -a /vendor/lib64/libOpenglSystemCommon.so /vendor/lib64/libOpenglSystemCommon_real.so; fi"
    Invoke-Adb push (Join-Path $asgShimDir "libOpenglSystemCommon_shim.so") "/vendor/lib64/libOpenglSystemCommon.so"
    Invoke-Adb push (Join-Path $asgShimDir "cf-perf.rc") "/system/etc/init/cf-perf.rc"
    Invoke-Adb shell "chmod 0644 /vendor/lib64/libOpenglSystemCommon.so /vendor/lib64/libOpenglSystemCommon_real.so /system/etc/init/cf-perf.rc && chown 0:0 /vendor/lib64/libOpenglSystemCommon.so /vendor/lib64/libOpenglSystemCommon_real.so /system/etc/init/cf-perf.rc && chcon u:object_r:same_process_hal_file:s0 /vendor/lib64/libOpenglSystemCommon.so /vendor/lib64/libOpenglSystemCommon_real.so && restorecon /system/etc/init/cf-perf.rc"
}
# Deploy upgraded upstream AOSP Android 17 ANGLE (64-bit + 32-bit, includes FindPreciseNodes.cpp fixes)
$angleAssetDir = Join-Path $assets "angle"
if (Test-Path (Join-Path $angleAssetDir "lib64\libGLESv2_angle.so")) {
    foreach ($so in @("libEGL_angle.so", "libGLESv1_CM_angle.so", "libGLESv2_angle.so")) {
        Invoke-Adb push (Join-Path $angleAssetDir "lib64\$so") "/vendor/lib64/egl/$so"
        Invoke-Adb push (Join-Path $angleAssetDir "lib\$so") "/vendor/lib/egl/$so"
    }
    Invoke-Adb shell "chmod 0644 /vendor/lib64/egl/*_angle.so /vendor/lib/egl/*_angle.so && chown 0:0 /vendor/lib64/egl/*_angle.so /vendor/lib/egl/*_angle.so && chcon u:object_r:same_process_hal_file:s0 /vendor/lib64/egl/*_angle.so /vendor/lib/egl/*_angle.so"
}
# Keep guest vulkan.ranchu.so enabled for ANGLE-over-Vulkan OpenGL ES 3.2 (0x30002) + Android Extension Pack (AEP)
Invoke-Adb shell "if [ -f /vendor/lib64/hw/vulkan.ranchu.so.disabled ] && [ ! -f /vendor/lib64/hw/vulkan.ranchu.so ]; then mv /vendor/lib64/hw/vulkan.ranchu.so.disabled /vendor/lib64/hw/vulkan.ranchu.so; fi; if [ -f /vendor/lib/hw/vulkan.ranchu.so.disabled ] && [ ! -f /vendor/lib/hw/vulkan.ranchu.so ]; then mv /vendor/lib/hw/vulkan.ranchu.so.disabled /vendor/lib/hw/vulkan.ranchu.so; fi"
$aepXml = @"
<?xml version="1.0" encoding="utf-8"?>
<permissions>
    <feature name="android.hardware.opengles.aep" />
</permissions>
"@
$tmpAep = "$env:TEMP\android.hardware.opengles.aep.xml"
[IO.File]::WriteAllText($tmpAep, ($aepXml -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
Invoke-Adb push $tmpAep "/vendor/etc/permissions/android.hardware.opengles.aep.xml"
Remove-Item $tmpAep -Force -ErrorAction SilentlyContinue
$vkXml = @"
<?xml version="1.0" encoding="utf-8"?>
<permissions>
    <feature name="android.hardware.vulkan.level" version="1" />
    <feature name="android.hardware.vulkan.version" version="4206592" />
    <feature name="android.hardware.vulkan.compute" version="0" />
</permissions>
"@
$tmpVk = "$env:TEMP\android.hardware.vulkan.rtx.xml"
[IO.File]::WriteAllText($tmpVk, ($vkXml -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
Invoke-Adb push $tmpVk "/vendor/etc/permissions/android.hardware.vulkan.rtx.xml"
Remove-Item $tmpVk -Force -ErrorAction SilentlyContinue
Invoke-Adb shell "chmod 0644 /vendor/etc/permissions/android.hardware.opengles.aep.xml /vendor/etc/permissions/android.hardware.vulkan.rtx.xml && chown 0:0 /vendor/etc/permissions/android.hardware.opengles.aep.xml /vendor/etc/permissions/android.hardware.vulkan.rtx.xml && restorecon /vendor/etc/permissions/android.hardware.opengles.aep.xml /vendor/etc/permissions/android.hardware.vulkan.rtx.xml"

Write-Host "=== 4. Flash MindTheGapps 14.0.0 x86_64 via cf-flash-zip.sh ==="
Invoke-Adb push "$assets\MindTheGapps-14.0.0-x86_64-20250330.zip" "/data/local/tmp/gapps14.zip"
Invoke-Adb shell "/system/bin/sh /vendor/bin/cf-flash-zip.sh /data/local/tmp/gapps14.zip && rm -f /data/local/tmp/gapps14.zip"
if (Test-Path "$assets\privapp-permissions-gms-extra.xml") {
    Invoke-Adb push "$assets\privapp-permissions-gms-extra.xml" "/product/etc/permissions/privapp-permissions-gms-extra.xml"
    Invoke-Adb shell "chmod 0644 /product/etc/permissions/privapp-permissions-gms-extra.xml && chown 0:0 /product/etc/permissions/privapp-permissions-gms-extra.xml && restorecon /product/etc/permissions/privapp-permissions-gms-extra.xml 2>/dev/null || true"
}

Write-Host "=== 5. Install HostImeBridge.apk ==="
Invoke-Adb install -r -g "$assets\HostImeBridge.apk"
Invoke-Adb shell "locksettings set-disabled true 2>/dev/null || true; settings put system screen_off_timeout 2147483647; settings put global stay_on_while_plugged_in 7; settings put global cached_apps_freezer disabled; device_config put activity_manager_native_boot use_freezer false; settings put secure show_ime_with_hard_keyboard 0; settings put secure credential_service com.google.android.gms/.auth.api.credentials.credman.service.PasswordAndPasskeyService; settings put secure credential_service_primary com.google.android.gms/.auth.api.credentials.credman.service.PasswordAndPasskeyService; settings put secure autofill_service com.google.android.gms/.autofill.service.AutofillService; settings put global device_provisioned 1; settings put secure user_setup_complete 1; sync"

Write-Host "=== Cleanly rebooting cfvmm.exe to activate Widevine L3 + Houdini 14 + GApps + cf-win-ctl ==="
$old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
& $adb -s $serial shell "sync; reboot -p" 2>$null | Out-Null
$ErrorActionPreference = $old
Start-Sleep -Seconds 3
Stop-CfVmm

Write-Host "=== Boot 2: Activate & Verify EVERYTHING Live ==="
$vmm2 = Start-CfVmm
Start-Sleep -Seconds 5
Run-AdbOut @("root") | Out-Null
Start-Sleep -Seconds 2
Run-AdbOut @("connect", $serial) | Out-Null

# Enable HostImeBridge as default IME
$old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
& $adb -s $serial shell "ime enable com.cfwin.hostime/.HostImeService; ime set com.cfwin.hostime/.HostImeService; settings put secure show_ime_with_hard_keyboard 0; settings put global device_provisioned 1; settings put secure user_setup_complete 1; wm dismiss-keyguard; input keyevent 3"
Start-Sleep -Seconds 2

Write-Host "=== VERIFICATION SUMMARY ==="
& $adb -s $serial shell @'
echo "ABI=$(getprop ro.product.cpu.abilist)"
echo "ABI64=$(getprop ro.product.cpu.abilist64)"
echo "ABI32=$(getprop ro.product.cpu.abilist32)"
echo "BRIDGE=$(getprop ro.dalvik.vm.native.bridge)"
echo "IME=$(settings get secure default_input_method)"
echo "--- BINFMT_MISC ---"
ls -la /proc/sys/fs/binfmt_misc/ 2>/dev/null || true
echo "--- WIDEVINE / DRM ---"
service list | grep -iE "drm|widevine" || true
ps -A | grep -iE "widevine|drm|cf-win-ctl" || true
dumpsys media.drm | head -n 40 || true
echo "--- GAPPS / IME PACKAGES ---"
pm list packages | grep -iE "vending|gms|gsf|hostime" || true
echo "--- DISK SPACE ---"
df -h /mnt/scratch /system /vendor /product /system_ext
echo "--- INTERNET ---"
ping -c 1 -W 3 8.8.8.8 || true
'@

# Screenshot Home Screen with Play Store icon
& $adb -s $serial shell "timeout 6 screencap -p /data/local/tmp/sc_gapps_home.png; ls -l /data/local/tmp/sc_gapps_home.png"
& $adb -s $serial pull /data/local/tmp/sc_gapps_home.png "$art\android_sc_gapps_home.png" 2>&1 | Out-Host

# Launch Play Store & screenshot
& $adb -s $serial shell "am start -n com.android.vending/com.android.vending.AssetBrowserActivity"
Start-Sleep -Seconds 4
& $adb -s $serial shell "timeout 6 screencap -p /data/local/tmp/sc_playstore.png; ls -l /data/local/tmp/sc_playstore.png"
& $adb -s $serial pull /data/local/tmp/sc_playstore.png "$art\android_sc_playstore.png" 2>&1 | Out-Host
& $adb -s $serial shell "sync"
$ErrorActionPreference = $old

Stop-CfVmm
Write-Host "=== PROVISIONING & BOOT 2 VERIFICATION DONE ==="
