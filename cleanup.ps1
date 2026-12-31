# Preview with .\cleanup.ps1 -WhatIf. Close BOQBuilder before removing old environments.
[CmdletBinding(SupportsShouldProcess = $true)]
param([switch]$SkipPipCache)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $PSScriptRoot -Force).FullName
$targets = @()

function Assert-OrdinaryDirectory {
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to clean a file, symbolic link or junction: $Path"
    }
    if ($item.FullName -ne $Path) {
        throw "Unexpected resolved directory: $($item.FullName)"
    }
}

# Check the intermediate directory separately so build\ocr cannot redirect outside the project.
$build = Join-Path $root 'build'
if (Test-Path -LiteralPath $build) {
    Assert-OrdinaryDirectory $build
}

# Inspect each level before descending. Never follow links during preflight.
foreach ($relative in '.deps', '.build-venv', 'build\ocr') {
    $path = [IO.Path]::GetFullPath((Join-Path $root $relative))
    if (-not (Test-Path -LiteralPath $path)) {
        Write-Host "Already absent: $path"
        continue
    }
    Assert-OrdinaryDirectory $path
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($path))
    $bytes = 0L
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($entry in $directory.EnumerateFileSystemInfos()) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Refusing to traverse a link or junction: $($entry.FullName)"
            }
            if ($entry -is [IO.DirectoryInfo]) {
                $pending.Push($entry)
            } else {
                $bytes += $entry.Length
            }
        }
    }
    $targets += [pscustomobject]@{ Path = $path; Bytes = $bytes }
    Write-Host ('{0:N1} MB  {1}' -f ($bytes / 1000000), $path)
}

$removed = 0L
foreach ($target in $targets) {
    if ($PSCmdlet.ShouldProcess($target.Path, 'Permanently remove legacy environment and all contents')) {
        if ($target.Path -eq (Join-Path $build 'ocr')) {
            Assert-OrdinaryDirectory $build
        }
        Assert-OrdinaryDirectory $target.Path
        Remove-Item -LiteralPath $target.Path -Recurse -Force -Confirm:$false
        $removed += $target.Bytes
    }
}
Write-Host ('Removed {0:N1} MB of legacy files.' -f ($removed / 1000000))

if ($SkipPipCache) { return }

# pip's HTTP cache stores wheels under hashed names. Never select by substring
# or by the presence of a project's name in a dependency list.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$packages = @(
    'paddlepaddle==3.3.1', 'paddlepaddle-gpu==3.3.0', 'paddleocr==3.8.0', 'paddlex==3.8.0',
    'nvidia-cublas-cu12==12.6.4.1', 'nvidia-cuda-runtime-cu12==12.6.77',
    'nvidia-cudnn-cu12==9.5.1.17', 'nvidia-cufft-cu12==11.3.0.4',
    'nvidia-curand-cu12==10.3.7.77', 'nvidia-cusolver-cu12==11.7.1.2',
    'nvidia-cusparse-cu12==12.5.4.2', 'nvidia-nvjitlink-cu12==12.9.86'
)

function Read-PipPackageName {
    param([IO.FileInfo]$File)
    $stream = $null
    $archive = $null
    try {
        $stream = $File.OpenRead()
        $first = $stream.ReadByte()
        $stream.Position = 0
        if ($first -eq 80) {
            $stream.Dispose()
            $archive = [IO.Compression.ZipFile]::OpenRead($File.FullName)
            $entries = @($archive.Entries | Where-Object { $_.FullName -match '^[^/]+\.dist-info/METADATA$' })
            if ($entries.Count -ne 1) { return }
            $stream = $entries[0].Open()
        } elseif ($first -ne 77 -or $File.Extension -ne '.body') {
            return
        }
        # Read only the metadata header, even for very large GPU wheels.
        $buffer = New-Object byte[] 8192
        $n = 0
        while ($n -lt $buffer.Length) {
            $read = $stream.Read($buffer, $n, $buffer.Length - $n)
            if ($read -eq 0) { break }
            $n += $read
        }
        $header = ([Text.Encoding]::UTF8.GetString($buffer,0,$n) -split '\r?\n\r?\n',2)[0]
        if ($header -notmatch '^Metadata-Version: ') { return }
        if ($header -notmatch '(?m)^Version: (\S+)') { return }
        $version = $Matches[1]
        if ($header -match '(?m)^Name: ([a-zA-Z0-9_.-]+)\r?$') {
            $name = $Matches[1].ToLowerInvariant() -replace '[-_.]+','-'
            $pin = "$name==$version"
            if ($pin -in $packages) { return $pin }
        }
    } catch {
        Write-Verbose "Skipped unreadable cache entry $($File.FullName)"
    } finally {
        if ($null -ne $stream) { $stream.Dispose() }
        if ($null -ne $archive) { $archive.Dispose() }
    }
}

$cache = & python -B -m pip cache dir
if ($LASTEXITCODE -ne 0 -or -not $cache -or @($cache).Count -ne 1) {
    Write-Warning 'Cannot identify the active pip cache. Skipping it.'
    return
}
$cache = [IO.Path]::GetFullPath($cache.Trim())
if (-not (Test-Path -LiteralPath $cache)) { return }
Assert-OrdinaryDirectory $cache
$matched = 0L
$cleared = 0L
foreach ($kind in 'http-v2','wheels') {
    $base = Join-Path $cache $kind
    if (-not (Test-Path -LiteralPath $base)) { continue }
    Assert-OrdinaryDirectory $base
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($base))
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($file in $directory.EnumerateFileSystemInfos()) {
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            if ($file -is [IO.DirectoryInfo]) {
                $pending.Push($file)
                continue
            }
            if ($kind -eq 'http-v2' -and $file.Name -notmatch '^[0-9a-f]{56}\.body$') { continue }
            if ($kind -eq 'wheels' -and $file.Extension -ne '.whl') { continue }
            $package = Read-PipPackageName $file
            if (-not $package) { continue }
            $size = $file.Length
            $matched += $size
            $action = 'Remove pip download for {0} ({1:N2} MB)' -f $package, ($size / 1000000)
            if ($PSCmdlet.ShouldProcess($file.FullName,$action)) {
                $current = Get-Item -LiteralPath $file.FullName -Force
                if (($current.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    $current.Length -ne $size -or $current.LastWriteTimeUtc -ne $file.LastWriteTimeUtc) {
                    Write-Warning "Cache entry changed, skipping $($file.Name)"
                    continue
                }
                Remove-Item -LiteralPath $file.FullName -Force -Confirm:$false
                $cleared += $size
                if ($kind -eq 'http-v2') {
                    # Only the matching pip response header, never other cache keys.
                    $sidecar = $file.FullName.Substring(0,$file.FullName.Length - 5)
                    if (Test-Path -LiteralPath $sidecar -PathType Leaf) {
                        $info = Get-Item -LiteralPath $sidecar -Force
                        if (-not ($info.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                            Remove-Item -LiteralPath $sidecar -Force -Confirm:$false
                        }
                    }
                }
                Write-Host $action
            }
        }
    }
}
Write-Host ('pip cache: {0:N1} MB matched, {1:N1} MB removed.' -f ($matched / 1000000), ($cleared / 1000000))
