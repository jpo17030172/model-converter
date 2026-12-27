# Builds ModelConverter.exe with the C# compiler that ships with Windows. Nothing to install.
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
    "/out:$PSScriptRoot\ModelConverter.exe" "/win32icon:$PSScriptRoot\src\app.ico" "/resource:$PSScriptRoot\src\Main.xaml,Main.xaml" `
    "/resource:$PSScriptRoot\src\Styles.xaml,Styles.xaml" "/resource:$PSScriptRoot\src\Browser.xaml,Browser.xaml" `
    "/lib:$fw\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll `
    /r:System.Xaml.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll "$PSScriptRoot\src\*.cs"
if ($LASTEXITCODE -eq 0) { "Built ModelConverter.exe" }
exit $LASTEXITCODE
