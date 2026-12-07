# Android14Win Controls (`src/Android14Win/Controls/`)

Custom WPF controls for native host display integration.

- **`CfDisplayHost.cs`**: Subclasses WPF `HwndHost` to create a lightweight native Win32 child container (`HWND`) whose handle is passed to `cfvmm.exe` via `CROSVM_PARENT_HWND`. Handles DPI-aware resize notifications, focus forwarding, and clean teardown so `gfxstream` renders directly into the WPF viewport with zero frame-copy overhead.
