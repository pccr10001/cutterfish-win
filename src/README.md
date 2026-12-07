# First-Party Source & Patches (`src/`)

All custom host applications, Android guest daemons, build tooling, configuration templates, and upstream patch sets live in this directory.

| Directory | Language / Stack | Purpose |
|---|---|---|
| [`Android14Win/`](./Android14Win/) | C# / .NET 9 WPF | Native Windows desktop launcher, embedded `HwndHost` Vulkan viewport, settings & installer UI |
| [`android-ctl/`](./android-ctl/) | C / POSIX sh / PowerShell | Guest TCP control daemon (`cf-win-ctl` on `:27184`) and live flashable ZIP engine (`cf-flash-zip.sh`) |
| [`android-ime/`](./android-ime/) | Java / Android SDK | Guest IME APK (`HostImeBridge`, `:27183`) for host CJK/Emoji input, bidirectional clipboard & rotation |
| [`asg-shim/`](./asg-shim/) | C / Android NDK | Guest `libOpenglSystemCommon` AddressSpaceStream zero-alloc fast-path shim |
| [`angle-builder/`](./angle-builder/) | Python 3 / NDK / Ninja | Standalone Windows builder for AOSP Android 17 ANGLE (`x86_64` + `x86`) |
| [`config/`](./config/) | JSON / XML | Example `vm-settings.json` and Android 14 GMS privileged permissions XML |
| [`scripts/`](./scripts/) | PowerShell / Batch | Patch applier, AEHD installer, Cuttlefish guest provisioner & desktop launcher script |
| [`patches/`](./patches/) | Unified Git Diffs | Reproducible patches applied onto `../repos/{crosvm,gfxstream,angle}` |
