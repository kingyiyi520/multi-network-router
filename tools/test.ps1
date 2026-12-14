$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $project
try {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $compiler = Join-Path $framework 'csc.exe'
    $metadata = Join-Path $env:WINDIR 'System32\WinMetadata'
    $runtimeFacade = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.dll'
    $references = @("/r:$metadata\Windows.Networking.winmd","/r:$metadata\Windows.Foundation.winmd","/r:$framework\System.Runtime.WindowsRuntime.dll","/r:$runtimeFacade")
    $output = Join-Path $project 'tests\Regression.exe'
    & $compiler /nologo /codepage:65001 /platform:x64 /r:System.Management.dll /r:System.Web.Extensions.dll @references "/out:$output" Model.cs NetworkDiscovery.cs HotspotProbe.cs LinkMonitor.cs RouterLog.cs Config.cs RateGateway.cs tests\Regression.cs
    if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed.' }
    & $output
    if ($LASTEXITCODE -ne 0) { throw 'Regression test failed.' }
} finally {
    Pop-Location
}
