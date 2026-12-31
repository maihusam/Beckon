# Builds release\Beckon.exe with the C# compiler that ships with Windows.
$ErrorActionPreference = 'Stop'
$fw  = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$out = Join-Path $PSScriptRoot 'release\Beckon.exe'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null
& "$fw\csc.exe" /nologo /target:winexe /optimize+ "/out:$out" "/lib:$fw\WPF" `
    /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll `
    /r:System.Xaml.dll /r:System.Web.Extensions.dll "$PSScriptRoot\Beckon.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Write-Host "Built $out"
