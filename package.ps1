# Builds the app, then packs it into one installer. The installer is saved to the desktop unless you give another folder.
param($To = [Environment]::GetFolderPath('Desktop'))
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\build.ps1"; if ($LASTEXITCODE -ne 0) { exit 1 }
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"; $work = Join-Path ([IO.Path]::GetTempPath()) "ModelConverter-package-$PID"
New-Item -ItemType Directory "$work\app\images" | Out-Null
try {
    $common = '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001', "/win32icon:$PSScriptRoot\src\app.ico",
        "/resource:$PSScriptRoot\installer\Setup.xaml,Setup.xaml", "/resource:$PSScriptRoot\src\Styles.xaml,Styles.xaml", "/lib:$fw\WPF",
        '/r:PresentationFramework.dll', '/r:PresentationCore.dll', '/r:WindowsBase.dll', '/r:System.Xaml.dll', '/r:System.IO.Compression.dll', '/r:Microsoft.CSharp.dll',
        "$PSScriptRoot\installer\Setup.cs", "$PSScriptRoot\src\FolderPicker.cs"
    & "$fw\csc.exe" "/out:$work\app\Uninstall.exe" @common; if ($LASTEXITCODE -ne 0) { throw "The uninstaller couldn't be built." }
    Copy-Item "$PSScriptRoot\ModelConverter.exe", "$PSScriptRoot\config.json" "$work\app"
    Copy-Item "$PSScriptRoot\images\*" "$work\app\images"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory("$work\app", "$work\app.zip")
    & "$fw\csc.exe" "/out:$work\setup.exe" "/resource:$work\app.zip,app.zip" @common; if ($LASTEXITCODE -ne 0) { throw "The installer couldn't be built." }
    Copy-Item "$work\setup.exe" "$To\Model Converter Setup.exe" -Force
    "Saved $To\Model Converter Setup.exe"
}
finally { Remove-Item $work -Recurse -Force }