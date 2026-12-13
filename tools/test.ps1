$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $project
try {
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $output = Join-Path $project 'tests\Regression.exe'
    & $compiler /nologo /codepage:65001 /platform:x64 /r:System.Management.dll /r:System.Web.Extensions.dll "/out:$output" Model.cs RateGateway.cs tests\Regression.cs
    if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed.' }
    & $output
    if ($LASTEXITCODE -ne 0) { throw 'Regression test failed.' }
} finally {
    Pop-Location
}
