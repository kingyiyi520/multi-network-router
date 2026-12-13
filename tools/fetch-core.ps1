param([string]$Archive)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$directory = Join-Path $project 'engine'
$file = Join-Path $directory 'mihomo.exe'
$version = 'v1.19.34'
$asset = "mihomo-windows-amd64-v1-$version.zip"
$zipHash = '703E325BFEEE582F874B06D054EAAE55AB7C194645D1835411685AAFA85DA5EA'
$exeHash = '513EC525D782E29E00DD92B25F25623B3811A9B2FC5C51D95E1190BCC7FA0D3C'

if (Test-Path -LiteralPath $file) {
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $exeHash) {
        throw 'The current engine has a different hash. Move it elsewhere before fetching this version.'
    }
    Write-Output "Mihomo $version is ready."
    return
}

New-Item -Path $directory -ItemType Directory -Force | Out-Null
$prefix = Join-Path $directory ('fetch-' + [guid]::NewGuid().ToString('N'))
$download = $prefix + '.zip'
$staging = $prefix + '.tmp'

try {
    if ([string]::IsNullOrEmpty($Archive)) {
        Invoke-WebRequest -UseBasicParsing -Uri "https://github.com/MetaCubeX/mihomo/releases/download/$version/$asset" -OutFile $download
        $Archive = $download
    }
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $zipHash) {
        throw 'Mihomo ZIP checksum mismatch.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Archive).Path)
    try {
        $entry = $zip.GetEntry('mihomo-windows-amd64-v1.exe')
        if ($null -eq $entry) { throw 'Expected executable missing from the archive.' }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $staging)
    } finally {
        $zip.Dispose()
    }
    if ((Get-FileHash -LiteralPath $staging -Algorithm SHA256).Hash -ne $exeHash) {
        throw 'Mihomo EXE checksum mismatch.'
    }
    Move-Item -LiteralPath $staging -Destination $file
    Write-Output "Mihomo $version is ready."
} finally {
    foreach ($temp in @($download,$staging)) {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
    }
}
