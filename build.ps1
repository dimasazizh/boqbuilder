[CmdletBinding()]
param(
    [string]$Python = 'python',
    [switch]$IncludeProjectData,
    [switch]$NoOCR
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Push-Location -LiteralPath $PSScriptRoot
try {
    $venv = Join-Path $PSScriptRoot '.build-venv'
    $builder = Join-Path $venv 'Scripts\python.exe'
    if (-not (Test-Path -LiteralPath $builder)) {
        & $Python -m venv $venv
        if ($LASTEXITCODE -ne 0) { throw 'Could not create the build environment. Use Python 3.12 with venv.' }
    }

    $options = @(
        '--name', 'BOQBuilder', '--onedir', '--windowed',
        '--specpath', 'build', '--workpath', 'build\work', '--distpath', 'dist',
        '--collect-all', 'pymupdf'
    )
    if ($IncludeProjectData) {
        Write-Warning 'This build will contain private training drawings, annotations and Revu template PDFs. Keep it local.'
        foreach ($trade in 'Duct','Pipe') {
            foreach ($file in "$trade.json","$trade-layers.json") {
                $path = Join-Path 'outputs\model' $file
                if (-not (Test-Path -LiteralPath $path)) { throw "Missing $path" }
                $options += @('--add-data', "${path};outputs/model")
            }
            $refs = @(Get-ChildItem -LiteralPath 'outputs\model' -Filter "$trade-214-*.json" -File)
            if (!$refs.Count) { throw "Missing $trade reference sheets." }
            foreach ($ref in $refs) {
                $png = [IO.Path]::ChangeExtension($ref.FullName, '.png')
                if (-not (Test-Path -LiteralPath $png)) { throw "Missing $png" }
                $options += @('--add-data', "$($ref.FullName);outputs/model", '--add-data', "${png};outputs/model")
            }
            $template = Get-ChildItem -LiteralPath 'samples\DWF' -File -Filter "*$trade*#219.pdf" | Select-Object -First 1
            if (!$template) { throw "Missing $trade #219 Revu template." }
            $options += @('--add-data', "$($template.FullName);samples/DWF")
        }
    }

    & $builder -m pip install -r requirements.txt 'pyinstaller>=6.5,<7'
    if ($LASTEXITCODE -ne 0) { throw 'Dependency installation failed.' }
    # Stage OCR separately so its native libraries never enter the viewer process.
    if (-not $NoOCR) {
        $ocr = Join-Path $PSScriptRoot 'build\ocr'
        $worker = Join-Path $ocr 'Scripts\python.exe'
        if (-not (Test-Path -LiteralPath $worker)) {
            & $Python -m venv $ocr
            if ($LASTEXITCODE -ne 0) { throw 'Could not create the PaddleOCR environment.' }
        }
        & $worker -m pip install -r requirements-ocr.txt
        if ($LASTEXITCODE -ne 0) { throw 'PaddleOCR installation failed. Use 64-bit Python 3.12.' }
        Copy-Item -LiteralPath 'ocr_worker.py' -Destination $ocr -Force
        & $worker -I (Join-Path $ocr 'ocr_worker.py') --prepare
        if ($LASTEXITCODE -ne 0) { throw 'PaddleOCR model preparation failed. Check the network and build log.' }
    }
    & $builder -m PyInstaller @options takeoff.py
    if ($LASTEXITCODE -ne 0) { throw 'PyInstaller failed.' }
    if (-not $NoOCR) {
        Copy-Item -LiteralPath $ocr -Destination 'dist\BOQBuilder\ocr' -Recurse -ErrorAction Stop
        Write-Host 'OCR uses the base Python installation on this machine. Rebuild on another machine before using OCR there.'
    }
    Write-Host "Built $PSScriptRoot\dist\BOQBuilder\BOQBuilder.exe"
    Write-Host 'Keep the entire dist\BOQBuilder folder together.'
}
finally {
    Pop-Location
}
