# Creates separate copies of addons, so a second Workbench can work on them beside the originals.
# Git addons become a worktree on their own branch; addons without git are copied. Originals are never changed.
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9][a-z0-9-]{0,31}$')][string]$Topic,
    # The addon to edit, followed by any test project that depends on it.
    [Parameter(Mandatory)][string[]]$Addon,
    [string]$Workspaces = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'My Games\ArmaReforgerWorkbench\workspaces'),
    # Continue although uncommitted changes will be missing from the copy.
    [switch]$IgnoreUncommitted
)
$ErrorActionPreference = 'Stop'
$folder = Join-Path $Workspaces $Topic
$plan = foreach ($path in $Addon) {
    $source = (Resolve-Path -LiteralPath $path).Path.TrimEnd('\')
    if (-not (Test-Path -LiteralPath (Join-Path $source 'addon.gproj')) -and -not (Get-ChildItem -LiteralPath $source -Filter *.gproj)) { throw "No .gproj in $source" }
    $target = Join-Path $folder (Split-Path $source -Leaf)
    if (Test-Path -LiteralPath $target) { throw "Already exists: $target" }
    $git = Test-Path -LiteralPath (Join-Path $source '.git')
    if ($git) {
        # Workbench rewrites this database by itself; it is not authored work.
        $changes = @(git -C $source status --porcelain | Where-Object { $_ -notmatch 'resourceDatabase\.rdb$' })
        if ($LASTEXITCODE) { throw "git status failed in $source" }
        if ($changes.Count -and -not $IgnoreUncommitted) {
            throw "$source has $($changes.Count) uncommitted changes that a copy would not contain. Commit them first, or pass -IgnoreUncommitted."
        }
        git -C $source show-ref --verify --quiet "refs/heads/workspace/$Topic"
        if ($LASTEXITCODE -eq 0) { throw "Branch workspace/$Topic already exists in $source" }
    }
    [pscustomobject]@{ Source = $source; Target = $target; Git = $git; Left = if ($git) { $changes.Count } else { 0 } }
}
New-Item -ItemType Directory -Force -Path $folder | Out-Null
foreach ($item in $plan) {
    if ($item.Git) {
        git -C $item.Source worktree add --quiet -b "workspace/$Topic" $item.Target
        if ($LASTEXITCODE) { throw "git worktree failed for $($item.Source)" }
    }
    else { Copy-Item -LiteralPath $item.Source -Destination $item.Target -Recurse }
    [pscustomobject]@{
        addon = $item.Target
        project = (Get-ChildItem -LiteralPath $item.Target -Filter *.gproj | Select-Object -First 1).FullName
        branch = if ($item.Git) { "workspace/$Topic" } else { 'none: plain copy, bring changes back by hand' }
        uncommittedNotIncluded = $item.Left
    } | ConvertTo-Json -Compress
}
