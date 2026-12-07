# Android14Win Services (`src/Android14Win/Services/`)

Host-side orchestration and communication services for `Android14Win`.

- **`CfVmmHost.cs`**: Launches and monitors `cfvmm.exe` with configured CPU/RAM/GPU/display/audio/network arguments, detects multi-CCD L3 cache topology via `GetLogicalProcessorInformationEx(RelationCache)` to pin `cfvmm.exe` processes to a single L3 CCD, captures auto-flushed `vmm_last.log` with shared read/write handles, and relays live FPS / rotation / viewport resize signals.
- **`ControlBridgeServer.cs`**: Host TCP server on `127.0.0.1:27184` (exposed to guest as `10.0.2.2:27184`) communicating with `cf-win-ctl` for ADB-free navigation, ADB toggle, virtual accelerometer rotation, unified APK/XAPK/APKS/APKM/OBB streaming installation, and live ZIP flashing.
- **`ImeBridgeServer.cs`**: Host TCP server on `127.0.0.1:27183` communicating with `HostImeBridge.apk` for UTF-8 CJK/Emoji text commit, bidirectional clipboard sync (`CLIP`/`SET_CLIP` with echo suppression), and instant Android Display 0 rotation notifications.
- **`VulkanGpuEnumerator.cs`**: Dynamically loads `vulkan-1.dll` to enumerate real host Vulkan physical devices (`RTX` / `AMD` / `Intel`) for the Settings GPU selector and `ANDROID_EMU_VK_SELECT_GPU`.
