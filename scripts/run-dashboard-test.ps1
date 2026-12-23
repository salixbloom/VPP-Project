# -Day runs 24 simulated hours from 05:00 at up to 60x instead of the 40-minute test.
param([ValidateSet('Summer', 'Winter')][string]$Day)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/AppHost'
$scenarioName = if ($Day) { "dashboard-$($Day.ToLowerInvariant())-day-1k" } else { 'dashboard-test-1k' }
$scenario = Join-Path $repo "scenarios/$scenarioName.json"
$dispatchName = if ($Day) { 'dashboard-day-dispatch' } else { 'dashboard-test-dispatch' }
$dispatch = Join-Path $repo "scenarios/$dispatchName.json"
$appArgs = @(
    "--SIM_SCENARIO_PATH=$scenario"
    "--DISPATCH_SCHEDULE_PATH=$dispatch"
    '--RULES_PROFILE=RtoBaaja2108'
    '--LIVE_CAPACITY_SETTLEMENT=true'
    '--CAPACITY_PRICE_USD_PER_MW_DAY=300'
    '--CAPACITY_SHORTFALL_USD_PER_KW=0.01'
    '--CUSTOMER_SHARE_PERCENT=80'
)

dotnet run --project $project -- @appArgs
exit $LASTEXITCODE
