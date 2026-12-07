# Upstream Patch Sets (`src/patches/`)

Clean, binary-exact unified Git patches applied on top of the pinned upstream submodules in [`../../repos/`](../../repos/).

| Folder | Target Submodule | Base Commit | Patch File |
|---|---|---|---|
| [`crosvm/`](./crosvm/) | `repos/crosvm` | `9596d8cb` | [`crosvm-aehd-win.patch`](./crosvm/crosvm-aehd-win.patch) |
| [`gfxstream/`](./gfxstream/) | `repos/gfxstream` | `4171f6a5` | [`gfxstream-win.patch`](./gfxstream/gfxstream-win.patch) |
| [`angle/`](./angle/) | `repos/angle` | `86233b35` | [`angle-android17-win.patch`](./angle/angle-android17-win.patch) |

## Usage

```powershell
# Verify all patches apply cleanly without modifying submodules
.\src\scripts\apply-patches.ps1 -CheckOnly

# Apply all patches onto repos/{crosvm,gfxstream,angle}
.\src\scripts\apply-patches.ps1
```
