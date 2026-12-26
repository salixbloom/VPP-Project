# -Day runs 24 simulated hours at up to 60x instead of the 40-minute test. Summer and Winter start at 05:00,
# and WorstCase, the record hot day, at midnight.
param([ValidateSet('Summer', 'Winter', 'WorstCase')][string]$Day)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/AppHost'
$scenarioName = if ($Day -eq 'WorstCase') { 'worst-case' } elseif ($Day) { "dashboard-$($Day.ToLowerInvariant())-day-1k" } else { 'dashboard-test-1k' }
$scenario = Join-Path $repo "scenarios/$scenarioName.json"
$dispatchName = if ($Day) { 'dashboard-day-dispatch' } else { 'dashboard-test-dispatch' }
$dispatch = Join-Path $repo "scenarios/$dispatchName.json"
$appArgs = @(
    "--SIM_SCENARIO_PATH=$scenario"
    '--RULES_PROFILE=RtoBaaja2108'
    '--LIVE_CAPACITY_SETTLEMENT=true'
    '--CAPACITY_SHORTFALL_USD_PER_KW=0.01'
    '--CUSTOMER_SHARE_PERCENT=80'
)

# On the worst-case day the VPP plans its own calls, at the latest PJM capacity price.
$appArgs += if ($Day -eq 'WorstCase') {
    "--GRID_NOTICE_PATH=$(Join-Path $repo 'scenarios/worst-case-notice.json')"
    '--CAPACITY_PRICE_USD_PER_MW_DAY=325'
}
else {
    "--DISPATCH_SCHEDULE_PATH=$dispatch"
    '--CAPACITY_PRICE_USD_PER_MW_DAY=300'
}

dotnet run --project $project -- @appArgs
exit $LASTEXITCODE
