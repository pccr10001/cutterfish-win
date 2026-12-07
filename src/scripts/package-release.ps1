<#
.SYNOPSIS
    Packages reproducible GitHub Release archives for cuttlefish-win:
      1. out/release/cuttlefish-win-guest-flashable.zip  (Directly flashable Android 14 guest ZIP)
      2. out/release/cuttlefish-win-host-release.zip     (Ready-to-extract Windows 11 host runtime ZIP)
      3. out/release/SHA256SUMS.txt

.DESCRIPTION
    Builds a clean Release build of src/Android14Win, collects first-party host and guest
    binaries from -PrebuiltRoot (default: <repo>/runtime), and packages strictly first-party
    redistributable artifacts (NO proprietary Widevine APEX, Intel Houdini, MindTheGapps,
    AOSP disk images, PDB debug symbols, or personal paths).

    Uses Python zipfile to guarantee POSIX forward-slash paths, LF line endings, and Unix
    0755 executable permissions on META-INF/com/google/android/update-binary.
#>
param(
    [string]$PrebuiltRoot = "",
    [string]$OutDir = "",
    [string]$Version = "v1.0.0",
    [switch]$SkipDotnetBuild
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if ([string]::IsNullOrWhiteSpace($PrebuiltRoot)) {
    $PrebuiltRoot = if ($env:CUTTLEFISH_WIN_ROOT) { $env:CUTTLEFISH_WIN_ROOT } else { Join-Path $repoRoot "runtime" }
}
$PrebuiltRoot = (Resolve-Path $PrebuiltRoot).Path

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $repoRoot "out\release"
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

$csproj = Join-Path $repoRoot "src\Android14Win\Android14Win.csproj"
$appReleaseDir = Join-Path $repoRoot "src\Android14Win\bin\Release\net9.0-windows"

if (-not $SkipDotnetBuild) {
    Write-Host "=== [1/4] Building sanitized Android14Win (Release) ==="
    & dotnet build $csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)" }
}
if (-not (Test-Path (Join-Path $appReleaseDir "Android14Win.exe"))) {
    throw "Android14Win.exe not found at $appReleaseDir"
}

# Verify all required first-party prebuilt files exist before packaging
$hostRequired = @(
    "crosvm-bin\cfvmm.exe",
    "crosvm-bin\libgfxstream_backend.dll",
    "crosvm-bin\libslirp-0.dll",
    "crosvm-bin\r8Brain.dll"
)
$guestRequired = @(
    "assets\cf-win-ctl",
    "assets\HostImeBridge.apk",
    "assets\asg_shim\libOpenglSystemCommon_shim.so",
    "assets\angle\lib64\libEGL_angle.so",
    "assets\angle\lib64\libGLESv1_CM_angle.so",
    "assets\angle\lib64\libGLESv2_angle.so",
    "assets\angle\lib\libEGL_angle.so",
    "assets\angle\lib\libGLESv1_CM_angle.so",
    "assets\angle\lib\libGLESv2_angle.so"
)

Write-Host "=== [2/4] Verifying required first-party binaries in $PrebuiltRoot ==="
foreach ($rel in ($hostRequired + $guestRequired)) {
    $full = Join-Path $PrebuiltRoot $rel
    if (-not (Test-Path $full)) {
        throw "Missing required prebuilt binary: $full"
    }
}

$guestZip = Join-Path $OutDir "cuttlefish-win-guest-flashable.zip"
$hostZip  = Join-Path $OutDir "cuttlefish-win-host-release.zip"

$pyScript = @'
import os
import sys
import stat
import pathlib
import zipfile
import hashlib

repo_root = pathlib.Path(sys.argv[1])
prebuilt_root = pathlib.Path(sys.argv[2])
app_release_dir = pathlib.Path(sys.argv[3])
guest_zip_path = pathlib.Path(sys.argv[4])
host_zip_path = pathlib.Path(sys.argv[5])
version = sys.argv[6]

