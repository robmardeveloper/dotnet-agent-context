<#
.SYNOPSIS
Runs the LongMemEval measurement described in docs/memory-plan.md and docs/summaries-plan.md.

.DESCRIPTION
Builds samples/MemoryBench and runs it over the selected questions. This calls the Anthropic API and costs money.
The prices are parameters on purpose: take them from the pricing page on the day you run it. The program stops
starting new questions once the spend reaches -BudgetUsd, and skips what -Out already has, so a stopped run carries
on without paying twice. The API key comes from ANTHROPIC_API_KEY, or from -KeyFile into this process only.
#>
param(
    [Parameter(Mandatory)] [string] $Data,
    [string] $Ids = (Join-Path $PSScriptRoot 'questions.txt'),
    [Parameter(Mandatory)] [string] $Out,
    [string] $Variants = 'none,truncate,context,summary',
    [string] $Model = 'claude-haiku-5-5',
    [int] $MaxContextTokens = 20000,
    [Parameter(Mandatory)] [double] $InputPerMTok,
    [Parameter(Mandatory)] [double] $CacheReadPerMTok,
    [Parameter(Mandatory)] [double] $CacheWritePerMTok,
    [Parameter(Mandatory)] [double] $OutputPerMTok,
    # Prompts over this many tokens pay every price times LongPriceFactor (Claude Haiku 5.5: over 100,000, five times).
    [Parameter(Mandatory)] [long] $LongPromptFrom,
    [Parameter(Mandatory)] [double] $LongPriceFactor,
    [Parameter(Mandatory)] [double] $BudgetUsd,
    [string] $LearnFrom = '',
    [string] $KeyFile = ''
)

$ErrorActionPreference = 'Stop'
if ($KeyFile) { $env:ANTHROPIC_API_KEY = (Get-Content $KeyFile -Raw).Trim() } elseif (-not $env:ANTHROPIC_API_KEY) { throw 'Set ANTHROPIC_API_KEY or pass -KeyFile' }

$project = Join-Path $PSScriptRoot '..\..\samples\MemoryBench\MemoryBench.csproj'
$inv = [Globalization.CultureInfo]::InvariantCulture
$learn = if ($LearnFrom) { @('--learn-from', $LearnFrom) } else { @() }
dotnet run --project $project -c Release -- run --data $Data --ids $Ids --out $Out --variants $Variants `
    --model $Model --max-context $MaxContextTokens --budget $BudgetUsd.ToString($inv) `
    --input-per-mtok $InputPerMTok.ToString($inv) --cache-read-per-mtok $CacheReadPerMTok.ToString($inv) `
    --cache-write-per-mtok $CacheWritePerMTok.ToString($inv) --output-per-mtok $OutputPerMTok.ToString($inv) `
    --long-prompt-from $LongPromptFrom --long-price-factor $LongPriceFactor.ToString($inv) @learn
