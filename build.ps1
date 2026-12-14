$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $compiler = Join-Path $framework 'csc.exe'
    $metadata = Join-Path $env:WINDIR 'System32\WinMetadata'
    $runtimeFacade = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.dll'
    $name = 'MultiNetworkRouter.exe'
    $references = @(
        'System.Security.dll','System.Management.dll','System.Web.Extensions.dll',
        'System.Windows.Forms.dll','System.Drawing.dll','System.Xaml.dll',
        "$metadata\Windows.Networking.winmd","$metadata\Windows.Foundation.winmd",
        "$framework\System.Runtime.WindowsRuntime.dll",$runtimeFacade,
        "$framework\WPF\WindowsBase.dll","$framework\WPF\PresentationCore.dll","$framework\WPF\PresentationFramework.dll"
    ) | ForEach-Object { '/r:' + $_ }
    $code = @('Model.cs','NetworkDiscovery.cs','HotspotProbe.cs','LinkMonitor.cs','RouterLog.cs','Config.cs','Engine.cs','RateGateway.cs','Windows.cs','Session.cs','Desk.cs','Editors.cs','Picker.cs','AppInfo.cs')
    & $compiler /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ "/out:$name" /win32icon:SplitWifi.ico /resource:Main.xaml,Main.xaml @references @code
    if ($LASTEXITCODE -ne 0) { throw 'Windows C# build failed.' }
} finally {
    Pop-Location
}
