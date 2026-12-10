# Cuttlefish Android 14 Native Windows VM (`cuttlefish-win`)

A native Windows 11 Android 14 virtual machine built on **Cuttlefish**, **Google AEHD v2.2** (no Hyper-V / WHP required — coexists cleanly with VMware Workstation), **`cfvmm.exe`** (patched `crosvm`), self-built upstream **`libgfxstream_backend.dll`** (pure Vulkan 1.3 host backend + ANGLE-over-Vulkan OpenGL ES 3.2), and a native **.NET 9 WPF** desktop frontend (`Android14Win`).

## Highlights

- **Zero Hyper-V / Zero QEMU**: Uses Google AEHD v2.2 (`\\.\AEHD`) directly via a custom `gvm` hypervisor + kernel IRQChip backend in `cfvmm.exe`.
- **Launcher settings**: The icon-only sidebar shows tooltips on hover. The launcher supports English and Traditional Chinese, while logs stay in English. Restart actions ask for confirmation. The experimental CPU ASTC option is off by default (GPU decoding); it requires a confirmed Android restart and can reduce performance.
- **Zero-Streaming Native GPU Presentation**: Embeds the `gfxstream` Vulkan swapchain directly inside WPF (`HwndHost`) with live 90° hardware rotation, multi-GPU selection (`NVIDIA RTX` / `AMD Radeon` / `Intel`), dynamic EDID refresh rates, and up to 120 FPS presentation.
- **High-Performance 3D Gaming Stack (Vulkan 1.3 + OpenGL ES 3.2 / AEP)**:
  - AEHD NPT hardware dirty-page **ReBAR Shadow-VRAM** (`AehdRebarTracker` + 4-thread parallel sync) eliminating the discrete-GPU PCIe host-pointer bandwidth cliff.
  - Hybrid **ASTC → BC3 / lossless RGBA8** GPU decompression with exact RGB565 indexing and persistent pipeline caching.
  - Transparent NVIDIA **`_NVDICT_`** pipeline cache dictionary stripping/reinsertion + SPIR-V `VkShaderModule` deduplication + `OpSelect` `RelaxedPrecision` compiler-crash guard.
  - Guest **Android 17 ANGLE** (`x86_64` + `x86`) and zero-alloc **`asg_shim`** AddressSpaceStream fast-path.
- **Desktop Integration (ADB-Free)**:
  - Unified `.apk` / `.xapk` / `.apks` / `.apkm` / `.zip` + OBB drag-and-drop installer (`cf-win-ctl`).
  - Real-time bidirectional Host ↔ Guest clipboard sync and Windows CJK/Emoji IME input (`HostImeBridge`).
  - Bidirectional Host ↔ Guest auto-rotation backed by a virtual accelerometer.
  - WASAPI 80 ms audio buffer with automatic stutter/device-loss recovery.
- **GApps / Google Play Services Fixes Included**:
  - Live writable-system MindTheGapps ZIP flashing (`cf-flash-zip.sh`) with automatic `system/product` & `system/system_ext` mapping, `restorecon`, and desktop OOBE bypass (`device_provisioned=1`, `user_setup_complete=1`).
  - Android 14 **CredentialManager / Google Sign-In** fix (`privapp-permissions-gms-extra.xml` + automatic Play Store `GmsCore` promotion to `/product/priv-app/GmsCore/` via `cuttlefish-win-guest-flashable.zip` or `fix-gapps-credman.sh`) so Android 14 grants `PROVIDE_DEFAULT_ENABLED_CREDENTIAL_SERVICE` & `PROVIDE_REMOTE_CREDENTIALS`.
  - Host `ShaderTranslator.h` ABI fix resolving Google Play Store video-preview crashes, plus real OpenGL ES 3.2 / AEP & Vulkan 1.3 / Level 1 feature XMLs and 9 GB default RAM for AAA game compatibility.

## Repository Structure

```text
cuttlefish-win/
├── README.md                  # You are here
├── LICENSE                    # MIT License (upstream submodules keep their own licenses)
├── .gitmodules                # Pinned upstream Git submodules under repos/
├── src/                       # All first-party code, build scripts, configs & upstream patches
│   ├── Android14Win/          # .NET 9 WPF desktop launcher & embedded display host
│   ├── android-ctl/           # Guest TCP control daemon (cf-win-ctl) & ZIP flasher
│   ├── android-ime/           # Guest HostImeBridge APK (CJK IME + clipboard + rotation)
│   ├── asg-shim/              # Guest AddressSpaceStream fast-path shim
│   ├── angle-builder/         # Standalone Windows NDK+Ninja builder for Android 17 ANGLE
│   ├── config/                # Example VM settings & GMS priv-app permissions XML
│   ├── scripts/               # Patch applier, release packager, ADB flasher, GApps CredMan fixer & provisioner
│   └── patches/               # Clean unified git patches for crosvm, gfxstream, and ANGLE
└── repos/                     # Upstream Git submodules (pinned to exact base commits)
    ├── crosvm/                # google/crosvm @ 9596d8cb
    ├── gfxstream/             # AOSP hardware/google/gfxstream @ 4171f6a5
    ├── angle/                 # AOSP external/angle @ 86233b35
    └── aehd/                  # google/android-emulator-hypervisor-driver @ 84d47bed
```

