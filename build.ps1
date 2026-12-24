# Builds FpsMouse.exe with the compiler that ships with Windows. ASCII only: PowerShell 5.1 misreads UTF-8.
param([switch]$Test)
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$refs = 'System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Security.dll' | ForEach-Object { "-r:$_" }
$src = Join-Path $PSScriptRoot 'src'
$bin = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null
& $csc -nologo -codepage:65001 -optimize+ -platform:x64 -target:winexe $refs "-out:$bin\FpsMouse.exe" "$src\*.cs"
if ($LASTEXITCODE) { exit 1 }
"OK: $bin\FpsMouse.exe"
if ($Test) {
    & $csc -nologo -codepage:65001 -platform:x64 $refs "-out:$bin\Tests.exe" "$src\Link.cs" "$src\Native.cs" "$src\Capture.cs" "$PSScriptRoot\tests\Tests.cs"
    if ($LASTEXITCODE) { exit 1 }
    & "$bin\Tests.exe"
    exit $LASTEXITCODE
}
