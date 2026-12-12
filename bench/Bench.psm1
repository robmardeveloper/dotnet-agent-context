# Shared steps of the bench scripts: make a fresh copy of CourtBookings, lay a task's files over it
# and run its tests.

$BenchRoot = $PSScriptRoot
$CourtBookings = Join-Path $BenchRoot 'CourtBookings'
$TasksRoot = Join-Path $BenchRoot 'tasks'

function Get-BenchTask {
    param([string[]] $Only)
    Get-ChildItem $TasksRoot -Directory |
        Where-Object { -not $Only -or $Only -contains $_.Name } |
        Sort-Object Name
}

# A clean copy of CourtBookings in a new temporary folder, without build output.
function New-BenchWorkspace {
    param([string] $Name)
    $path = Join-Path ([IO.Path]::GetTempPath()) ("bench-" + $Name + "-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    robocopy $CourtBookings $path /E /XD bin obj TestResults .vs /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying CourtBookings to $path failed (robocopy $LASTEXITCODE)." }
    $global:LASTEXITCODE = 0
    return $path
}

# Copies a task's overlay folder (break, solution or check) over the workspace, if the task has one.
function Copy-BenchOverlay {
    param([string] $Task, [string] $Overlay, [string] $Workspace)
    $source = Join-Path $Task $Overlay
    if (-not (Test-Path $source)) { return }
    robocopy $source $Workspace /E /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying $source failed (robocopy $LASTEXITCODE)." }
    $global:LASTEXITCODE = 0

    # robocopy keeps each file's original time. Mark the copies as changed now, or an incremental build
    # that already ran in this workspace would think they are older than its output and skip them.
    $now = Get-Date
    Get-ChildItem $source -Recurse -File | ForEach-Object {
        $copy = Join-Path $Workspace $_.FullName.Substring($source.Length).TrimStart('\')
        (Get-Item $copy).LastWriteTime = $now
    }
}

# Runs every test of the workspace. Returns $true when the build works and all tests pass.
function Test-BenchWorkspace {
    param([string] $Workspace, [string] $Log)
    # Windows PowerShell turns a native program's error output into errors: keep it as plain log text.
    $ErrorActionPreference = 'Continue'
    Push-Location $Workspace
    try {
        dotnet test *> $Log
        return $LASTEXITCODE -eq 0
    }
    finally {
        Pop-Location
    }
}

Export-ModuleMember -Function Get-BenchTask, New-BenchWorkspace, Copy-BenchOverlay, Test-BenchWorkspace -Variable BenchRoot, TasksRoot
