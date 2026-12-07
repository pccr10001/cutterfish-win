# Guest Host IME & Clipboard Bridge (`src/android-ime/`)

Lightweight Android `InputMethodService` APK (`com.cfwin.hostime`) that bridges Windows host CJK/Emoji input, real-time bidirectional clipboard sync, and Display 0 rotation events to `Android14Win` over TCP (`10.0.2.2:27183`).

## Files

- **`src/com/cfwin/hostime/HostImeService.java`**:
  - Connects to `ImeBridgeServer` on `10.0.2.2:27183`.
  - Commits host-composed UTF-8/Base64 text (`COMMIT`) and key events (`KEY`) directly into the active Android `InputConnection`.
  - Listens to `ClipboardManager.OnPrimaryClipChangedListener` for zero-polling Guest → Host clipboard sync (even when no text box is focused) and applies Host → Guest `SET_CLIP` updates.
  - Registers `DisplayManager.DisplayListener` + `onConfigurationChanged` to report live Android rotation (`ROTATION <rot> <w> <h>`) instantly to the host window.
- **`AndroidManifest.xml`** & **`res/xml/method.xml`**: Android IME manifest and metadata.
- **`build-apk.ps1`**: Zero-Gradle standalone APK build script using Android SDK Build-Tools (`aapt2`, `javac`, `d8`, `zipalign`, `apksigner`). Automatically generates a local debug keystore under `out/assets/cfwin-debug.jks` if absent.

## Build

```powershell
.\build-apk.ps1
```

Output: `out/assets/HostImeBridge.apk`.
