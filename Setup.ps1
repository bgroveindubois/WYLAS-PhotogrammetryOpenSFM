#requires -Version 7.3
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][switch]$Download, [switch]$LocalPortable,
      [ValidateRange(1,8)][int]$Threads=2)
$ErrorActionPreference='Stop'
if (!$Download -or !$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use Windows x64 and specify -Download for local setup.' }
$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Work)
if ($root.Length -gt 65 -or $root -notmatch '^[A-Za-z]:[\\/][a-zA-Z0-9_./\\-]+$' -or
    (Test-Path -LiteralPath $root) -or $root.StartsWith($PSScriptRoot+'\',[StringComparison]::OrdinalIgnoreCase)) {
    throw 'Use a short, new local folder outside this source tree, such as C:\WYPhoto.'
}
foreach ($command in 'git.exe','pwsh.exe','dotnet.exe','tar.exe') {
    if (!(Get-Command $command -CommandType Application -ErrorAction SilentlyContinue)) { throw "Install $command first. See COURSE.md." }
}
if (!(& dotnet --list-sdks | Where-Object { $_ -match '^10\.' }) -or
    !(& dotnet --list-runtimes | Where-Object { $_ -match '^Microsoft.WindowsDesktop.App 10\.' })) {
    throw 'Install the .NET 10 SDK for Windows x64 and Windows Desktop runtime.'
}
$v=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (!(Test-Path -LiteralPath $v) -or !(& $v -products '*' -version '[17.0,18.0)' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)) {
    throw 'Install Visual Studio 2022 Build Tools with the C++ x64 workload and Windows SDK.'
}
$tools=Join-Path $PSScriptRoot 'tools/course'
& "$tools/Install-PhotoDependencies.ps1" -Prefix "$root/app/runtime/opensfm/runtime" -Download -CacheDirectory "$root/cache"
& "$tools/Build-CourseEngine.ps1" -Work $root -Download -Threads $Threads
& "$tools/Build-CourseApp.ps1" -Work $root
& "$tools/Test-CoursePhoto.ps1" -AppRoot "$root/app" -ReportFolder "$root/first-check" -CheckApp -RequireGpu
if ($LocalPortable) {
    & "$tools/Build-CourseApp.ps1" -Work $root -LocalPortable
    $portableRoot=Join-Path $root 'portable/WYLAS-PhotogrammetryOpenSFM'
    & "$tools/Test-CoursePhoto.ps1" -AppRoot $portableRoot -ReportFolder "$root/portable-check" -CheckApp -RequireGpu
    Write-Host "Ready. Run $portableRoot/Wylas.Photogrammetry.exe. Keep $root/app for the lesson."
    return
}
Write-Host "Ready. Run $root/app/Wylas.Photogrammetry.exe and see COURSE.md for the generated training flight."
