<#
.SYNOPSIS
Checks that every bench task is fair, without calling any model: with the task's break and its hidden
tests the tests fail, and with the reference solution on top they pass.
#>
param([string[]] $Only)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Bench.psm1') -Force

$failures = 0
foreach ($task in Get-BenchTask -Only $Only) {
    $workspace = New-BenchWorkspace -Name $task.Name
    try {
        Copy-BenchOverlay -Task $task.FullName -Overlay 'break' -Workspace $workspace
        Copy-BenchOverlay -Task $task.FullName -Overlay 'check' -Workspace $workspace
        $brokenPasses = Test-BenchWorkspace -Workspace $workspace -Log (Join-Path $workspace 'broken.log')

        Copy-BenchOverlay -Task $task.FullName -Overlay 'solution' -Workspace $workspace
        $solvedPasses = Test-BenchWorkspace -Workspace $workspace -Log (Join-Path $workspace 'solved.log')

        if (-not $brokenPasses -and $solvedPasses) {
            Write-Output "$($task.Name): ok (fails as given, passes with the solution)"
            Remove-Item $workspace -Recurse -Force
        }
        else {
            $failures++
            Write-Output "$($task.Name): WRONG (tests pass as given: $brokenPasses, pass with the solution: $solvedPasses). Logs in $workspace"
        }
    }
    catch {
        $failures++
        Write-Output "$($task.Name): ERROR $_"
    }
}

exit $failures
