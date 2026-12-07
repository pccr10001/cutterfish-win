# Guest AddressSpaceStream Fast-Path Shim (`src/asg-shim/`)

Drop-in interposer shim for Android 14 Cuttlefish's `libOpenglSystemCommon.so` that accelerates guest → host `gfxstream` command submission toward 60–120 FPS.

## Files

- **`asg_shim.c`**:
  - Disables Android 14 `HealthMonitor` overhead (`getGlobalHealthMonitor() -> NULL`).
  - Interposes `AddressSpaceStream::{ensureType3Finished, ensureType1Finished, type1Write, allocBuffer}` to eliminate per-packet dead heap allocations (`scudo`) and `atrace` overhead.
  - Routes `<= 256 KB` `writeFully` transfers through Type-1 ring chunking instead of blocking Type-3 drain barriers, with 16 TLS slots and `AsyncUnmapBuffer=1`.
  - Intentionally avoids `/dev/cpu_dma_latency=0` PM QoS pinning to prevent Windows/AEHD host C-state starvation.
- **`real_stub.c`**: Minimal link stub used to produce a `DT_NEEDED` link against renamed `libOpenglSystemCommon_real.so`.
- **`cf-perf.rc`**: Guest `init` RC snippet applying runtime properties and keeping `/dev/cpu_dma_latency` permissions at `0600`.
- **`build-shim.ps1`**: Cross-compiles `libOpenglSystemCommon_shim.so` via Windows Android NDK.

## Build

```powershell
.\build-shim.ps1
```
