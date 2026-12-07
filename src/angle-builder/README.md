# Android 17 ANGLE Windows Builder (`src/angle-builder/`)

Standalone Windows build harness that compiles upstream AOSP Android 17 ANGLE (`repos/angle`) directly from `Android.bp` using **Windows Android NDK + Ninja** — requiring zero WSL2, zero Linux VM, and zero Hyper-V.

## Files

- **`build_angle_android.py`**: Parses `repos/angle/Android.bp`, generates SPIR-V/ANGLE lookup tables, and builds SP-HAL-compliant `libEGL_angle.so`, `libGLESv1_CM_angle.so`, and `libGLESv2_angle.so` for both `x86_64` and `x86` (Android API 34), statically linking `libc++` and `libz.a` so runtime `DT_NEEDED` dependencies remain strictly LL-NDK (`libc`, `libm`, `libdl`, `liblog`, `libnativewindow`).
- [`zlib_google/`](./zlib_google/): Portable Chromium `compression_utils_portable.{h,cc}` sources required by ANGLE's shader blob compression.

## Usage

First apply the ANGLE patch onto `repos/angle`:

```powershell
..\..\src\scripts\apply-patches.ps1
python .\build_angle_android.py           # builds both x86_64 and x86
python .\build_angle_android.py x86_64    # builds x86_64 only
```

Outputs are written under `out/angle-build/out-{x86_64,x86}/`.
