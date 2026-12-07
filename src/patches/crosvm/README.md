# `crosvm` → `cfvmm.exe` Patch (`src/patches/crosvm/`)

- **Target submodule**: `repos/crosvm` (`https://github.com/google/crosvm.git`)
- **Pinned base commit**: `9596d8cb7e254e9b1925679a473fc914825bebbd`
- **Patch file**: [`crosvm-aehd-win.patch`](./crosvm-aehd-win.patch) (28 modified files + 3 new files)

## Key Changes Included

1. **Google AEHD v2.2 (`gvm`) Hypervisor & IRQChip Backend** (`hypervisor/src/gvm/{mod.rs,gvm_sys.rs}`, `devices/src/irqchip/gvm.rs`, `src/sys/windows.rs`, `src/sys/windows/run_vcpu.rs`, `x86_64/src/acpi.rs`):
   - Native `\\.\AEHD` hypervisor support without WHP or Hyper-V.
   - Enforces AEHD's `509` user memslot cap (`ENOSPC`) and fixes `mem_slot_gaps` rollback.
   - Exposes zero-coupling `GfxstreamAehdDirtyBridge` (`AEHD_MEM_LOG_DIRTY_PAGES` + `AEHD_GET_DIRTY_LOG` ioctl `0x42`) for `libgfxstream_backend.dll` ReBAR Shadow-VRAM.
2. **Native Embedded Display, Live Rotation & Dynamic Refresh** (`gpu_display/src/gpu_display_win/*`, `devices/src/virtio/gpu/{edid.rs,virtio_gpu.rs}`, `vm_control/src/sys/windows/gpu.rs`):
   - `CROSVM_PARENT_HWND` child window embedding with live 90° rotation and touch coordinate remapping.
   - Dynamic EDID refresh rate generation (`CROSVM_FPS_LIMIT` / `CROSVM_VSYNC`) and non-blocking presentation pacing.
3. **Networking & Input** (`net_util/src/slirp/sys/windows*`, `devices/src/virtio/input/*`, `third_party/libslirp-rs/`):
   - `CROSVM_HOSTFWD` port forwarding (e.g. `15555:5555`) and guest → host `10.0.2.2` loopback.
   - Multi-touch & Win32 keyboard input translation.
4. **WASAPI Audio Resilience** (`win_audio/src/win_audio_impl/{mod.rs,async_stream.rs}`):
   - 80 ms WASAPI buffer duration, bounded 500 ms event wait timeout, automatic stream reinitialization on `ReleaseBuffer()` errors, and 1 s cooldown auto-recovery out of `NoopRenderer` so VM stutters never cause permanent audio loss.
