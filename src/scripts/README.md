# Automation, Packaging & Provisioning Scripts (`src/scripts/`)

Host-side and guest-side helper scripts for patching upstream submodules, packaging GitHub Releases, flashing the Android 14 guest overlay, fixing Android 14 GApps CredentialManager sign-in, installing Google AEHD, and launching `Android14Win`.

## Files

- **`apply-patches.ps1`**: Verifies (`-CheckOnly`) or applies all unified patches under `src/patches/` onto the initialized Git submodules in `repos/{crosvm,gfxstream,angle}`.
- **`package-release.ps1`**: Builds a clean Release of `src/Android14Win` and generates two GitHub Release archives in `out/release/` (plus `SHA256SUMS.txt`) using POSIX `/` paths and Unix permissions:
  - `cuttlefish-win-guest-flashable.zip` — Directly flashable Android 14 guest package (`META-INF/com/google/android/update-binary` + first-party ANGLE 17, `asg_shim`, `cf-win-ctl`, `cf-flash-zip.sh`, `HostImeBridge.apk`, IDC, Vulkan/AEP & GMS permission XMLs).
  - `cuttlefish-win-host-release.zip` — Ready-to-extract Windows 11 host runtime (`Android14Win.exe`, minimal 4-file `crosvm-bin/`, `install-aehd.bat`, scripts, embedded guest flashable ZIP, and `README-INSTALL.md`).
- **`guest-update-binary.sh`**: Embedded as `META-INF/com/google/android/update-binary` inside `cuttlefish-win-guest-flashable.zip`. Performs atomic `.new -> mv -f` installation (zero `ETXTBSY`/`SIGBUS` on live Android), idempotent `asg_shim` backup-before-replace, SELinux context assignment, `HostImeBridge.apk` installation, and automatic Android 14 Play Store `GmsCore` promotion for CredentialManager.
- **`flash-guest-via-adb.ps1`**: One-time ADB bootstrapper to flash `cuttlefish-win-guest-flashable.zip` onto a brand-new stock AOSP Cuttlefish Android 14 image before `cf-win-ctl` / `cf-flash-zip.sh` exist.
- **`fix-gapps-credman.sh`**: Standalone guest shell script to apply `privapp-permissions-gms-extra.xml`, promote Play Store-updated `GmsCore` split APKs from `/data/app/` into `/product/priv-app/GmsCore/`, and configure Android 14 `credential_service` / `autofill_service` settings so Google Sign-In works in games & apps.
- **`install-aehd.bat`**: Requests UAC elevation and installs Google AEHD v2.2 from `runtime/aehd/extracted/` without enabling Hyper-V or rebooting Windows.
- **`provision-cuttlefish.ps1`**: End-to-end Cuttlefish Android 14 provisioner automating overlayfs setup, optional Widevine L3 APEX + Intel Houdini 14.0 (`SGNight/Arm-NativeBridge`) + MindTheGapps 14.0.0 `x86_64`, plus all first-party guest components. Respects `$env:CUTTLEFISH_WIN_ROOT` (defaults to `<repo>/runtime`).
- **`start-android14-win.bat`**: Builds `Android14Win` (`Release`) if missing and launches `Android14Win.exe`.
