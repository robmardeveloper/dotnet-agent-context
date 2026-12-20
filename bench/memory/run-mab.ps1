<#
.SYNOPSIS
Runs the MemoryAgentBench long conversation measurement described in docs/summaries-plan.md.

.DESCRIPTION
This calls the Anthropic API and costs money. Take the prices from the pricing page on the day you run it, including
the tier for long prompts. The program stops starting new questions once the spend reaches -BudgetUsd, and skips what
-Out already has. The API key comes from ANTHROPIC_API_KEY, or from -KeyFile into this process only. With -DryRun nothing leaves the machine.
With -Provider openai the answers and the summaries go to OpenAI, with the key from OPENAI_API_KEY or -OpenAIKeyFile, and the judge stays
Claude Haiku 5.5. -LongOutputFactor is the output price factor of long prompts, when it differs from -LongPriceFactor.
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
    [double] $LongOutputFactor = 0,
    [ValidateSet('anthropic', 'openai')] [string] $Provider = 'anthropic',
    [string] $Endpoint = 'https://api.openai.com/v1',
    [string] $Contexts = '',
    [int] $PerContext = 60,
    [Parameter(Mandatory)] [double] $BudgetUsd,
    [switch] $DryRun,
    [string] $KeyFile = '',
    [string] $OpenAIKeyFile = ''
)

$ErrorActionPreference = 'Stop'
if (-not $DryRun) { if ($KeyFile) { $env:ANTHROPIC_API_KEY = (Get-Content $KeyFile -Raw).Trim() } elseif (-not $env:ANTHROPIC_API_KEY) { throw 'Set ANTHROPIC_API_KEY or pass -KeyFile' } }
if ($Provider -eq 'openai') { if ($OpenAIKeyFile) { $env:OPENAI_API_KEY = (Get-Content $OpenAIKeyFile -Raw).Trim() } elseif (-not $env:OPENAI_API_KEY) { throw 'Set OPENAI_API_KEY or pass -OpenAIKeyFile' } }

$project = Join-Path $PSScriptRoot '..\..\samples\MemoryBench\MemoryBench.csproj'
$inv = [Globalization.CultureInfo]::InvariantCulture
$dry = if ($DryRun) { @('--dry-run', 'yes') } else { @() }
$longOutput = if ($LongOutputFactor -gt 0) { @('--long-output-factor', $LongOutputFactor.ToString($inv)) } else { @() }
$only = if ($Contexts) { @('--contexts', $Contexts) } else { @() }
dotnet run --project $project -c Release -- mab --data $Data --out $Out --variants $Variants --provider $Provider --endpoint $Endpoint `
    --model $Model --max-context $MaxContextTokens --budget $BudgetUsd.ToString($inv) `
    --input-per-mtok $InputPerMTok.ToString($inv) --cache-read-per-mtok $CacheReadPerMTok.ToString($inv) `
    --cache-write-per-mtok $CacheWritePerMTok.ToString($inv) --output-per-mtok $OutputPerMTok.ToString($inv) `
    --long-prompt-from $LongPromptFrom --long-price-factor $LongPriceFactor.ToString($inv) @longOutput @only --per-context $PerContext @dry
