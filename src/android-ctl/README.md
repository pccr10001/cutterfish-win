# Guest Control Daemon (`src/android-ctl/`)

Lightweight root Android guest daemon and flashing utility enabling full desktop control **without requiring ADB**.

## Files

- **`cf_win_ctl.c`**: Connects outbound to the Windows host (`10.0.2.2:27184`) and handles:
  - System keys (`BACK`, `HOME`, `RECENTS`, `VOL_UP`, `VOL_DOWN`, `POWER`) and reversible `adbd` toggle.
  - Coalescing background virtual accelerometer thread (`ACCEL <deg>`, `ROTATE <0..3>`) driving `/vendor/bin/cuttlefish_sensor_injection` without blocking TCP.
  - Streaming package installation (`INSTALL`, `INSTALL_SPLIT` via `pm install-create/write/commit`, `INSTALL_OBB`, `CLEAN_TMP`) and flashable system ZIP dispatch (`FLASH_ZIP`).
  - Pins `debug.sf.latch_unsignaled=0` so SurfaceFlinger never composites incomplete buffers when host VSync is OFF.
- **`cf-flash-zip.sh`**: Live recovery-style ZIP flasher supporting `META-INF/com/google/android/update-binary` and raw partition/overlay extraction (e.g. GApps bundles).
- **`build-ctl.ps1`**: Cross-compiles `cf_win_ctl.c` using the Windows Android NDK (`x86_64-linux-android34-clang`) into `out/assets/cf-win-ctl`.

## Build

```powershell
.\build-ctl.ps1
```
