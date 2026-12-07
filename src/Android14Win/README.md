# Android14Win (Windows Desktop Frontend)

Native **.NET 9 WPF** desktop application that hosts the Cuttlefish Android 14 VM directly inside an embedded Win32 child window (`HwndHost`) with zero video-streaming latency.

## Features

- **Single-Instance & Safe Logging**: `Local\Android14Win_SingleInstance` mutex (`App.xaml.cs`) restores the active window; `vmm_last.log` opens with `FileShare.ReadWrite | FileShare.Delete` and PID fallback.
- **Embedded Native Display & Rotation**: Zero-copy `CROSVM_PARENT_HWND` display embedding with one-click Portrait ↔ Landscape toggle and automatic host ↔ guest orientation sync.
- **Unified Package Installer**: Drag-and-drop or button install for `.apk`, `.xapk` (including OBB placement), `.apks`, `.apkm`, multi-split `.apk`, and flashable `.zip` packages without requiring ADB.
- **Live Host ↔ Guest Clipboard & CJK IME**: Bottom IME bar + Win32 `WM_CLIPBOARDUPDATE` listener synced over TCP (`:27183`).
- **Performance & Hardware Settings (`SettingsWindow`)**: Resolution, DPI, FPS Limit (`Unlimited` / `60` / `120`), DWM VSync toggle, real host **Vulkan GPU selector** (`ANDROID_EMU_VK_SELECT_GPU`), vCPU count, RAM (`4–16 GB`), and automatic single-L3-CCD affinity pinning.

## Structure

- [`Controls/`](./Controls/) — Native Win32 `HwndHost` display container.
- [`Models/`](./Models/) — Persistent VM settings model (`vm-settings.json`).
- [`Services/`](./Services/) — VMM process lifecycle, TCP bridges, and Vulkan GPU enumeration.

## Build & Run

```powershell
dotnet build .\Android14Win.csproj -c Release
```

Set `CUTTLEFISH_WIN_ROOT` (or place `crosvm-bin/cfvmm.exe` and `cf-img/run/` next to the executable / parent directory) so `MainWindow.ResolveProjectRoot()` locates the VM runtime assets.
