. (Join-Path $PSScriptRoot 'common.ps1')
if (Test-Path -LiteralPath $defaultDataDirectory) {
    throw 'data/ already exists. Use the existing save set; do not run init.ps1.'
}
$dotnet = Confirm-DeploymentCore

$primary = Join-Path $defaultDataDirectory 'local-save.json'
Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @('--initialize-store') -DataDirectory $defaultDataDirectory

# 72 fresh-save effective activations in verified D-02 dependency order.
# Legacy-account backfill no-ops (--migrate-soul-core, --migrate-beast-experience-offer) are omitted
# because an empty 0-account save has no legacy roles to backfill and new roles initialize with current rules.
#
# Phase 1: (a) --migrate-world-publication first; (b) 2-arg --migrate-friend-energy (no SHA-256)
# before chat, all 13 guild switches, horse-racing-phase2, fun-answer, and forbidden-daily.
Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @('--migrate-world-publication', $primary, (Get-FileHash -LiteralPath $primary).Hash) -DataDirectory $defaultDataDirectory
Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @('--migrate-friend-energy', $primary) -DataDirectory $defaultDataDirectory

# Phase 2a: All single-zone 3-arg activations that must run BEFORE --migrate-temporary-vip.
# (c) --activate-dragon-legend-titles strictly precedes --activate-group-dup-titles;
# --activate-dragon-legend-team-p2b precedes --activate-dragon-legend-bot-fill.
foreach ($flag in @(
    '--migrate-titles', '--migrate-title-sources', '--migrate-mine', '--activate-arena-ruler', '--activate-god-king',
    '--activate-chat', '--activate-user-barrage',
    '--activate-guild', '--activate-guild-autodissolve', '--activate-guild-economy', '--activate-guild-research',
    '--activate-guild-dungeon', '--activate-guild-timed-shop', '--activate-guild-dungeon-chapter-rewards',
    '--activate-guild-dungeon-treasure', '--activate-guild-dungeon-reset', '--activate-guild-boss',
    '--activate-guild-boss-rewards', '--activate-guild-war', '--activate-world-boss-guild',
    '--activate-forbidden-daily', '--migrate-signin-advanced', '--migrate-premium-roulette', '--migrate-weekend-roulette',
    '--migrate-seven-day-rebate', '--migrate-field-fight', '--migrate-wonderland-checkpoints',
    '--migrate-level-gift-exchange', '--migrate-daily-dungeon', '--migrate-peak-road',
    '--migrate-sausage-feast', '--migrate-festival-exchange',
    '--migrate-night-market', '--migrate-night-market-buffs', '--migrate-night-market-vouchers',
    '--migrate-opening-fund', '--migrate-zero-purchase', '--migrate-source-mine',
    '--activate-group-dup', '--activate-group-dup-match', '--activate-group-dup-purchases', '--activate-group-dup-week-mail',
    '--activate-dragon-legend', '--activate-dragon-legend-purchases', '--activate-dragon-legend-shop',
    '--activate-dragon-legend-week-mail', '--activate-dragon-legend-titles', '--activate-group-dup-titles',
    '--activate-dragon-legend-team-p2b', '--activate-dragon-legend-bot-fill',
    '--migrate-horse-racing', '--migrate-horse-racing-phase2', '--migrate-fun-answer',
    '--activate-soul-bone-pvp', '--activate-sea-trial')) {
    Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @($flag, $primary, (Get-FileHash -LiteralPath $primary).Hash) -DataDirectory $defaultDataDirectory
}

# Phase 2b: Single-zone 4-arg backed-up activations before --migrate-temporary-vip.
$inputDirectory = Join-Path $defaultDataDirectory 'backups/activation-inputs'
[IO.Directory]::CreateDirectory($inputDirectory) | Out-Null
foreach ($flag in @('--activate-lucky-draw', '--activate-festival-send')) {
    $inputSave = Join-Path $inputDirectory ($flag.Substring(2) + '.json')
    [IO.File]::Copy($primary, $inputSave, $false)
    Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @($flag, $primary, $inputSave, (Get-FileHash -LiteralPath $inputSave).Hash) -DataDirectory $defaultDataDirectory
}

# Phase 3: (d) --migrate-temporary-vip after all non-clock-bound single-zone migrations,
# followed by post-TVIP single-zone switches, all strictly before --activate-cross-foundation.
foreach ($flag in @(
    '--migrate-temporary-vip', '--migrate-weekend-diamond-roulette', '--migrate-level-gift-diamond', '--retire-banxia-403393')) {
    Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @($flag, $primary, (Get-FileHash -LiteralPath $primary).Hash) -DataDirectory $defaultDataDirectory
}

# Phase 4a: Cross-zone foundation (bootstraps Zone 2 mirroring all single-zone activations) and cross 3-arg activations.
foreach ($flag in @(
    '--activate-cross-foundation', '--activate-dragon-treasure-rank', '--activate-cross-group-dup',
    '--activate-cross-dragon-legend', '--activate-cross-field-fight', '--activate-cross-dragon-bot-fill')) {
    Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @($flag, $primary, (Get-FileHash -LiteralPath $primary).Hash) -DataDirectory $defaultDataDirectory
}

# Phase 4b: Cross-zone 4-arg backed-up tournament activations.
foreach ($flag in @('--activate-champion-notice', '--activate-peak-arena', '--activate-cross-hegemony')) {
    $inputSave = Join-Path $inputDirectory ($flag.Substring(2) + '.json')
    [IO.File]::Copy($primary, $inputSave, $false)
    Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @($flag, $primary, $inputSave, (Get-FileHash -LiteralPath $inputSave).Hash) -DataDirectory $defaultDataDirectory
}
Write-Output "Created and activated a new two-zone save at $defaultDataDirectory."