FIXED_DT = (2026, 1, 1, 0, 0, 0)

def write_bytes(zf: zipfile.ZipFile, arcname: str, data: bytes, unix_mode: int = 0o644):
    arcname = arcname.replace("\\", "/")
    zi = zipfile.ZipInfo(arcname, date_time=FIXED_DT)
    zi.compress_type = zipfile.ZIP_DEFLATED
    zi.create_system = 3  # Unix permissions preserved for Android unzip
    zi.external_attr = (unix_mode & 0xFFFF) << 16
    zf.writestr(zi, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)

def write_text_lf(zf: zipfile.ZipFile, arcname: str, text: str, unix_mode: int = 0o644):
    normalized = text.replace("\r\n", "\n").replace("\r", "\n")
    write_bytes(zf, arcname, normalized.encode("utf-8"), unix_mode)

def write_text_crlf(zf: zipfile.ZipFile, arcname: str, text: str, unix_mode: int = 0o644):
    normalized = text.replace("\r\n", "\n").replace("\r", "\n").replace("\n", "\r\n")
    write_bytes(zf, arcname, normalized.encode("utf-8"), unix_mode)

def write_file(zf: zipfile.ZipFile, arcname: str, src: pathlib.Path, unix_mode: int = 0o644, force_lf: bool = False):
    data = src.read_bytes()
    if force_lf:
        data = data.replace(b"\r\n", b"\n")
    write_bytes(zf, arcname, data, unix_mode)

# --- 1. Build directly flashable Android 14 guest ZIP ---
print(f"Building {guest_zip_path} ...")

idc_content = (
    "device.internal = 1\n"
    "touch.deviceType = touchScreen\n"
    "touch.orientationAware = 1\n"
)

ctl_rc_content = (
    'service cf-win-ctl /system/bin/sh -c "exec /system/xbin/cf-win-ctl"\n'
    "    class late_start\n"
    "    user root\n"
    "    group root system inet\n"
    "    seclabel u:r:su:s0\n"
)

aep_xml_content = (
    '<?xml version="1.0" encoding="utf-8"?>\n'
    "<permissions>\n"
    '    <feature name="android.hardware.opengles.aep" />\n'
    "</permissions>\n"
)

vulkan_xml_content = (
    '<?xml version="1.0" encoding="utf-8"?>\n'
    "<permissions>\n"
    '    <feature name="android.hardware.vulkan.level" version="1" />\n'
    '    <feature name="android.hardware.vulkan.version" version="4206592" />\n'
    '    <feature name="android.hardware.vulkan.compute" version="0" />\n'
    "</permissions>\n"
)

updater_script_dummy = "# Dummy updater-script; installation logic lives in update-binary.\n"

