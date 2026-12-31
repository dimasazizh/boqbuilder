[CmdletBinding()]
param(
    [string]$Python = 'python',
    [switch]$IncludeProjectData,
    [switch]$NoOCR,
    [ValidateSet('auto','nvidia','winml','amd','intel','cpu')]
    [string]$OcrDevice = 'auto'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Push-Location -LiteralPath $PSScriptRoot
try {
    $setup = @('-I','-B','launch_setup.py')
    if ($NoOCR) { $setup += '--no-ocr' }
    & $Python @setup
    if ($LASTEXITCODE -ne 0) { throw 'Environment setup failed.' }
    $venv = Join-Path $PSScriptRoot '.boq-env'
    $builder = Join-Path $venv 'Scripts\python.exe'
    & $builder -m pip install 'pyinstaller>=6.5,<7'
    if ($LASTEXITCODE -ne 0) { throw 'PyInstaller installation failed.' }

    $templates = Join-Path $PSScriptRoot 'templates'
    $options = @(
        '--name', 'BOQBuilder', '--onedir', '--windowed',
        '--specpath', 'build', '--workpath', 'build\work', '--distpath', 'dist',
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
        $options += @('--collect-binaries','onnxruntime','--collect-all','winrt',
                      '--collect-all','winui3','--collect-all','wasdk')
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

    & $builder -m PyInstaller @options takeoff.py
    if ($LASTEXITCODE -ne 0) { throw 'PyInstaller failed.' }
    $dist = Join-Path $PSScriptRoot 'dist\BOQBuilder'
    Set-Content -LiteralPath (Join-Path $dist 'device.txt') -Value $OcrDevice -Encoding ascii
    $files = @(Get-ChildItem -LiteralPath $dist -Recurse -File -Force)
    $bytes = ($files | Measure-Object -Property Length -Sum).Sum
    Write-Host ('Distribution size {0:N2} MB ({1:N0} bytes)' -f ($bytes / 1000000), $bytes)
    if ($bytes -ge 1000000000) { throw 'Distribution exceeds the strict sub-1 GB limit. Do not distribute it.' }
    if ($bytes -ge 600000000) { Write-Warning 'Distribution is above the 600 MB target.' }
    $blocked = $files | Where-Object { $_.Name -match '(?i)\.pdf$|^(libpaddle|paddle|cudart|cudnn|cublas|cufft|nvrtc|nvinfer|onnxruntime_providers_cuda).*\.(dll|pyd)$' }
    if ($blocked) { throw "Disallowed files in distribution: $($blocked.FullName -join ', ')" }
    Write-Host "Built $dist\BOQBuilder.exe"
    Write-Host 'Keep the entire dist\BOQBuilder folder together.'
}
finally {
    Pop-Location
}
