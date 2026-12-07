<#
.SYNOPSIS
    Applies all local patches under src/patches/ onto the upstream submodules under repos/.
.PARAMETER CheckOnly
    Run `git apply --check` without modifying submodule working trees.
#>
param(
    [switch]$CheckOnly
)
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$targets = @(
    @{ Name = "crosvm";    Repo = "repos\crosvm";    Patch = "src\patches\crosvm\crosvm-aehd-win.patch" },
    @{ Name = "gfxstream"; Repo = "repos\gfxstream"; Patch = "src\patches\gfxstream\gfxstream-win.patch" },
    @{ Name = "angle";     Repo = "repos\angle";     Patch = "src\patches\angle\angle-android17-win.patch" }
)

foreach ($t in $targets) {
    $repoDir = Join-Path $repoRoot $t.Repo
    $patchFile = Join-Path $repoRoot $t.Patch
    if (-not (Test-Path (Join-Path $repoDir ".git"))) {
        throw "Submodule '$($t.Name)' is not initialized at $repoDir. Run: git submodule update --init"
    }
    if (-not (Test-Path $patchFile)) {
        throw "Patch file not found: $patchFile"
    }
    Write-Host "=== [$($t.Name)] $(if ($CheckOnly) { 'Checking' } else { 'Applying' }) $($t.Patch) ==="
    if ($CheckOnly) {
        git -C $repoDir apply --check $patchFile
    } else {
        git -C $repoDir apply $patchFile
    }
    if ($LASTEXITCODE -ne 0) {
        throw "git apply failed for $($t.Name)"
    }
    Write-Host "[$($t.Name)] OK"
}
Write-Host "All patches $(if ($CheckOnly) { 'verified' } else { 'applied' }) cleanly."