with zipfile.ZipFile(guest_zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    # Standard Android flashable metadata
    write_file(zf, "META-INF/com/google/android/update-binary",
               repo_root / "src/scripts/guest-update-binary.sh", unix_mode=0o755, force_lf=True)
    write_text_lf(zf, "META-INF/com/google/android/updater-script", updater_script_dummy, unix_mode=0o644)

    # Control bridge, ZIP flasher, perf & input configs
    write_file(zf, "payload/system/xbin/cf-win-ctl",
               prebuilt_root / "assets/cf-win-ctl", unix_mode=0o755)
    write_text_lf(zf, "payload/system/etc/init/cf-win-ctl.rc", ctl_rc_content, unix_mode=0o644)
    write_file(zf, "payload/system/etc/init/cf-perf.rc",
               repo_root / "src/asg-shim/cf-perf.rc", unix_mode=0o644, force_lf=True)
    write_text_lf(zf, "payload/system/usr/idc/Crosvm_Virtio_Multitouch_Touchscreen_0.idc",
                  idc_content, unix_mode=0o644)
    write_file(zf, "payload/vendor/bin/cf-flash-zip.sh",
               repo_root / "src/android-ctl/cf-flash-zip.sh", unix_mode=0o755, force_lf=True)

    # asg_shim (backed up safely & installed by update-binary)
    write_file(zf, "payload/vendor/lib64/libOpenglSystemCommon_shim.so",
               prebuilt_root / "assets/asg_shim/libOpenglSystemCommon_shim.so", unix_mode=0o644)

    # Android 17 ANGLE (64-bit & 32-bit)
    for so in ("libEGL_angle.so", "libGLESv1_CM_angle.so", "libGLESv2_angle.so"):
        write_file(zf, f"payload/vendor/lib64/egl/{so}",
                   prebuilt_root / "assets/angle/lib64" / so, unix_mode=0o644)
        write_file(zf, f"payload/vendor/lib/egl/{so}",
                   prebuilt_root / "assets/angle/lib" / so, unix_mode=0o644)

    # Vulkan 1.3 / AEP + GApps CredentialManager privileged permissions
    write_text_lf(zf, "payload/vendor/etc/permissions/android.hardware.opengles.aep.xml",
                  aep_xml_content, unix_mode=0o644)
    write_text_lf(zf, "payload/vendor/etc/permissions/android.hardware.vulkan.rtx.xml",
                  vulkan_xml_content, unix_mode=0o644)
    write_file(zf, "payload/product/etc/permissions/privapp-permissions-gms-extra.xml",
               repo_root / "src/config/privapp-permissions-gms-extra.xml", unix_mode=0o644, force_lf=True)

    # Host CJK IME + Clipboard + Auto-Rotation APK
    write_file(zf, "payload/apk/HostImeBridge.apk",
               prebuilt_root / "assets/HostImeBridge.apk", unix_mode=0o644)

# --- 2. Build ready-to-extract Windows host release ZIP ---
print(f"Building {host_zip_path} ...")

release_install_aehd = (
    "@echo off\n"
    "title Install Google AEHD v2.2 Hypervisor Driver\n"
    "echo ============================================================\n"
    "echo   Google AEHD v2.2 (Android Emulator Hypervisor Driver)\n"
    "echo   No Windows reboot required. Does not enable Hyper-V.\n"
    "echo ============================================================\n"
    "net session >nul 2>&1\n"
    "if %errorlevel% neq 0 (\n"
    "    echo Requesting Administrator ^(UAC^) permission...\n"
    '    powershell -NoProfile -Command "Start-Process -FilePath \'%~f0\' -Verb RunAs"\n'
    "    exit /b\n"
    ")\n"
    'set "AEHD_DIR=%~dp0aehd\\extracted"\n'
    'if not exist "%AEHD_DIR%\\silent_install_safe.bat" (\n'
    '    echo ERROR: Extract Google AEHD v2.2 release archive into "%AEHD_DIR%" first.\n'
    "    echo Download: https://github.com/google/android-emulator-hypervisor-driver/releases/download/v2.2/aehd-windows_v2_2_0.zip\n"
    "    pause\n"
    "    exit /b 1\n"
    ")\n"
    'cd /d "%AEHD_DIR%"\n'
    "call silent_install_safe.bat\n"
    "echo.\n"
    "echo === Service Status ===\n"
    "sc query aehd\n"
    "echo.\n"
    "echo Done! You can close this window now.\n"
    "pause\n"
)

readme_install = f"""# Cuttlefish Android 14 Windows Release ({version})

Extract this archive to any local directory (e.g., `C:\\cuttlefish-win\\`).

## 1. Directory Layout (Where Every File Goes)

```text
cuttlefish-win/
├── Android14Win.exe                         # Double-click to launch the Android 14 desktop UI (.NET 9 Desktop Runtime required)
├── vm-settings.example.json                 # Optional template (auto-saved as vm-settings.json on first Settings save)
├── install-aehd.bat                         # Run as Admin to install Google AEHD v2.2 from aehd\\extracted\\
├── crosvm-bin/                              # Native Windows VMM + Host Vulkan Backend
│   ├── cfvmm.exe                            # Patched crosvm (AEHD v2.2 + WASAPI recovery + ReBAR dirty-page bridge)
│   ├── libgfxstream_backend.dll             # Self-built upstream gfxstream (Vulkan 1.3 + ASTC->BC3 + _NVDICT_ + ReBAR)
│   ├── libslirp-0.dll                       # User-mode NAT networking
│   └── r8Brain.dll                          # Audio resampler
├── guest-flashable/
│   └── cuttlefish-win-guest-flashable.zip   # Directly flashable Android 14 guest package!
├── scripts/
│   ├── flash-guest-via-adb.ps1              # One-time ADB flasher for brand-new stock Cuttlefish images
│   ├── fix-gapps-credman.sh                 # Standalone Android 14 CredentialManager / Google Sign-In fixer
│   └── provision-cuttlefish.ps1             # Full automated provisioner (with optional Houdini / Widevine / MindTheGapps)
├── aehd/
│   └── extracted/                           # <-- Extract Google AEHD v2.2 release zip here
└── cf-img/
    └── run/                                 # <-- Place AOSP Cuttlefish Android 14: kernel, initrd.img, os_disk.img
```

## 2. Prerequisites (Third-Party Files You Download Separately)

1. **.NET 9 Desktop Runtime (x64)** & **Visual C++ 2015–2022 Redistributable (x64)**.
2. **Google AEHD v2.2** (Hypervisor driver — no Hyper-V required, coexists with VMware Workstation):
   - Download: `https://github.com/google/android-emulator-hypervisor-driver/releases/download/v2.2/aehd-windows_v2_2_0.zip`
   - Extract into `aehd\\extracted\\`, then run `install-aehd.bat`.
3. **AOSP Cuttlefish Android 14 x86_64 System Images**:
   - Source: `https://ci.android.com` (`aosp-android14-gsi` / Android 14 Cuttlefish `aosp_cf_x86_64_only_phone-userdebug`)
   - Place `kernel`, `initrd.img`, and `os_disk.img` into `cf-img\\run\\`.

## 3. Flashing the Guest Package (`cuttlefish-win-guest-flashable.zip`)

`guest-flashable\\cuttlefish-win-guest-flashable.zip` contains all first-party Android 14 guest components:
- Android 17 ANGLE (`x86_64` + `x86`) -> `/vendor/lib64/egl/` & `/vendor/lib/egl/`
- `asg_shim` (`libOpenglSystemCommon.so` + safe `_real.so` backup + `/system/etc/init/cf-perf.rc`)
- `cf-win-ctl` (`/system/xbin/cf-win-ctl` + `cf-win-ctl.rc`) & `cf-flash-zip.sh` (`/vendor/bin/cf-flash-zip.sh`)
- `HostImeBridge.apk` (Windows CJK IME + bidirectional clipboard + auto-rotation)
- Touchscreen IDC (`/vendor/usr/idc/Crosvm_Virtio_Multitouch_Touchscreen_0.idc`)
- Vulkan 1.3 & OpenGL ES 3.2 AEP feature XMLs (`/vendor/etc/permissions/`)
- GApps Android 14 CredentialManager permissions (`/product/etc/permissions/privapp-permissions-gms-extra.xml`) + automatic Play Store GmsCore promotion!

### First-Time Flash (Brand-New Stock Cuttlefish Image)
1. Launch `Android14Win.exe` and wait for Android 14 to finish booting.
2. Run:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\\scripts\\flash-guest-via-adb.ps1
   ```
3. Android will reboot with `cf-win-ctl`, `cf-flash-zip.sh`, `HostImeBridge`, ANGLE 17, `asg_shim`, and all configs active!

### Subsequent Flashes / Updates (No ADB Needed!)
- Open `Android14Win.exe` -> click **`📦 安裝套件`** (or drag-and-drop `cuttlefish-win-guest-flashable.zip` onto the window). It flashes live and auto-reboots.

## 4. Optional Third-Party Guest Packages (MindTheGapps, Intel Houdini 14, Widevine L3)

### A. MindTheGapps 14.0.0 (`x86_64`) + Android 14 Google Sign-In Fix
- **Source**:
  - Official SourceForge: `https://sourceforge.net/projects/mindthegapps/files/x86_64/20250330/MindTheGapps-14.0.0-x86_64-20250330.zip`
  - GitHub Builders/Mirrors: `https://github.com/s1204IT/MindTheGappsBuilder/releases` / `https://github.com/MustardChef/MindTheGapps-14.0.0-x86_64/releases`
- **Install**:
  1. Drag-and-drop `MindTheGapps-14.0.0-x86_64-20250330.zip` onto `Android14Win.exe` (or click `📦 安裝套件`). `cf-flash-zip.sh` automatically adapts MindTheGapps' recovery layout for live writable-system Cuttlefish and skips phone SetupWizard OOBE.
  2. Sign into Google Play Store and let Google Play Services (`com.google.android.gms`) update once in the background.
  3. **Fix Android 14 Google Sign-In (`CredentialManager` / `GoogleIdService`)**: Re-flash `cuttlefish-win-guest-flashable.zip` via `📦 安裝套件` (or run `scripts\\fix-gapps-credman.sh` over ADB) and reboot. This installs `privapp-permissions-gms-extra.xml` and promotes the updated Google-signed GmsCore into `/product/priv-app/GmsCore/` so Android 14 grants `PROVIDE_DEFAULT_ENABLED_CREDENTIAL_SERVICE`.

### B. Intel Houdini 14.0 (`arm64-v8a` + `armeabi-v7a` ARM Translation)
- **Repos**:
  - Prebuilt Archive (used by `provision-cuttlefish.ps1`): `https://github.com/SGNight/Arm-NativeBridge` (`14.0/` folder — `14.0.0_y/z.GoogleGame_com1.3`)
  - Source/Makefile Reference: `https://github.com/supremegamers/vendor_intel_proprietary_houdini` (branch `hpe-14`)
- **Install**:
  1. Clone `https://github.com/SGNight/Arm-NativeBridge` (`14.0/` folder) into `assets\\houdini14\\` (so `assets\\houdini14\\14.0\\system\\...` exists).
  2. Run `scripts\\provision-cuttlefish.ps1` (or push `14.0/system` -> `/system`, install `/system/xbin/cf-houdini-linker.sh` & `/system/etc/init/houdini.rc`, register `binfmt_misc`, set `ro.dalvik.vm.native.bridge=libhoudini.so` and `ro.product.cpu.abilist=x86_64,x86,arm64-v8a,armeabi-v7a,armeabi` in `build.prop`, then reboot).

### C. Google Widevine L3 DRM Vendor APEX
- **Sources**:
  - Official Google Android 14 Emulator System Image (recommended — exact APEX we verified):
    `https://dl.google.com/android/repository/sys-img/google_apis/x86_64-34_r14.zip`
    -> unzip `x86_64/vendor.img`, mount partition 1, extract `/apex/com.google.android.widevine.nonupdatable.apex`.
  - Community Reference Repos:
    - `https://github.com/supremegamers/vendor_google_proprietary_widevine-prebuilt`
    - `https://github.com/WayDroid-ATV/vendor_google_proprietary_widevine-prebuilt`
    - `https://github.com/casualsnek/waydroid_script` (`stuff/widevine.py`)
- **Install** (either way):
  - **Via `Android14Win` `📦 安裝套件`**: Place `com.google.android.widevine.nonupdatable.apex` at `vendor/apex/com.google.android.widevine.nonupdatable.apex` inside a `.zip` and flash it!
  - **Via ADB**:
    ```powershell
    adb root
    adb remount
    adb push com.google.android.widevine.nonupdatable.apex /vendor/apex/com.google.android.widevine.nonupdatable.apex
    adb shell "chmod 0644 /vendor/apex/com.google.android.widevine.nonupdatable.apex && chown 0:0 /vendor/apex/com.google.android.widevine.nonupdatable.apex && chcon u:object_r:vendor_apex_file:s0 /vendor/apex/com.google.android.widevine.nonupdatable.apex && sync && reboot"
    ```
"""

with zipfile.ZipFile(host_zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    # WPF Release app files at root (exclude .pdb symbols)
    for item in sorted(app_release_dir.iterdir()):
        if item.is_file() and item.suffix.lower() != ".pdb":
            write_file(zf, item.name, item, unix_mode=0o755 if item.suffix.lower() == ".exe" else 0o644)

    # Native VMM & runtime DLLs
    for fname in ("cfvmm.exe", "libgfxstream_backend.dll", "libslirp-0.dll", "r8Brain.dll"):
        write_file(zf, f"crosvm-bin/{fname}", prebuilt_root / "crosvm-bin" / fname,
                   unix_mode=0o755 if fname.endswith(".exe") else 0o644)

    # Configs, batch launcher, README, scripts, and embedded guest flashable ZIP
    write_file(zf, "vm-settings.example.json", repo_root / "src/config/vm-settings.example.json", force_lf=True)
    write_text_crlf(zf, "install-aehd.bat", release_install_aehd)
    write_text_lf(zf, "README-INSTALL.md", readme_install)
    write_file(zf, "guest-flashable/cuttlefish-win-guest-flashable.zip", guest_zip_path)

    write_file(zf, "scripts/flash-guest-via-adb.ps1", repo_root / "src/scripts/flash-guest-via-adb.ps1")
    write_file(zf, "scripts/fix-gapps-credman.sh", repo_root / "src/scripts/fix-gapps-credman.sh", unix_mode=0o755, force_lf=True)
    write_file(zf, "scripts/provision-cuttlefish.ps1", repo_root / "src/scripts/provision-cuttlefish.ps1")

    # Helpful placeholder READMEs in target directories for third-party downloads
    write_text_lf(zf, "cf-img/run/PUT_CUTTLEFISH_ANDROID14_IMAGES_HERE.txt",
                  "Place AOSP Cuttlefish Android 14 x86_64 images here:\n"
                  "  - kernel\n"
                  "  - initrd.img\n"
                  "  - os_disk.img\n")
    write_text_lf(zf, "aehd/extracted/EXTRACT_GOOGLE_AEHD_V2_2_HERE.txt",
                  "Extract aehd-windows_v2_2_0.zip here, then run install-aehd.bat as Administrator.\n"
                  "Download: https://github.com/google/android-emulator-hypervisor-driver/releases/download/v2.2/aehd-windows_v2_2_0.zip\n")

# --- 3. Write SHA256SUMS.txt ---
sums_path = guest_zip_path.parent / "SHA256SUMS.txt"
lines = []
for p in (guest_zip_path, host_zip_path):
    h = hashlib.sha256(p.read_bytes()).hexdigest()
    lines.append(f"{h}  {p.name}\n")
    print(f"  {p.name}: {p.stat().st_size:,} bytes | SHA256={h}")
sums_path.write_text("".join(lines), encoding="utf-8", newline="\n")
print(f"Wrote {sums_path}")
'@

Write-Host "=== [3/4] Generating release archives in $OutDir ==="
$tmpPy = Join-Path $env:TEMP "cf_package_release_$PID.py"
try {
    [IO.File]::WriteAllText($tmpPy, ($pyScript -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
    & python $tmpPy $repoRoot $PrebuiltRoot $appReleaseDir $guestZip $hostZip $Version
    if ($LASTEXITCODE -ne 0) { throw "Python packager failed (exit $LASTEXITCODE)" }
} finally {
    Remove-Item $tmpPy -Force -ErrorAction SilentlyContinue
}

Write-Host "=== [4/4] Done! Release artifacts ready in $OutDir ==="
Get-ChildItem $OutDir | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
