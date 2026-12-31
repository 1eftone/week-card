# Build WeekCard.cs -> WeekCard.exe using the C# compiler that ships with Windows.
# No installation needed (uses .NET Framework 4.x csc.exe in %WINDIR%\Microsoft.NET\Framework64).
# Usage:  powershell -ExecutionPolicy Bypass -File .\build.ps1
#
# This file is ASCII-only on purpose, so Windows PowerShell 5.1 and PowerShell 7 both parse it.

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$exe = Join-Path $here 'WeekCard.exe'

if (-not (Test-Path $csc)) { throw "Built-in C# compiler not found: $csc" }

# Close a running instance first, otherwise the exe file is locked.
try {
    Get-Process -Name 'WeekCard' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.Equals($exe, [StringComparison]::OrdinalIgnoreCase) } |
        Stop-Process -Force
} catch { }

$fx = Split-Path -Parent $csc
$wpf = Join-Path $fx 'WPF'   # WPF assemblies live in the WPF subfolder, not next to csc.exe

& $csc /nologo /target:winexe /optimize+ `
    "/out:$exe" `
    "/win32manifest:$here\app.manifest" `
    /codepage:65001 `
    "/r:$fx\System.dll" "/r:$fx\System.Core.dll" `
    "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" "/r:$fx\System.Xaml.dll" `
    "/r:$fx\System.Windows.Forms.dll" "/r:$fx\System.Drawing.dll" `
    "$here\WeekCard.cs"

if ($LASTEXITCODE -ne 0) { throw "Build failed (csc exit code $LASTEXITCODE)" }

"Built: $exe"
