# Shared by developer builds and installer builds. Only use verified archives.
function Get-VerifiedInstallerInput([string]$Url, [string]$Target, [string]$Hash) {
    if ((Test-Path -LiteralPath $Target -PathType Leaf) -and (Get-FileHash -LiteralPath $Target -Algorithm SHA256).Hash -eq $Hash) { return }
    New-Item -ItemType Directory -Path (Split-Path -Parent $Target) -Force | Out-Null
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $partial = $Target + '.' + [Guid]::NewGuid().ToString('N') + '.download'
    try {
        for ($attempt = 0; $attempt -lt 3; $attempt++) {
            try { Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $partial -TimeoutSec 600; break }
            catch { if ($attempt -eq 2) { throw }; Start-Sleep -Seconds (2 + 2 * $attempt) }
        }
        if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ne $Hash) { throw "SHA256 mismatch: $Url" }
        Move-Item -LiteralPath $partial -Destination $Target -Force
    } finally {
        if (Test-Path -LiteralPath $partial -PathType Leaf) { Remove-Item -LiteralPath $partial -Force }
    }
}

function Copy-Sdl3Runtime([string]$VendorDirectory, [string]$BinDirectory, [string]$LicenseDirectory) {
    $archive = Join-Path $VendorDirectory 'SDL3-3.4.22-win32-x64.zip'
    Get-VerifiedInstallerInput 'https://github.com/libsdl-org/SDL/releases/download/release-3.4.22/SDL3-3.4.22-win32-x64.zip' $archive '274a51d063f1e66dc4a529af80e52e5f9de382be3f045b84f0560d76b277f417'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $dll = Join-Path $BinDirectory 'SDL3.dll'
        $entry = $zip.GetEntry('SDL3.dll')
        # A running test may still be using the same DLL.
        $source = $entry.Open()
        try { $hash = (Get-FileHash -InputStream $source -Algorithm SHA256).Hash } finally { $source.Dispose() }
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf) -or (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash -ne $hash) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dll, $true)
        }
        if ($LicenseDirectory) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('LICENSE.txt'), (Join-Path $LicenseDirectory 'SDL3-LICENSE.txt'), $true)
        }
    } finally { $zip.Dispose() }
}
