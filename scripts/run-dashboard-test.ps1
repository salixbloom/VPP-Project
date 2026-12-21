$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/AppHost'
$scenario = Join-Path $repo 'scenarios/dashboard-test-1k.json'
$dispatch = Join-Path $repo 'scenarios/dashboard-test-dispatch.json'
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