Every folder contains its own `README.md` with build commands and design details.

## Prebuilt Release Packages & Exact File Placement

GitHub Releases distributes two clean first-party archives generated reproducibly by `.\src\scripts\package-release.ps1`:

### 1. Windows Host Release (`cuttlefish-win-host-release.zip`)

Extract to any folder on Windows (e.g., `C:\cuttlefish-win\`):

```text
cuttlefish-win/
├── Android14Win.exe                         # .NET 9 WPF launcher (plus Android14Win.dll / .deps.json / .runtimeconfig.json)
├── vm-settings.example.json                 # Template (auto-saved as vm-settings.json on first Settings save)
├── install-aehd.bat                         # Run as Administrator to install AEHD v2.2 from aehd\extracted\
├── README-INSTALL.md                        # Quick installation guide
├── crosvm-bin/                              # Native Windows VMM + Host Vulkan Backend (only 4 files needed!)
│   ├── cfvmm.exe                            # Patched crosvm + AEHD v2.2
│   ├── libgfxstream_backend.dll             # Self-built upstream gfxstream
│   ├── libslirp-0.dll                       # User-mode NAT networking
│   └── r8Brain.dll                          # Audio resampler
├── guest-flashable/
│   └── cuttlefish-win-guest-flashable.zip   # Directly flashable Android 14 guest ZIP
├── scripts/
│   ├── flash-guest-via-adb.ps1              # First-time ADB bootstrap flasher for brand-new Cuttlefish images
│   ├── fix-gapps-credman.sh                 # Standalone Android 14 CredentialManager / Google Sign-In fixer
│   └── provision-cuttlefish.ps1             # Full automated provisioner (with optional Houdini/Widevine/MindTheGapps)
├── aehd/extracted/                          # <-- User extracts Google AEHD v2.2 release zip here
└── cf-img/run/                              # <-- User places AOSP Cuttlefish Android 14: kernel, initrd.img, os_disk.img
```

### 2. Directly Flashable Android 14 Guest ZIP (`cuttlefish-win-guest-flashable.zip`)

Contains `META-INF/com/google/android/update-binary` (atomic `.new -> mv -f` installer, safe idempotent `asg_shim` backup, exact SELinux labels) and deploys every first-party guest component to its exact Android partition path:

| Component inside ZIP | Guest Destination on Android 14 | Mode / Owner / SELinux Context |
|---|---|---|
| `cf-win-ctl` | `/system/xbin/cf-win-ctl` | `0755` / `0:2000` / `u:object_r:su_exec:s0` |
| `cf-win-ctl.rc`, `cf-perf.rc` | `/system/etc/init/` | `0644` / `0:0` / `restorecon` |
| `cf-flash-zip.sh` | `/vendor/bin/cf-flash-zip.sh` | `0755` / `0:2000` / `restorecon` |
| `libOpenglSystemCommon_shim.so` | `/vendor/lib64/libOpenglSystemCommon.so` (safely backs up stock -> `_real.so`) | `0644` / `0:0` / `u:object_r:same_process_hal_file:s0` |
| Android 17 ANGLE (`libEGL_angle.so`, `libGLESv1_CM_angle.so`, `libGLESv2_angle.so`) | `/vendor/lib64/egl/` & `/vendor/lib/egl/` | `0644` / `0:0` / `u:object_r:same_process_hal_file:s0` |
| `android.hardware.opengles.aep.xml`, `android.hardware.vulkan.rtx.xml` | `/vendor/etc/permissions/` | `0644` / `0:0` / `restorecon` |
| `Crosvm_Virtio_Multitouch_Touchscreen_0.idc` | `/vendor/usr/idc/` & `/system/usr/idc/` | `0644` / `0:0` / `restorecon` |
| `privapp-permissions-gms-extra.xml` | `/product/etc/permissions/` (+ auto-promotes updated Play Store `GmsCore`) | `0644` / `0:0` / `restorecon` |
| `HostImeBridge.apk` | Installed via `pm install -r -g` & enabled as default IME (recovery fallback: `/system/app/HostImeBridge/`) | — |

**How to flash `cuttlefish-win-guest-flashable.zip`:**
- **First time on a brand-new stock Cuttlefish image** (before `cf-win-ctl` exists): boot `Android14Win.exe`, then run:
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\scripts\flash-guest-via-adb.ps1
  ```
- **Subsequent updates (ADB-free)**: open `Android14Win.exe` and drag-and-drop `cuttlefish-win-guest-flashable.zip` onto the window (or click **`📦 安裝套件`**). It flashes live and automatically reboots Android.

## Third-Party Runtime & Guest Packages (Upstream Repos & Installation)

Due to licensing and file size, the following components are **not** included in Git or GitHub Releases. Obtain them from their upstream sources:

### 1. Google AEHD v2.2 (Windows Host Hypervisor Driver)
- **Source**: [google/android-emulator-hypervisor-driver v2.2](https://github.com/google/android-emulator-hypervisor-driver/releases/download/v2.2/aehd-windows_v2_2_0.zip)
- **Install**: Extract into `aehd\extracted\` and run `install-aehd.bat` as Administrator (no reboot, no Hyper-V).

### 2. AOSP Cuttlefish Android 14 `x86_64` System Image
- **Source**: [AOSP CI (`ci.android.com`)](https://ci.android.com/) (`aosp-android14-gsi` / Android 14 `aosp_cf_x86_64_only_phone-userdebug`)
- **Install**: Place `kernel`, `initrd.img`, and `os_disk.img` into `cf-img\run\`.

### 3. MindTheGapps 14.0.0 (`x86_64`) + Android 14 CredentialManager Fix
- **Sources**:
  - Official SourceForge: [MindTheGapps-14.0.0-x86_64-20250330.zip](https://sourceforge.net/projects/mindthegapps/files/x86_64/20250330/MindTheGapps-14.0.0-x86_64-20250330.zip)
  - Community GitHub Mirrors/Builders: [s1204IT/MindTheGappsBuilder](https://github.com/s1204IT/MindTheGappsBuilder/releases) · [MustardChef/MindTheGapps-14.0.0-x86_64](https://github.com/MustardChef/MindTheGapps-14.0.0-x86_64/releases)
- **Install**:
  1. Drag-and-drop `MindTheGapps-14.0.0-x86_64-20250330.zip` onto `Android14Win.exe` (or click `📦 安裝套件`). `cf-flash-zip.sh` automatically converts MindTheGapps' recovery tree for live Cuttlefish overlayfs and sets `device_provisioned=1` / `user_setup_complete=1` to skip phone SetupWizard.
  2. Sign in to Google Play Store and let Google Play Services (`com.google.android.gms`) self-update once in the background.
  3. **Fix Android 14 Google Sign-In (`CredentialManager` / `GoogleIdService`)**: Re-flash `cuttlefish-win-guest-flashable.zip` via `📦 安裝套件` (or run `src/scripts/fix-gapps-credman.sh` over ADB) and reboot. This installs `privapp-permissions-gms-extra.xml` and promotes the Play Store-updated `GmsCore` split APKs into `/product/priv-app/GmsCore/`, allowing Android 14 `PermissionManager` to grant `PROVIDE_DEFAULT_ENABLED_CREDENTIAL_SERVICE` and `PROVIDE_REMOTE_CREDENTIALS`.

### 4. Intel Houdini 14.0 (`arm64-v8a` + `armeabi-v7a` ARM Native Bridge)
- **Upstream Repos**:
  - Prebuilt Archive (used directly by `provision-cuttlefish.ps1`): [SGNight/Arm-NativeBridge](https://github.com/SGNight/Arm-NativeBridge) (`14.0/` folder — `14.0.0_y.GoogleGame_com1.3` / `14.0.0_z.GoogleGame_com1.3`)
  - Source / Makefile Reference: [supremegamers/vendor_intel_proprietary_houdini](https://github.com/supremegamers/vendor_intel_proprietary_houdini) (branch `hpe-14`)
- **Install**:
  1. Clone the `14.0/` directory from `https://github.com/SGNight/Arm-NativeBridge` into `runtime\assets\houdini14\`:
     ```powershell
     git clone --filter=blob:none --sparse https://github.com/SGNight/Arm-NativeBridge.git runtime\assets\houdini14
     git -C runtime\assets\houdini14 sparse-checkout set 14.0
     ```
  2. Run `.\src\scripts\provision-cuttlefish.ps1` (which packs `14.0\system`, pushes it to `/system`, strips CRLF from `/system/etc/binfmt_misc/*`, copies `cpuinfo` to `/system/etc/cpuinfo.arm{,64}.txt`, installs `/system/xbin/cf-houdini-linker.sh` & `/system/etc/init/houdini.rc` to permit `/system/${LIB}/arm{,64}` in `/linkerconfig`, patches `ro.dalvik.vm.native.bridge=libhoudini.so` & `ro.product.cpu.abilist=x86_64,x86,arm64-v8a,armeabi-v7a,armeabi` in `build.prop`, and reboots).

### 5. Google Widevine L3 DRM Vendor APEX (`com.google.android.widevine.nonupdatable.apex`)
- **Upstream Sources**:
  - **Official Google Android 14 Emulator System Image** (recommended — exact APEX verified on Cuttlefish):
    Download `https://dl.google.com/android/repository/sys-img/google_apis/x86_64-34_r14.zip` → unzip `x86_64/vendor.img` → mount partition 1 (`ext2/ext4`) → extract `/apex/com.google.android.widevine.nonupdatable.apex`.
  - **Community Prebuilt Reference Repos**:
    - [supremegamers/vendor_google_proprietary_widevine-prebuilt](https://github.com/supremegamers/vendor_google_proprietary_widevine-prebuilt)
    - [WayDroid-ATV/vendor_google_proprietary_widevine-prebuilt](https://github.com/WayDroid-ATV/vendor_google_proprietary_widevine-prebuilt)
    - [casualsnek/waydroid_script](https://github.com/casualsnek/waydroid_script) (`stuff/widevine.py`)
- **Install** (choose any method):
  - **Automated (`provision-cuttlefish.ps1`)**: Place `com.google.android.widevine.nonupdatable.apex` into `runtime\assets\` before running `provision-cuttlefish.ps1`.
  - **Via `Android14Win` `📦 安裝套件`**: Zip the file at `vendor/apex/com.google.android.widevine.nonupdatable.apex` and drag-and-drop it onto `Android14Win.exe`.
  - **Manual ADB**:
    ```powershell
    adb root
    adb remount
    adb push com.google.android.widevine.nonupdatable.apex /vendor/apex/com.google.android.widevine.nonupdatable.apex
    adb shell "chmod 0644 /vendor/apex/com.google.android.widevine.nonupdatable.apex && chown 0:0 /vendor/apex/com.google.android.widevine.nonupdatable.apex && chcon u:object_r:vendor_apex_file:s0 /vendor/apex/com.google.android.widevine.nonupdatable.apex && sync && reboot"
    ```

## Build from Source

### 1. Clone with Submodules

```powershell
git clone --recurse-submodules https://github.com/pccr10001/cutterfish-win.git cuttlefish-win
cd cuttlefish-win
```

### 2. Apply Patches to Upstream Submodules

```powershell
.\src\scripts\apply-patches.ps1 -CheckOnly   # Verify patches apply cleanly
.\src\scripts\apply-patches.ps1              # Apply patches onto repos/{crosvm,gfxstream,angle}
```

### 3. Build Components & Package GitHub Releases

1. **VMM (`cfvmm.exe`)**: Build `repos/crosvm` in Release mode with Rust MSVC toolchain (`--features "gfxstream,virgl_renderer,slirp,audio,gpu"`), stage `crosvm.exe` → `runtime/crosvm-bin/cfvmm.exe` alongside `libslirp-0.dll` and `r8Brain.dll`.
2. **Host Vulkan Backend (`libgfxstream_backend.dll`)**: Build `repos/gfxstream` with LLVM `clang-cl` + Ninja (`-DUSE_ANGLE_SHADER_PARSER=ON -DBUILD_STANDALONE=ON -DASTC_CPU_DECODING=ON`), stage into `runtime/crosvm-bin/`. Use the rebuilt DLL with the new launcher; older DLLs do not honor its CPU ASTC switch.
3. **Guest Android 17 ANGLE**: Run `python .\src\angle-builder\build_angle_android.py`.
4. **Guest Daemons & Shim**: Run `.\src\android-ctl\build-ctl.ps1`, `.\src\android-ime\build-apk.ps1`, and `.\src\asg-shim\build-shim.ps1`.
5. **Build WPF App & Package Both Release ZIPs**:
   ```powershell
   .\src\scripts\package-release.ps1 -PrebuiltRoot .\runtime
   ```
   Generates `out\release\cuttlefish-win-host-release.zip`, `out\release\cuttlefish-win-guest-flashable.zip`, and `out\release\SHA256SUMS.txt`.

## License

First-party code under `src/` is licensed under the **MIT License** (see [LICENSE](./LICENSE)). Upstream repositories under `repos/` retain their respective licenses.
