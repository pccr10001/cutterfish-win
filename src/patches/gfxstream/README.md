# `gfxstream` → `libgfxstream_backend.dll` Patch (`src/patches/gfxstream/`)

- **Target submodule**: `repos/gfxstream` (`https://android.googlesource.com/platform/hardware/google/gfxstream`)
- **Pinned base commit**: `4171f6a554b3dadf76197fe3b7eeae1a7a9cb133` (`emu-main-dev`)
- **Patch file**: [`gfxstream-win.patch`](./gfxstream-win.patch) (36 modified files + 1 new file)

## Key Changes Included

1. **Windows Standalone `clang-cl` Build & Native Rotated Presentation** (`host/CMakeLists.txt`, `host/vulkan/CMakeLists.txt`, `host/virtio_gpu_frontend.{h,cpp}`, `host/virtio_gpu_gfxstream_renderer.cpp`, `host/vulkan/display_vk.cpp`, `host/vulkan/swap_chain_state_vk.cpp`):
   - Clean `libgfxstream_backend.dll` + `.pdb` build with `gfxstream_backend_setup_window_rotated` export, `CROSVM_FPS_LIMIT` / `CROSVM_VSYNC=0` pacing with 4% VSync headroom, and bounded swapchain waits.
2. **AEHD Memory Safety & ReBAR Shadow-VRAM (`AehdRebarTracker`)** (`common/base/heap_memory.{h,cpp}`, `host/common/external_object_manager.{h,cpp}`, `host/virtio_gpu_resource.cpp`, `host/vulkan/vk_memory_allocation_helper.cpp`, `host/vulkan/vk_decoder_global_state.cpp`):
   - Page-aligned `VirtualAlloc` `HeapMemory` pinned for AEHD NPT lifetime (fixes Windows `0x1CC` kernel deadlock) and `MAP_CACHE_CACHED` WB guest mapping (228×–379× faster guest CPU copies).
   - Discrete-GPU ReBAR Shadow-VRAM with 4-thread parallel `AEHD_GET_DIRTY_LOG` sync, `on_slot_unmapped` dirty-page flush, and `ensureBufferHostAllocMatch()` for spec-valid `HOST_ALLOCATION_BIT_EXT` matching (eliminating discrete-GPU PCIe bandwidth cliff while staying bypassed on integrated UMA GPUs).
3. **Hybrid ASTC Decompression & Exact RGB565 BC3 Encoding** (`host/vulkan/emulated_textures/*`):
   - `extractBits` bounds fix, edge-block clamping, per-mip dirty tracking + `GENERAL`-layout flush, persistent `VkPipelineCache`, dedicated-allocation spec cleanup, lossless `RGBA8` for cubemaps & `<= 512` linear masks, `BC3` (4× VRAM savings) for 2D sRGB & `>= 1024` linear streaming textures (`GFXSTREAM_ASTC_UNORM_BC3=0` opt-out), and exact minimum-MSE RGB565 `getColorIndexExact`.
4. **Game & Browser Stability / Performance** (`host/vulkan/vk_decoder_global_state.{h,cpp}`, `host/vulkan/vk_decoder.cpp`, `host/ring_stream.cpp`, `host/vulkan/cereal/common/*`):
   - Transparent NVIDIA `_NVDICT_` 2 MB pipeline cache dictionary stripping/reinsertion + per-device SPIR-V `VkShaderModule` deduplication + fallback disk PSO cache.
   - Surgical `stripOpSelectRelaxedPrecisionFromSpirv()` (NVIDIA `nvgpucomp64.dll` crash fix), `shaderFloat16` disable on Windows (UE5.6 TAA bloom/NaN fix), AMD `HOST_ALLOCATION_BIT_EXT` buffer bypass, `VK_KHR_external_semaphore_win32` + Win32 handle leak fix (Chrome native Vulkan 120 FPS), `VK_EXT_astc_decode_mode` marshaling, `ShaderTranslator.h` ABI alignment, and adaptive QPC `RingStream` spin (0% `iowrite16` VMEXIT storm).
