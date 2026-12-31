# Called by setup_env.cmd only after local interpreter discovery fails.
$ErrorActionPreference = 'Stop'
if (-not [Environment]::Is64BitOperatingSystem) {
    throw 'BOQBuilder requires 64-bit Windows.'
}

$target = Join-Path $env:LOCALAPPDATA 'Programs\Python\Python312'
$installer = Join-Path ([IO.Path]::GetTempPath()) ("boq-python-{0}.exe" -f [guid]::NewGuid())
try {
    Write-Host 'Downloading Python 3.12.10 x64 from python.org ...'
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -UseBasicParsing -OutFile $installer -Uri 'https://www.python.org/ftp/python/3.12.10/python-3.12.10-amd64.exe'

    $signature = Get-AuthenticodeSignature -LiteralPath $installer
    if ($signature.Status -ne 'Valid' -or
        $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -ne 'Python Software Foundation') {
        throw 'Could not verify the Python Software Foundation signature. Installation cancelled.'
    }

    Write-Host 'Installing Python with Tk for the current user ...'
    $options = @(
        '/quiet', '/norestart', 'InstallAllUsers=0', ('TargetDir="{0}"' -f $target),
        'Include_tcltk=1', 'Include_pip=1', 'Include_launcher=0', 'Include_test=0',
        'AssociateFiles=0', 'PrependPath=0', 'Shortcuts=0'
    )
    $process = Start-Process -FilePath $installer -ArgumentList $options -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -eq 3010) {
        throw 'Python setup requires a Windows restart. Restart and retry setup.'
    }
    if ($process.ExitCode -ne 0) {
        throw "Python setup failed (exit $($process.ExitCode)). Check existing Python 3.12 installations."
    }
} finally {
    Remove-Item -LiteralPath $installer -ErrorAction SilentlyContinue
}
