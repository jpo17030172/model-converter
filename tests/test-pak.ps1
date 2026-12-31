# Runs the synthetic Unreal PAK reader tests without changing ModelConverter.exe.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$out = Join-Path ([IO.Path]::GetTempPath()) ("ModelConverter-pak-tests-" + [Guid]::NewGuid().ToString('N') + ".exe")
try {
    & "$fw\csc.exe" /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 /main:ModelConverter.UnrealPakTests `
        "/out:$out" "/lib:$fw\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll `
        /r:System.Xaml.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll "$root\src\*.cs" "$PSScriptRoot\UnrealPakTests.cs"
    if ($LASTEXITCODE -ne 0) { throw "Test compilation failed." }
    & $out
    if ($LASTEXITCODE -ne 0) { throw "PAK regression tests failed." }
}
finally { if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Force } }
