# Builds bin\FolderPop.exe with the C# compiler that ships with Windows (no installs needed).
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw   = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$wpf  = "$fw\WPF"
$bin  = Join-Path $here 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null

$common = @(
    '/nologo', '/target:winexe', '/optimize+', '/platform:anycpu',
    "/r:$wpf\PresentationFramework.dll", "/r:$wpf\PresentationCore.dll", "/r:$wpf\WindowsBase.dll",
    '/r:System.Xaml.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:Microsoft.VisualBasic.dll'
)
$src = "$here\src\FolderPop.cs"

# Pass 1: build, then let the app draw its own icon. Pass 2: rebuild with that icon embedded.
& "$fw\csc.exe" @common "/out:$bin\FolderPop.exe" $src
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
$ico = Join-Path $here 'src\FolderPop.ico'
Start-Process -Wait "$bin\FolderPop.exe" -ArgumentList '--appicon', "`"$ico`""
& "$fw\csc.exe" @common "/win32icon:$ico" "/out:$bin\FolderPop.exe" $src
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
Write-Host "Built $bin\FolderPop.exe"


