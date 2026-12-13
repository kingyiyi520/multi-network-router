$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $compiler = Join-Path $framework 'csc.exe'
    $name = 'MultiNetworkRouter.exe'
    $references = @(
        'System.Security.dll','System.Management.dll','System.Web.Extensions.dll',
        'System.Windows.Forms.dll','System.Drawing.dll','System.Xaml.dll',
        "$framework\WPF\WindowsBase.dll","$framework\WPF\PresentationCore.dll","$framework\WPF\PresentationFramework.dll"
    ) | ForEach-Object { '/r:' + $_ }
    $code = @('Model.cs','Config.cs','Engine.cs','RateGateway.cs','Windows.cs','Session.cs','Desk.cs','Editors.cs','Picker.cs','AppInfo.cs')
    & $compiler /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ "/out:$name" /win32icon:SplitWifi.ico /resource:Main.xaml,Main.xaml @references @code
    if ($LASTEXITCODE -ne 0) { throw 'Windows C# build failed.' }
} finally {
    Pop-Location
}
