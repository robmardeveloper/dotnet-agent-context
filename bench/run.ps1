<#
.SYNOPSIS
Runs the bench: each task with each variant, a number of times, and writes one CSV row per run.

.DESCRIPTION
For each run: a fresh copy of CourtBookings, the task's break, the sample agent with the chosen variant,
then the task's hidden tests and the whole test suite. The row says whether the tests passed and what
the run used and cost.

This calls the Anthropic API and costs money. The prices are parameters on purpose: take them from the
pricing page on the day you run it. The script stops starting new runs once the spend reaches -BudgetUsd.
The API key comes from ANTHROPIC_API_KEY, or from -KeyFile into this process only.
#>
param(
    [string[]] $Tasks,
    [ValidateSet('none', 'truncate', 'context')] [string[]] $Variants = @('none', 'truncate', 'context'),
    [int] $Repetitions = 1,
    [string] $Model = 'claude-haiku-5-5',
    [int] $MaxContextTokens = 30000,
    [ValidateSet('on', 'off')] [string] $Thinking = 'on',
    [Parameter(Mandatory)] [double] $InputPerMTok,
    [Parameter(Mandatory)] [double] $CacheReadPerMTok,
    [Parameter(Mandatory)] [double] $CacheWritePerMTok,
    [Parameter(Mandatory)] [double] $OutputPerMTok,
    [Parameter(Mandatory)] [double] $BudgetUsd,
    [string] $KeyFile = '',
    [string] $Out
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell leaves $PSScriptRoot empty while it reads the parameters, so the default is set here.
if (-not $Out) {
    $resultsFolder = New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot 'results')
    $Out = Join-Path $resultsFolder ('results-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.csv')
}
Import-Module (Join-Path $PSScriptRoot 'Bench.psm1') -Force

if ($KeyFile) { $env:ANTHROPIC_API_KEY = (Get-Content $KeyFile -Raw).Trim() } elseif (-not $env:ANTHROPIC_API_KEY) { throw 'Set ANTHROPIC_API_KEY or pass -KeyFile' }

$repoRoot = Split-Path $PSScriptRoot -Parent
$agentProject = Join-Path $repoRoot 'samples\AgentConsole\AgentConsole.csproj'
$agentOutput = Join-Path ([IO.Path]::GetTempPath()) 'bench-agent'
$ErrorActionPreference = 'Continue'
dotnet build $agentProject -c Release -o $agentOutput | Out-Null
$ErrorActionPreference = 'Stop'
if ($LASTEXITCODE -ne 0) { throw 'Building the sample agent failed.' }
$agent = Join-Path $agentOutput 'AgentConsole.dll'

function Get-RunCost($r) {
    # InputTokens is the whole prompt: the cached reads and the cache writes are part of it.
    $uncached = $r.inputTokens - $r.cachedInputTokens - $r.cacheWriteTokens
    return ($uncached * $InputPerMTok + $r.cachedInputTokens * $CacheReadPerMTok +
        $r.cacheWriteTokens * $CacheWritePerMTok + $r.outputTokens * $OutputPerMTok) / 1e6
}

$spent = 0.0
$rows = @()
:runs foreach ($task in Get-BenchTask -Only $Tasks) {
    foreach ($variant in $Variants) {
        for ($i = 1; $i -le $Repetitions; $i++) {
            if ($spent -ge $BudgetUsd) {
                Write-Output "Budget reached ($([Math]::Round($spent, 2)) USD). No more runs."
                break runs
            }

            $workspace = New-BenchWorkspace -Name $task.Name
            Copy-BenchOverlay -Task $task.FullName -Overlay 'break' -Workspace $workspace
            $resultFile = Join-Path $workspace 'agent-result.json'
            $ErrorActionPreference = 'Continue'
            dotnet $agent --workspace $workspace --task (Join-Path $task.FullName 'task.md') `
                --variant $variant --model $Model --max-context $MaxContextTokens --thinking $Thinking --out $resultFile *> (Join-Path $workspace 'agent.log')
            $ErrorActionPreference = 'Stop'

            Copy-BenchOverlay -Task $task.FullName -Overlay 'check' -Workspace $workspace
            $passed = Test-BenchWorkspace -Workspace $workspace -Log (Join-Path $workspace 'check.log')

            $r = Get-Content $resultFile -Raw | ConvertFrom-Json
            $cost = Get-RunCost $r
            $spent += $cost
            $rows += [pscustomobject]@{
                Task = $task.Name; Variant = $variant; Repetition = $i; Passed = $passed
                Finished = $r.finished; Error = $r.error; ModelCalls = $r.modelCalls; ToolCalls = $r.toolCalls
                InputTokens = $r.inputTokens; CachedInputTokens = $r.cachedInputTokens
                CacheWriteTokens = $r.cacheWriteTokens; OutputTokens = $r.outputTokens
                LargestInput = $r.largestInput; Compressions = $r.compressions; Restores = $r.restores
                Searches = $r.searches; Truncations = $r.truncations
                TestRuns = $r.testRuns; RepeatedTestRuns = $r.repeatedTestRuns; RepeatedReads = $r.repeatedReads; Seconds = [Math]::Round($r.seconds, 1); CostUsd = [Math]::Round($cost, 4)
                Workspace = $workspace
            }
            $rows | Export-Csv $Out -NoTypeInformation -Encoding UTF8
            Write-Output "$($task.Name) $variant #$i passed=$passed cost=$([Math]::Round($cost, 4)) total=$([Math]::Round($spent, 2))"
        }
    }
}

Write-Output "Results in $Out"
