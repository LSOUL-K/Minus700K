# This interactive test briefly shows two small, solid-color fixture windows.
param([string]$Executable = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Executable) { $Executable = Join-Path $root 'bin\Minus700K.exe' }
$app = (Resolve-Path -LiteralPath $Executable).ProviderPath
$run = Join-Path $root ('runtime\masked-capture-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$harness = Join-Path $run 'MaskedCaptureHarness.exe'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$manifest = Join-Path $root 'app.manifest'
& $compiler /nologo /target:exe /platform:x64 /optimize+ "/out:$harness" "/win32manifest:$manifest" /r:System.Drawing.dll /r:System.Windows.Forms.dll (Join-Path $PSScriptRoot 'MaskedCaptureHarness.cs')
if ($LASTEXITCODE -ne 0) { throw 'Masked capture fixture build failed.' }

$stdout = Join-Path $run 'harness.stdout.log'
$stderr = Join-Path $run 'harness.stderr.log'
$arguments = '"{0}" "{1}"' -f $app,$run
$process = Start-Process -FilePath $harness -ArgumentList $arguments -WorkingDirectory $run -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
$null = $process.Handle
if (-not $process.WaitForExit(20000)) {
    $process.Kill()
    throw "Masked capture fixture timed out. Logs: $run"
}
$process.WaitForExit()
Get-Content -Encoding utf8 -LiteralPath $stdout
if ($process.ExitCode -ne 0) { throw "Masked capture failed: $(Get-Content -Encoding utf8 -Raw -LiteralPath $stderr) Logs: $run" }
Write-Output "Masked capture passed. Logs: $run"
