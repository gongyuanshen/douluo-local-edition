Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$packageRoot = (Resolve-Path -LiteralPath $PSScriptRoot).Path
$serverDirectory = Join-Path $packageRoot 'server'
$serverAssembly = Join-Path $serverDirectory 'LocalEdition.Server.dll'
$catalogDirectory = Join-Path $packageRoot 'vendor'
$contentDirectory = Join-Path $packageRoot 'content'
$defaultDataDirectory = Join-Path $packageRoot 'data'

function Assert-DeploymentDirectory([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Container)) { throw "Required directory not found: $Path" }
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Expected a real directory, not a link: $Path"
    }
}

function Confirm-DeploymentCore {
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or
        'AMD64' -notin @($env:PROCESSOR_ARCHITECTURE, $env:PROCESSOR_ARCHITEW6432)) {
        throw 'This deployment tool requires Windows x64.'
    }
    foreach ($path in @($packageRoot, $serverDirectory, $catalogDirectory, $contentDirectory)) {
        Assert-DeploymentDirectory $path
    }
    foreach ($path in @($serverAssembly, (Join-Path $serverDirectory 'LocalEdition.Server.runtimeconfig.json'),
        (Join-Path $serverDirectory 'LocalEdition.Server.deps.json'), (Join-Path $serverDirectory 'appsettings.json'),
        (Join-Path $serverDirectory 'wwwroot/admin.html'))) {
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required published file not found: $path" }
    }
    $command = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$command) { throw 'Install the Windows x64 ASP.NET Core Runtime 8 and put its dotnet.exe on PATH.' }
    $runtimes = & $command.Source --list-runtimes
    if ($LASTEXITCODE -ne 0) { throw "dotnet --list-runtimes failed with exit code $LASTEXITCODE." }
    foreach ($framework in @('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')) {
        if (!($runtimes -match ('^' + [regex]::Escape($framework) + ' 8\.0\.\d+ \['))) {
            throw "Required runtime $framework 8.0 is not available in $($command.Source)."
        }
    }
    return $command.Source
}

function Get-DeploymentAddress([string]$Address, [string]$Name) {
    $parsed = $null
    if (![Net.IPAddress]::TryParse($Address, [ref]$parsed) -or
        $parsed.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or $parsed.ToString() -cne $Address) {
        throw "$Name must be a canonical IPv4 address: $Address"
    }
    $bytes = $parsed.GetAddressBytes()
    if ($bytes[0] -notin @(10, 127) -and
        !($bytes[0] -eq 172 -and $bytes[1] -ge 16 -and $bytes[1] -le 31) -and
        !($bytes[0] -eq 192 -and $bytes[1] -eq 168)) {
        throw "$Name must be RFC1918 private IPv4 or loopback: $Address"
    }
    return $parsed
}

function Confirm-DeploymentAddresses([string]$ListenAddress, [string]$ClientAddress) {
    $listen = Get-DeploymentAddress $ListenAddress 'ListenAddress'
    $client = Get-DeploymentAddress $ClientAddress 'ClientAddress'
    $loopback = [Net.IPAddress]::IsLoopback($listen)
    if ($loopback -ne [Net.IPAddress]::IsLoopback($client)) {
        throw 'ListenAddress and ClientAddress must both be private, or both be loopback.'
    }
    if (!$loopback -and @(Get-NetIPAddress -AddressFamily IPv4 | Where-Object IPAddress -eq $ListenAddress).Count -ne 1) {
        throw "ListenAddress must be assigned to one local Windows interface: $ListenAddress"
    }
}

function Assert-PublicContentTree {
    # The content server serves files by path; a directory link could expose saves.
    $pending = [System.Collections.Generic.Stack[string]]::new()
    $pending.Push($contentDirectory)
    while ($pending.Count -gt 0) {
        foreach ($item in Get-ChildItem -LiteralPath ($pending.Pop()) -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Remove the link from the HTTP content directory: $($item.FullName)"
            }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
        }
    }
}

function Invoke-DeploymentCore([string]$Dotnet, [string[]]$CoreArguments, [string]$DataDirectory) {
    $overrides = @{
        ASPNETCORE_CONTENTROOT = $serverDirectory
        DOTNET_CONTENTROOT = $serverDirectory
        CatalogRoot = $catalogDirectory
        LocalSavePath = Join-Path $DataDirectory 'local-save.json'
    }
    $originals = @{}
    Push-Location -LiteralPath $serverDirectory
    try {
        foreach ($name in $overrides.Keys) {
            $originals[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $overrides[$name])
        }
        & $Dotnet $serverAssembly @CoreArguments
        if ($LASTEXITCODE -ne 0) { throw "LocalEdition.Server $($CoreArguments[0]) failed with exit code $LASTEXITCODE." }
    } finally {
        foreach ($name in $originals.Keys) { [Environment]::SetEnvironmentVariable($name, $originals[$name]) }
        Pop-Location
    }
}

function Get-DeploymentFullPath([string]$Path) {
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}
