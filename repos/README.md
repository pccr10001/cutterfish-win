# Upstream Submodules (`repos/`)

This folder tracks the four upstream open-source repositories as clean **Git Submodules**, pinned to the exact base commits against which our patches in [`../src/patches/`](../src/patches/) are maintained.

| Submodule | Upstream Repository | Pinned Commit | Modified? | Patch File |
|---|---|---|---|---|
| `crosvm/` | `https://github.com/google/crosvm.git` | `9596d8cb7e254e9b1925679a473fc914825bebbd` | Yes (28 modified + 3 new) | [`../src/patches/crosvm/crosvm-aehd-win.patch`](../src/patches/crosvm/crosvm-aehd-win.patch) |
| `gfxstream/` | `https://android.googlesource.com/platform/hardware/google/gfxstream` | `4171f6a554b3dadf76197fe3b7eeae1a7a9cb133` | Yes (36 modified + 1 new) | [`../src/patches/gfxstream/gfxstream-win.patch`](../src/patches/gfxstream/gfxstream-win.patch) |
| `angle/` | `https://android.googlesource.com/platform/external/angle` | `86233b35a0b7839147f65550c5f532bf3472b3e3` | Yes (2 modified) | [`../src/patches/angle/angle-android17-win.patch`](../src/patches/angle/angle-android17-win.patch) |
| `aehd/` | `https://github.com/google/android-emulator-hypervisor-driver.git` | `84d47bedf13301d7ed73a8e46ca2576a96f3c64e` | No (reference / audit only) | — |

## Workflow

1. Initialize or sync submodules:
   ```powershell
   git submodule update --init
   ```
2. Verify and apply all local patches cleanly:
   ```powershell
   .\src\scripts\apply-patches.ps1 -CheckOnly
   .\src\scripts\apply-patches.ps1
   ```
3. Reset submodules back to clean upstream state before switching commits or updating `.gitmodules`:
   ```powershell
   git submodule foreach --recursive "git reset --hard && git clean -fd"
   ```

> **Note**: Do not commit modified files directly inside `repos/*` unless you point `.gitmodules` to your own forked remotes. Keeping `repos/*` clean at upstream SHAs and storing changes in `src/patches/` ensures any user can clone and reproduce the build directly from upstream GitHub / AOSP URLs.
