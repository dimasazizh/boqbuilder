[CmdletBinding()]
param(
    [string]$Python,
    [switch]$IncludeProjectData,
    [switch]$NoOCR,
    [string]$OcrBaseUrl = 'https://github.com/dimasazizh/boqbuilder/releases/download/ocr-win-x64',
    [ValidateSet('auto','nvidia','winml','amd','intel','cpu')]
    [string]$OcrDevice = 'auto'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Check every ancestor before moving or cleaning build output. Never follow junctions.
function Get-BuildPath([string]$Relative) {
    $path = $PSScriptRoot
    foreach ($part in $Relative.Split('\')) {
        if (!$part -or $part -in '.','..' -or $part -match '[:/]') { throw "Unsafe build path: $Relative" }
        $path = Join-Path $path $part
        if (Test-Path -LiteralPath $path) {
            $item = Get-Item -LiteralPath $path -Force
            if ($item.FullName -ne $path -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Unexpected build path or link: $path"
            }
        }
    }
    return $path
}

function Remove-BuildOutput([string]$Relative) {
    $path = Get-BuildPath $Relative
    if (!(Test-Path -LiteralPath $path)) { return }
    $links = Get-ChildItem -LiteralPath $path -Force -Recurse -Attributes ReparsePoint
    if ($links) { throw "Refusing to clean linked output under $path" }
    if (Get-ChildItem -LiteralPath $path -Force -Recurse -Directory -Filter BOQBuilderData |
            Where-Object { Get-ChildItem -LiteralPath $_.FullName -Force -Recurse -File | Select-Object -First 1 }) {
        throw "Keeping $path because it contains portable BOQBuilder data."
    }
    Remove-Item -LiteralPath $path -Recurse -Force
}

Push-Location -LiteralPath $PSScriptRoot
try {
    $previousPython = $env:BOQ_PYTHON
    try {
        if ($Python) { $env:BOQ_PYTHON = $Python }
        $setup = Join-Path $PSScriptRoot 'setup_env.cmd'
        if ($NoOCR) { & $setup --no-ocr } else { & $setup }
        if ($LASTEXITCODE -ne 0) { throw 'Environment setup failed.' }
    } finally {
        $env:BOQ_PYTHON = $previousPython
    }
    $dotnet = & (Join-Path $PSScriptRoot 'setup_dotnet.ps1')
    $venv = Join-Path $PSScriptRoot '.boq-env'
    $builder = Join-Path $venv 'Scripts\python.exe'
    & $builder -m pip install 'pyinstaller>=6.5,<7'
    if ($LASTEXITCODE -ne 0) { throw 'PyInstaller installation failed.' }

    $templates = Join-Path $PSScriptRoot 'templates'
    $run = "build\windows-$([guid]::NewGuid())"
    $stage = Get-BuildPath $run
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    $options = @(
        '--name', 'boq-engine', '--onedir', '--console',
        '--specpath', $stage, '--workpath', "$stage\work", '--distpath', "$stage\publish",
        '--add-data', "${templates}\*.columns;templates",
        '--exclude-module','paddle','--exclude-module','paddleocr',
        '--exclude-module','pandas','--exclude-module','torch'
    )
    if ($NoOCR) {
        $options += @('--exclude-module','ocr_worker','--exclude-module','winml_ocr','--exclude-module','onnxruntime')
    } else {
        $models = Join-Path $venv 'Lib\site-packages\rapidocr_onnxruntime\models'
        foreach ($kind in 'det','rec') {
            $weights = @(Get-ChildItem -LiteralPath $models -Filter "*$kind*.onnx" -File)
            if ($weights.Count -ne 1) { throw "Expected one $kind ONNX model." }
            $options += @('--add-data', "$($weights[0].FullName);ocr-models")
        }
        # Probing the native module during analysis initializes the provider bridge
        # outside the OCR worker. Stage the pinned wheel's inference subset directly.
        $ort = Join-Path $venv 'Lib\site-packages\onnxruntime'
        $options += @('--exclude-module','onnxruntime','--collect-all','winrt','--collect-all','winui3')
        foreach ($file in '__init__.py','LICENSE','ThirdPartyNotices.txt','Privacy.md') {
            $options += @('--add-data', "$ort\$file;onnxruntime")
        }
        $options += @('--add-data', "$ort\capi\*.py;onnxruntime/capi")
        foreach ($file in 'onnxruntime.dll','DirectML.dll','onnxruntime_pybind11_state.pyd') {
            $options += @('--add-binary', "$ort\capi\$file;onnxruntime/capi")
        }
    }
    if ($IncludeProjectData) {
        Write-Warning 'This build will contain private reference images and annotations. Keep it local.'
        # PyInstaller resolves relative data sources from the spec directory (build).
        $modelDir = Join-Path $PSScriptRoot 'outputs\model'
        foreach ($trade in 'Duct','Pipe') {
            foreach ($file in "$trade.json","$trade-layers.json") {
                $path = Join-Path $modelDir $file
                if (-not (Test-Path -LiteralPath $path)) { throw "Missing $path" }
                $options += @('--add-data', "${path};outputs/model")
            }
            $refs = @(Get-ChildItem -LiteralPath $modelDir -Filter "$trade-214-*.json" -File)
            if (!$refs.Count) { throw "Missing $trade reference sheets." }
            foreach ($ref in $refs) {
                $png = [IO.Path]::ChangeExtension($ref.FullName, '.png')
                if (-not (Test-Path -LiteralPath $png)) { throw "Missing $png" }
                $options += @('--add-data', "$($ref.FullName);outputs/model", '--add-data', "${png};outputs/model")
            }
        }
    }

    & $builder -m PyInstaller @options engine.py
    if ($LASTEXITCODE -ne 0) { throw 'PyInstaller failed.' }
    $dist = Get-BuildPath "$run\publish\boq-engine"
    $cv = Get-BuildPath "$run\publish\boq-engine\_internal\cv2"
    Get-ChildItem -LiteralPath $cv -File -Filter 'opencv_videoio_ffmpeg*.dll' | ForEach-Object {
        Remove-Item -LiteralPath $_.FullName -Force
    }
    $publishOptions = @()
    $ocrBytes = 0
    $ocrFiles = @()
    if (!$NoOCR) {
        if (![Uri]::IsWellFormedUriString($OcrBaseUrl,[UriKind]::Absolute) -or ([Uri]$OcrBaseUrl).Scheme -ne 'https') {
            throw 'OcrBaseUrl must be an HTTPS directory URL.'
        }
        $payload = Get-BuildPath "$run\ocr"
        [IO.Directory]::CreateDirectory($payload) | Out-Null
        $internal = Get-BuildPath "$run\publish\boq-engine\_internal"
        foreach ($dir in @(Get-ChildItem -LiteralPath $internal -Directory)) {
            if ($dir.Name -match '^(ocr-models|onnxruntime|winrt|winui3|wasdk|(winrt|winui3|wasdk).*\.dist-info)$') {
                $source = Get-BuildPath "$run\publish\boq-engine\_internal\$($dir.Name)"
                [IO.Directory]::Move($source,(Join-Path $payload $dir.Name))
            }
        }
        foreach ($name in 'ocr-models','onnxruntime','winrt','winui3') {
            if (!(Test-Path -LiteralPath "$payload\$name" -PathType Container)) { throw "Missing OCR dependency: $name" }
        }
        $ocrFiles = @(Get-ChildItem -LiteralPath $payload -Recurse -File -Force | Sort-Object FullName)
        $ocrBytes = ($ocrFiles | Measure-Object Length -Sum).Sum
        Add-Type -AssemblyName System.IO.Compression
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = Join-Path $stage 'ocr.zip'
        # Stable entry order and timestamps allow unchanged packages to be reused.
        $zip = [IO.Compression.ZipFile]::Open($archive,[IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($file in $ocrFiles) {
                $name = $file.FullName.Substring($payload.Length+1).Replace('\','/')
                $entry = $zip.CreateEntry($name,[IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
                $inputFile = [IO.File]::OpenRead($file.FullName)
                try {
                    $stream = $entry.Open()
                    try { $inputFile.CopyTo($stream) } finally { $stream.Dispose() }
                } finally { $inputFile.Dispose() }
            }
        } finally { $zip.Dispose() }
        $digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
        $asset = "boq-ocr-win-x64-$digest.zip"
        $manifest = Join-Path $stage 'ocr.json'
        @{
            Url = $OcrBaseUrl.TrimEnd('/') + '/' + $asset
            Sha256 = $digest
            Bytes = (Get-Item -LiteralPath $archive).Length
            InstalledBytes = $ocrBytes
        } | ConvertTo-Json | Set-Content -LiteralPath $manifest -Encoding UTF8
        $publishOptions += "-p:OcrManifestPath=$manifest"
    }
    & $dotnet publish Desktop/BOQBuilder.csproj -c Release -r win-x64 --self-contained true --artifacts-path "$stage\dotnet" -o $dist @publishOptions
    if ($LASTEXITCODE -ne 0) { throw 'Avalonia publish failed.' }
    Set-Content -LiteralPath (Join-Path $dist 'device.txt') -Value $OcrDevice -Encoding ascii
    $files = @(Get-ChildItem -LiteralPath $dist -Recurse -File -Force)
    $leakedOcr = $files | Where-Object { $_.Name -match '^(onnxruntime.*\.(dll|pyd)|DirectML\.dll|.*\.onnx)$' }
    if ($leakedOcr) { throw "Unexpected OCR files in the base app: $($leakedOcr.FullName -join ', ')" }
    $bytes = ($files | Measure-Object -Property Length -Sum).Sum
    Write-Host ('Distribution size {0:N2} MB ({1:N0} bytes)' -f ($bytes / 1000000), $bytes)
    Write-Host ('Optional OCR unpacked: {0:N0} bytes' -f $ocrBytes)
    $bytes += $ocrBytes
    Write-Host ('Fully installed: {0:N0} bytes' -f $bytes)
    if ($bytes -ge 1000000000) { throw 'Distribution exceeds the strict sub-1 GB limit. Do not distribute it.' }
    if ($bytes -ge 600000000) { Write-Warning 'Distribution is above the 600 MB target.' }
    $blocked = ($files + $ocrFiles) | Where-Object { $_.Name -match '(?i)\.pdf$|^(opencv_videoio_ffmpeg|libpaddle|paddle|cudart|cudnn|cublas|cufft|nvrtc|nvinfer|onnxruntime_providers_cuda).*\.(dll|pyd)$' }
    if ($blocked) { throw "Disallowed files in distribution: $($blocked.FullName -join ', ')" }
    foreach ($exe in 'boq-engine.exe','BOQBuilder.exe') {
        if (!(Test-Path -LiteralPath "$dist\$exe" -PathType Leaf)) { throw "Missing $exe" }
    }
    # Swap the complete folder so a public build cannot inherit private model files.
    $final = Get-BuildPath 'dist\BOQBuilder'
    [IO.Directory]::CreateDirectory((Split-Path $final -Parent)) | Out-Null
    if (!$NoOCR) {
        $packages = Get-BuildPath 'dist\packages'
        [IO.Directory]::CreateDirectory($packages) | Out-Null
        $package = Get-BuildPath "dist\packages\$asset"
        [IO.File]::Copy($archive,$package,$true)
        Write-Host "Publish $package to $OcrBaseUrl or install the ZIP offline."
    }
    $previous = Get-BuildPath "$run\previous"
    if (Test-Path -LiteralPath $final) {
        $portableData = Get-BuildPath 'dist\BOQBuilder\BOQBuilderData'
        if ((Test-Path -LiteralPath $portableData) -and
            (Get-ChildItem -LiteralPath $portableData -Recurse -Force -ErrorAction Stop |
                Where-Object { -not $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
                Select-Object -First 1)) {
            throw 'Portable data found. Move BOQBuilderData outside dist before replacing the app.'
        }
        if (!(Test-Path -LiteralPath "$final\BOQBuilder.exe") -and (Get-ChildItem -LiteralPath $final -Force)) {
            throw "Unrecognized output folder: $final"
        }
        [IO.Directory]::Move($final,$previous)
    }
    try {
        [IO.Directory]::Move($dist,$final)
    } catch {
        if (Test-Path -LiteralPath $previous) { [IO.Directory]::Move($previous,$final) }
        throw
    }
    # Also retire intermediates left by the previous Windows build layout.
    foreach ($relative in $run,'build\work\BOQBuilder','Desktop\bin','Desktop\obj') {
        try { Remove-BuildOutput $relative }
        catch { Write-Warning "Could not clean $relative. $_" }
    }
    $spec = Get-BuildPath 'build\BOQBuilder.spec'
    if (Test-Path -LiteralPath $spec -PathType Leaf) { Remove-Item -LiteralPath $spec -Force }
    foreach ($relative in 'build\work','build') {
        $folder = Get-BuildPath $relative
        if ([IO.Directory]::Exists($folder) -and !(Get-ChildItem -LiteralPath $folder -Force)) {
            [IO.Directory]::Delete($folder)
        }
    }
    Write-Host "Built $final\BOQBuilder.exe"
    Write-Host 'Keep the entire dist\BOQBuilder folder together.'
}
finally {
    Pop-Location
}
