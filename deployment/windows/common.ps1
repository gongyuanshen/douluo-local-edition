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
    if ($bytes[0] -eq 0 -or
        ($bytes[0] -eq 127 -and $Address -cne '127.0.0.1') -or
        ($bytes[0] -eq 169 -and $bytes[1] -eq 254) -or
        $bytes[0] -ge 224) {
        throw "$Name must be a valid unicast IPv4 address (public, private, or 127.0.0.1): $Address"
    }
    return $parsed
}

function Confirm-DeploymentAddresses([string]$ListenAddress, [string]$ClientAddress) {
    $null = Get-DeploymentAddress $ListenAddress 'ListenAddress'
    $null = Get-DeploymentAddress $ClientAddress 'ClientAddress'
    $loopback = $ListenAddress -ceq '127.0.0.1'
    if ($loopback -ne ($ClientAddress -ceq '127.0.0.1')) {
        throw 'ListenAddress and ClientAddress must both be non-loopback unicast IPv4, or both be 127.0.0.1.'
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

function Resolve-DeploymentApkPath([string]$ApkPath, [string]$BaseRoot = $packageRoot) {
    if ([string]::IsNullOrWhiteSpace($ApkPath)) {
        throw 'ApkPath must be a non-empty file path.'
    }
    $candidate = if ([IO.Path]::IsPathRooted($ApkPath)) { $ApkPath } else { Join-Path $BaseRoot $ApkPath }
    $resolved = Get-DeploymentFullPath $candidate
    if (!(Test-Path -LiteralPath $resolved -PathType Leaf)) {
        throw "Configured APK file not found: $resolved"
    }
    $item = Get-Item -LiteralPath $resolved -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Expected a real APK file, not a link: $resolved"
    }
    return $item.FullName
}

function Resolve-DotnetSdkExecutable([string]$DotnetExe = '') {
    if (![string]::IsNullOrWhiteSpace($DotnetExe)) {
        $resolved = Get-DeploymentFullPath $DotnetExe
        if (!(Test-Path -LiteralPath $resolved -PathType Leaf)) { throw "dotnet executable not found: $resolved" }
        return $resolved
    }
    $command = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$command) { throw 'Install .NET SDK 8.0.425 and put dotnet.exe on PATH, or pass -DotnetExe.' }
    return $command.Source
}

function Get-ClientPackageTool([string]$DotnetExe = '') {
    $dotnet = Resolve-DotnetSdkExecutable $DotnetExe
    $sdks = & $dotnet --list-sdks
    if ($LASTEXITCODE -ne 0 -or !($sdks -match '^8\.0\.')) {
        throw ".NET 8.0 SDK is required to build ClientPackageTool ($dotnet)."
    }
    $project = Join-Path $packageRoot 'ClientPackageTool/ClientPackageTool.csproj'
    if (!(Test-Path -LiteralPath $project -PathType Leaf)) {
        throw "ClientPackageTool project not found: $project"
    }
    $outDir = Join-Path $packageRoot '.tools-bin/ClientPackageTool'
    $dll = Join-Path $outDir 'ClientPackageTool.dll'
    $source = Join-Path $packageRoot 'ClientPackageTool/Program.cs'
    $needsBuild = !(Test-Path -LiteralPath $dll -PathType Leaf)
    if (!$needsBuild) {
        $dllTime = (Get-Item -LiteralPath $dll).LastWriteTimeUtc
        if ((Get-Item -LiteralPath $source).LastWriteTimeUtc -gt $dllTime -or
            (Get-Item -LiteralPath $project).LastWriteTimeUtc -gt $dllTime) {
            $needsBuild = $true
        }
    }
    if ($needsBuild) {
        New-Item -ItemType Directory -Force -Path $outDir | Out-Null
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $buildOut = & $dotnet build $project -c Release -o $outDir 2>&1
            $buildExit = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $prevEap
        }
        if ($buildExit -ne 0) {
            throw ("Failed to build ClientPackageTool:`n" + ($buildOut -join "`n"))
        }
    }
    return [pscustomobject]@{ dotnet = $dotnet; dll = $dll }
}

function Resolve-JavaTool([string]$ToolName, [string]$JavaHome = '') {
    $candidates = [Collections.Generic.List[string]]::new()
    if (![string]::IsNullOrWhiteSpace($JavaHome)) {
        $candidates.Add((Join-Path (Get-DeploymentFullPath $JavaHome) "bin\$ToolName"))
    } else {
        $envJava = [Environment]::GetEnvironmentVariable('JAVA_HOME')
        if (![string]::IsNullOrWhiteSpace($envJava)) {
            $candidates.Add((Join-Path $envJava "bin\$ToolName"))
        }
        $cmd = Get-Command $ToolName -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($cmd) { $candidates.Add($cmd.Source) }
    }
    foreach ($p in $candidates) {
        if (Test-Path -LiteralPath $p -PathType Leaf) { return (Get-Item -LiteralPath $p).FullName }
    }
    throw "Required JDK tool '$ToolName' was not found. Set JAVA_HOME or pass -JavaHome."
}

function Resolve-AndroidBuildToolsDir([string]$AndroidBuildTools = '') {
    $dir = $AndroidBuildTools
    if ([string]::IsNullOrWhiteSpace($dir)) {
        $dir = [Environment]::GetEnvironmentVariable('ANDROID_BUILD_TOOLS')
    }
    if ([string]::IsNullOrWhiteSpace($dir)) {
        foreach ($envName in @('ANDROID_HOME', 'ANDROID_SDK_ROOT')) {
            $sdk = [Environment]::GetEnvironmentVariable($envName)
            if (![string]::IsNullOrWhiteSpace($sdk)) {
                $btRoot = Join-Path $sdk 'build-tools'
                if (Test-Path -LiteralPath $btRoot -PathType Container) {
                    $latest = Get-ChildItem -LiteralPath $btRoot -Directory | Sort-Object Name -Descending | Select-Object -First 1
                    if ($latest) { $dir = $latest.FullName; break }
                }
            }
        }
    }
    if ([string]::IsNullOrWhiteSpace($dir)) {
        throw 'Android SDK build-tools directory was not found. Pass -AndroidBuildTools or set ANDROID_BUILD_TOOLS.'
    }
    $full = Get-DeploymentFullPath $dir
    foreach ($req in @('zipalign.exe', 'aapt2.exe', 'lib/apksigner.jar')) {
        if (!(Test-Path -LiteralPath (Join-Path $full $req) -PathType Leaf)) {
            throw "Android SDK build-tools is missing '$req' under: $full"
        }
    }
    return $full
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
