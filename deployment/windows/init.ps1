. (Join-Path $PSScriptRoot 'common.ps1')
if (Test-Path -LiteralPath $defaultDataDirectory) {
    throw 'data/ already exists. Use the existing save set; do not run init.ps1.'
}
$dotnet = Confirm-DeploymentCore

$primary = Join-Path $defaultDataDirectory 'local-save.json'
Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @('--initialize-store') -DataDirectory $defaultDataDirectory
foreach ($flag in @('--migrate-world-publication', '--activate-group-dup', '--activate-dragon-legend', '--migrate-field-fight',
    '--activate-cross-foundation', '--activate-dragon-treasure-rank', '--activate-cross-group-dup', '--activate-cross-dragon-legend',
    '--activate-cross-field-fight', '--activate-cross-dragon-bot-fill')) {
    Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @($flag, $primary, (Get-FileHash -LiteralPath $primary).Hash) -DataDirectory $defaultDataDirectory
}

$inputDirectory = Join-Path $defaultDataDirectory 'backups/activation-inputs'
[IO.Directory]::CreateDirectory($inputDirectory) | Out-Null
foreach ($flag in @('--activate-champion-notice', '--activate-peak-arena', '--activate-cross-hegemony')) {
    $inputSave = Join-Path $inputDirectory ($flag.Substring(2) + '.json')
    [IO.File]::Copy($primary, $inputSave, $false)
    Invoke-DeploymentCore -Dotnet $dotnet -CoreArguments @($flag, $primary, $inputSave, (Get-FileHash -LiteralPath $inputSave).Hash) -DataDirectory $defaultDataDirectory
}
Write-Output "Created and activated a new two-zone save at $defaultDataDirectory."
