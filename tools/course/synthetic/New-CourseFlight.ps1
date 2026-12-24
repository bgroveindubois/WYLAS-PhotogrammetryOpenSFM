#requires -Version 7.3
<#
.SYNOPSIS
Generate twelve fictional drone frames and an RTK project. Optional stages use the local engine.
.EXAMPLE
./New-CourseFlight.ps1 -AppRoot C:\Photo -OutputDirectory C:\Course\Flight01 -ThroughStep 1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppRoot,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(0,3)][int]$ThroughStep = 0
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'The native processing fixture requires Windows x64.' }
$app = (Resolve-Path -LiteralPath $AppRoot).ProviderPath
$prefix = Join-Path $app 'runtime/opensfm/runtime'
$python = Join-Path $prefix 'python.exe'
if (!(Test-Path -LiteralPath $python -PathType Leaf)) { throw "Install the local Python engine first. Missing $python" }
$root = [IO.Path]::GetFullPath($OutputDirectory, $PWD.ProviderPath)
if (Test-Path -LiteralPath $root) { throw 'Choose a new flight folder. This exercise preserves previous runs.' }
$dotnet = (Get-Command dotnet.exe -CommandType Application).Source
$artifacts = Join-Path $root 'probe-build'
$project = Join-Path $PSScriptRoot 'FlightProbe.csproj'
if (!(Test-Path -LiteralPath "$app/Wylas.Gnss.Core.dll" -PathType Leaf)) { throw 'Build the course app first to load the local engine fingerprints.' }
& $dotnet build $project --configuration Release --artifacts-path $artifacts --disable-build-servers "-p:CourseAppRoot=$app" -m:1
if ($LASTEXITCODE) { throw 'The synthetic project tool did not build. Verify the .NET 10 SDK and course sources.' }
$program = Join-Path $artifacts 'bin/FlightProbe/release/FlightProbe.exe'
if ((Get-FileHash -LiteralPath "$app/Wylas.Gnss.Core.dll").Hash -ne
    (Get-FileHash -LiteralPath (Join-Path (Split-Path $program) 'Wylas.Gnss.Core.dll')).Hash) {
    throw 'The flight probe must run with the same engine pins as the course application.'
}
$environment = @{
    WYLAS_GEOSPATIAL_BIN = "$prefix/Library/bin"
    PROJ_DATA = "$prefix/Library/share/proj"
    GDAL_DATA = "$prefix/Library/share/gdal"
    PROJ_NETWORK = 'OFF'
    PATH = "$prefix;$prefix/Library/bin;$env:SystemRoot/System32;$env:SystemRoot"
    OPENBLAS_NUM_THREADS = '1'
    OMP_NUM_THREADS = '1'
}
function Invoke-Fixture([string]$Executable, [string[]]$Parameters) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($name in @($start.Environment.Keys)) {
        if ($name -match '^(WYLAS_|CONDA|PYTHON|GDAL_|PROJ_|MAMBA)') { [void]$start.Environment.Remove($name) }
    }
    foreach ($name in $environment.Keys) { $start.Environment[$name] = $environment[$name] }
    foreach ($argument in $Parameters) { $start.ArgumentList.Add($argument) }
    $child = [Diagnostics.Process]::Start($start)
    try {
        $child.WaitForExit()
        if ($child.ExitCode) { throw "Course fixture stopped with exit code $($child.ExitCode). Preserve $root for inspection." }
    } finally { $child.Dispose() }
}
Invoke-Fixture $python @('-I','-B', (Join-Path $PSScriptRoot 'flight.py'), (Join-Path $root 'photos'))
Invoke-Fixture $program @($app, $root, "$ThroughStep")
Write-Host "Open $root/SyntheticCourse.pwylas to review this fictional block."
