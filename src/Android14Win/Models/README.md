# Android14Win Models (`src/Android14Win/Models/`)

Serializable data models used by the WPF frontend and `SettingsWindow`.

- **`VmSettings.cs`**: Loads and saves `vm-settings.json` (resolution `Width`/`Height`, `Dpi`, `FpsLimit`, `VSync`, `CpuCores`, `MemoryMb` [default `9216 MB`, presets `4–16 GB`], `GpuDevice`, and `EffectiveRefreshRate`). See [`../../config/vm-settings.example.json`](../../config/vm-settings.example.json) for an example file.
