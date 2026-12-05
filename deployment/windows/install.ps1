[CmdletBinding()]
param(
    [string]$SourceRoot = '',
    [Alias('ContentDirectory')][string]$InputContentDirectory = '',
    [Parameter(Mandatory)][string]$InstallDirectory,
    [Parameter(Mandatory)][string]$ListenAddress,
    [Parameter(Mandatory)][string]$ClientAddress
)
. (Join-Path $PSScriptRoot 'common.ps1')

function Confirm-Inputs($root, $entries, [switch]$RejectExtra) {
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($root)
    $files = [Collections.Generic.List[string]]::new()
    while ($pending.Count) {
        foreach ($item in Get-ChildItem -LiteralPath ($pending.Pop()) -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Input contains a symbolic link or junction: $($item.FullName)"
            }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
            else { $files.Add($item.FullName) }
        }
    }
    $expected = @{}
    $errors = [Collections.Generic.List[string]]::new()
    foreach ($entry in $entries) {
        $relative = [string]$entry.path
        if ($relative -notmatch '^[a-zA-Z0-9_./-]+$' -or $relative -match '(^|/)\.\.?(/|$)|^/|/$' -or $relative.Contains('//') -or $expected.ContainsKey($relative)) {
            throw "Invalid or duplicate manifest path: $relative"
        }
        $expected.Add($relative, $true)
        $path = Join-Path $root $relative
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
            $errors.Add("Missing: $relative")
        } elseif ((Get-Item -LiteralPath $path).Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.sha256) {
            $errors.Add("Wrong version or checksum: $relative")
        }
    }
    if ($RejectExtra) {
        foreach ($file in $files) {
            $relative = $file.Substring($root.Length + 1).Replace('\','/')
            if (!$expected.ContainsKey($relative)) { $errors.Add("Unexpected vendor input: $relative") }
        }
    }
    if ($errors.Count) { throw "Input verification failed ($root):`n$($errors -join "`n")" }
}

Confirm-DeploymentAddresses $ListenAddress $ClientAddress
if ([string]::IsNullOrWhiteSpace($SourceRoot)) {
    $autoRoot = Get-DeploymentFullPath (Join-Path $PSScriptRoot '../..')
    if (Test-Path -LiteralPath (Join-Path $autoRoot 'src/LocalEdition.Server/LocalEdition.Server.csproj') -PathType Leaf) {
        $SourceRoot = $autoRoot
    } else {
        throw 'SourceRoot was not specified and ../../src/LocalEdition.Server/LocalEdition.Server.csproj was not found. Pass -SourceRoot.'
    }
}
$source = Get-Item -LiteralPath $SourceRoot -ErrorAction Stop
if ([string]::IsNullOrWhiteSpace($InputContentDirectory)) {
    $autoContent = Join-Path $source.FullName 'content'
    if (Test-Path -LiteralPath $autoContent -PathType Container) {
        $InputContentDirectory = $autoContent
    } else {
        throw "ContentDirectory was not specified and $autoContent was not found. Pass -ContentDirectory."
    }
}
$vendorInput = Get-Item -LiteralPath (Join-Path $source.FullName 'vendor') -ErrorAction Stop
$contentInput = Get-Item -LiteralPath $InputContentDirectory -ErrorAction Stop
foreach ($item in @($source, $vendorInput, $contentInput)) {
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a real input directory, not a link: $($item.FullName)"
    }
}
$project = Join-Path $source.FullName 'src/LocalEdition.Server/LocalEdition.Server.csproj'
if (!(Test-Path -LiteralPath $project -PathType Leaf)) { throw "Server source project is missing: $project" }
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'inputs.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.schema -ne 1 -or !$manifest.vendor.Count -or !$manifest.content.Count) { throw 'Invalid deployment inputs manifest.' }
Confirm-Inputs $vendorInput.FullName $manifest.vendor -RejectExtra
Confirm-Inputs $contentInput.FullName $manifest.content

$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallDirectory)
if (Test-Path -LiteralPath $destination) { throw "Installation target already exists: $destination" }
$parent = Get-Item -LiteralPath (Split-Path -Parent $destination)
if (!$parent.PSIsContainer -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Installation parent must be a real directory.' }
$stage = Join-Path $parent.FullName ('.douluo-install-' + [guid]::NewGuid().ToString('N'))
if ((Split-Path -Parent $stage) -ne $parent.FullName -or (Split-Path -Parent $destination) -ne $parent.FullName) { throw 'Invalid staging or installation path.' }
$publishPath = Join-Path $stage 'server'
New-Item -ItemType Directory -Path $publishPath | Out-Null

Push-Location -LiteralPath $source.FullName
try {
    $sdk = & dotnet --version
    if ($LASTEXITCODE -ne 0 -or $sdk -cne '8.0.425') { throw 'This source revision requires .NET SDK 8.0.425.' }
    & dotnet publish $project -c Release -p:RestoreLockedMode=true -o $publishPath
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE); provisional files: $stage" }
} finally {
    Pop-Location
}

foreach ($kind in @('vendor', 'content')) {
    $inputRoot = if ($kind -eq 'vendor') { $vendorInput.FullName } else { $contentInput.FullName }
    foreach ($entry in $manifest.$kind) {
        $output = Join-Path (Join-Path $stage $kind) $entry.path
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $output) | Out-Null
        Copy-Item -LiteralPath (Join-Path $inputRoot $entry.path) -Destination $output
    }
}
foreach ($name in @('common.ps1', 'start.ps1', 'init.ps1', 'backup.ps1', 'restore.ps1', 'init-keys.ps1', 'retarget-apk.ps1', 'retarget_apk.py')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $stage
}
$clientToolStage = Join-Path $stage 'ClientPackageTool'
New-Item -ItemType Directory -Force -Path $clientToolStage | Out-Null
foreach ($name in @('ClientPackageTool.csproj', 'Directory.Build.props', 'Program.cs')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "ClientPackageTool/$name") -Destination $clientToolStage
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'appsettings.example.json') -Destination (Join-Path $publishPath 'appsettings.json') -Force
$bundledTemplateApk = Join-Path $source.FullName 'client/douluo-client-template.apk'
if (Test-Path -LiteralPath $bundledTemplateApk -PathType Leaf) {
    $templateItem = Get-Item -LiteralPath $bundledTemplateApk -Force
    if ($templateItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Expected a real template APK file, not a link: $bundledTemplateApk"
    }
    $clientStage = Join-Path $stage 'client'
    New-Item -ItemType Directory -Force -Path $clientStage | Out-Null
    Copy-Item -LiteralPath $bundledTemplateApk -Destination (Join-Path $clientStage 'douluo-client-template.apk') -Force
}
[IO.File]::WriteAllText(
    (Join-Path $stage 'deployment.json'),
    ([ordered]@{listenAddress=$ListenAddress; clientAddress=$ClientAddress} | ConvertTo-Json) + "`n",
    [Text.UTF8Encoding]::new($false))

[IO.Directory]::Move($stage, $destination)
Write-Output "Installed server files: $destination"
Write-Output 'No save was created or changed. Run init.ps1 for a fresh server or restore.ps1 for an existing server.'
