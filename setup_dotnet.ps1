[CmdletBinding()]
param([switch]$Launch)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Test-BoqSdk([string]$Exe) {
    if (-not (Test-Path -LiteralPath $Exe -PathType Leaf)) { return $false }
    $installed = & $Exe --list-sdks
    return ($LASTEXITCODE -eq 0 -and [bool]($installed -match '^10\.0\.\d+ \['))
}

function Get-BoqDotnet {
    if (-not [Environment]::Is64BitOperatingSystem) { throw '64-bit Windows is required.' }
    $root = Join-Path $env:LOCALAPPDATA 'BOQBuilder\dotnet10'
    $programs = if ($env:ProgramW6432) { $env:ProgramW6432 } else { $env:ProgramFiles }
    $candidates = @(
        (Join-Path $programs 'dotnet\dotnet.exe')
        (Join-Path $root 'dotnet.exe')
        (Get-Command dotnet.exe -CommandType Application -All -ErrorAction SilentlyContinue | ForEach-Object { $_.Source })
    )
    foreach ($exe in $candidates) {
        if ($exe -and (Test-BoqSdk $exe)) { return $exe }
    }

    Write-Host 'Installing the .NET 10 SDK for this Windows account ...'
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $base = 'https://builds.dotnet.microsoft.com/dotnet'
    $metadata = Invoke-RestMethod -Uri "$base/release-metadata/10.0/releases.json"
    $version = $metadata.'latest-sdk'
    if ($version -notmatch '^10\.0\.\d+$') { throw 'Unexpected .NET SDK version.' }
    $url = "$base/Sdk/$version/dotnet-sdk-$version-win-x64.zip"
    $file = $metadata.releases.sdk.files | Where-Object { $_.url -eq $url } | Select-Object -First 1
    if (!$file -or $file.hash -notmatch '^[a-f0-9]{128}$') { throw 'Missing Microsoft SDK checksum.' }

    $stage = "$root-$([guid]::NewGuid())"
    $zip = "$stage.zip"
    try {
        New-Item -ItemType Directory -Path $stage -Force | Out-Null
        Write-Host "Downloading .NET SDK $version x64 from Microsoft ..."
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA512).Hash -ne $file.hash) {
            throw 'SDK checksum mismatch. Installation cancelled.'
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $stage)
        if (!(Test-BoqSdk "$stage\dotnet.exe")) { throw 'SDK validation failed.' }
        if (Test-Path -LiteralPath $root) {
            if (Test-BoqSdk "$root\dotnet.exe") { return "$root\dotnet.exe" }
            throw "Incomplete SDK at $root. Rename that folder and retry."
        }
        [IO.Directory]::Move($stage, $root)
        return "$root\dotnet.exe"
    } finally {
        Remove-Item -LiteralPath $zip -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $stage) {
            $resolved = (Resolve-Path -LiteralPath $stage).ProviderPath
            if ($resolved -eq $stage -and (Split-Path $resolved -Leaf) -match '^dotnet10-[a-f0-9-]{36}$') {
                Remove-Item -LiteralPath $resolved -Recurse -Force
            }
        }
    }
}

$dotnet = Get-BoqDotnet
if ($Launch) {
    $env:DOTNET_ROOT = $env:DOTNET_ROOT_X64 = Split-Path -Parent $dotnet
    & $dotnet run --project "$PSScriptRoot\Desktop\BOQBuilder.csproj" --configuration Release
    exit $LASTEXITCODE
}
return $dotnet
