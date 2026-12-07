# Android 17 ANGLE Patch (`src/patches/angle/`)

- **Target submodule**: `repos/angle` (`https://android.googlesource.com/platform/external/angle`)
- **Pinned base commit**: `86233b35a0b7839147f65550c5f532bf3472b3e3` (`android17-qpr2-release`)
- **Patch file**: [`angle-android17-win.patch`](./angle-android17-win.patch) (2 modified files, `+10 / -4` lines)

## Key Changes Included

1. **`src/compiler/translator/tree_util/FindPreciseNodes.cpp`**:
   - Applies upstream `angleproject:586028676` (`!var->getType().isInterfaceBlock()`) plus a defensive null check (`if (!binary) return nullptr;`) in `AccessChain::build()`, fixing a post-splash `SIGSEGV` (`fault addr 0xf0`) when compiling UE5.6 GLSL ES 3.2 shaders with `precise` qualifiers.
2. **`src/libANGLE/renderer/vulkan/vk_renderer.cpp`**:
   - Enables `allowPipelineStatisticsForPrimitivesGeneratedQuery` for `IsAndroid() && isNvidia` so Android 17 ANGLE exposes full **OpenGL ES 3.2** (including `GL_EXT_geometry_shader` and `GL_EXT_tessellation_shader`) on Cuttlefish's `libvulkan_enc.so`.
