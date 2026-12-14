<#
.SYNOPSIS
Runs the MemoryAgentBench long conversation measurement described in docs/summaries-plan.md.

.DESCRIPTION
This calls the Anthropic API and costs money. Take the prices from the pricing page on the day you run it, including
the tier for long prompts. The program stops starting new questions once the spend reaches -BudgetUsd, and skips what
-Out already has. The API key is read from -KeyFile into this process only. With -DryRun nothing leaves the machine.
#>
param(
    [Parameter(Mandatory)] [string] $Data,
    [Parameter(Mandatory)] [string] $Out,
    [string] $Variants = 'summary,none',
    [string] $Model = 'claude-haiku-5-5',
    [int] $MaxContextTokens = 48000,
    [Parameter(Mandatory)] [double] $InputPerMTok,
    [Parameter(Mandatory)] [double] $CacheReadPerMTok,
    [Parameter(Mandatory)] [double] $CacheWritePerMTok,
    [Parameter(Mandatory)] [double] $OutputPerMTok,
    [Parameter(Mandatory)] [long] $LongPromptFrom,
    [Parameter(Mandatory)] [double] $LongPriceFactor,
    [Parameter(Mandatory)] [double] $BudgetUsd,
    [switch] $DryRun,
    [string] $KeyFile = 'C:\kit-secrets\api-key.txt'
)

$ErrorActionPreference = 'Stop'
if (-not $DryRun) { $env:ANTHROPIC_API_KEY = (Get-Content $KeyFile -Raw).Trim() }

$project = Join-Path $PSScriptRoot '..\..\samples\MemoryBench\MemoryBench.csproj'
$inv = [Globalization.CultureInfo]::InvariantCulture
$dry = if ($DryRun) { @('--dry-run', 'yes') } else { @() }
dotnet run --project $project -c Release -- mab --data $Data --out $Out --variants $Variants `
    --model $Model --max-context $MaxContextTokens --budget $BudgetUsd.ToString($inv) `
    --input-per-mtok $InputPerMTok.ToString($inv) --cache-read-per-mtok $CacheReadPerMTok.ToString($inv) `
    --cache-write-per-mtok $CacheWritePerMTok.ToString($inv) --output-per-mtok $OutputPerMTok.ToString($inv) `
    --long-prompt-from $LongPromptFrom --long-price-factor $LongPriceFactor.ToString($inv) @dry
