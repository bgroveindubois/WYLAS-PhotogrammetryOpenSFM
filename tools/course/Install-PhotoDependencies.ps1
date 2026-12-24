#requires -Version 7.2
<#
Creates a private, offline Windows x64 prefix from original upstream archives.
Supply micromamba 2.5.0 for win-64, the flat Conda package cache and the wheelhouse.
Alternatively, specify -Download -CacheDirectory <new-folder> to fetch the original
packages directly for this workstation after reviewing the upstream terms.
The installation step always runs offline. Install custom OpenSfM wheels separately.
#>
[CmdletBinding(DefaultParameterSetName='Local')]
param(
    [Parameter(Mandatory)][string]$Prefix,
    [Parameter(Mandatory,ParameterSetName='Local')][string]$Micromamba,
    [Parameter(Mandatory,ParameterSetName='Local')][string]$CondaPackages,
    [Parameter(Mandatory,ParameterSetName='Local')][string]$Wheelhouse,
    [Parameter(Mandatory,ParameterSetName='Download')][switch]$Download,
    [Parameter(Mandatory,ParameterSetName='Download')][string]$CacheDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Use Windows x64 with PowerShell 7.2 or newer.'
}
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Prefix)
if (Test-Path -LiteralPath $target) { throw 'Choose a fresh prefix. Existing environments are never modified.' }
$verifiedMamba = '56e3a55be1d8858f51ec9902bbc0825d7a18dc43c8558cd8d8b4e1f3d9af7bb4'
$catalog = Join-Path $PSScriptRoot 'photo-dependencies.lock.csv'
$requirements = Join-Path $PSScriptRoot '../photogrammetry/opensfm-v10-win64-python.lock.txt'
$packages = @(Import-Csv -LiteralPath $catalog)
$conda = @($packages | Where-Object Kind -eq 'conda')
$wheels = @($packages | Where-Object Kind -eq 'wheel')
if ($packages.Count -ne 215 -or $conda.Count -ne 172 -or $wheels.Count -ne 43 -or
    ($packages.File | Sort-Object -Unique).Count -ne $packages.Count) {
    throw 'The dependency lock roster is incomplete or ambiguous.'
}
$lockedWheels = @(Select-String -LiteralPath $requirements -Pattern '--hash=sha256:([0-9a-f]{64})$' |
    ForEach-Object { $_.Matches[0].Groups[1].Value })
if ($lockedWheels.Count -ne $wheels.Count -or (Compare-Object $lockedWheels $wheels.Sha256)) {
    throw 'The course wheel roster differs from the OpenSfM Python requirements lock.'
}
foreach ($package in $packages) {
    if ($package.File -notmatch '^[A-Za-z0-9_.+-]+$' -or $package.Sha256 -notmatch '^[a-f0-9]{64}$' -or
        ($package.Kind -eq 'conda' -and ($package.Origin -cnotmatch '^https://conda\.anaconda\.org/(?:anaconda|conda-forge)/(?:win-64|noarch)/[A-Za-z0-9_.+-]+$' -or
            $package.Origin.Split('/')[-1] -cne $package.File)) -or
        ($package.Kind -eq 'wheel' -and $package.Origin -cnotmatch '^https://pypi\.org/pypi/[A-Za-z0-9_.+-]+/[A-Za-z0-9_.+-]+/json$')) {
        throw 'The package lock has an invalid file name or digest.'
    }
}
if ($Download) {
    $cache = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CacheDirectory)
    if ((Test-Path -LiteralPath $cache) -or $cache -eq $target) {
        throw 'Choose a separate, new cache folder.'
    }
    Write-Host 'Sources include Anaconda, conda-forge, PyPI and GitHub. Review channel terms and package licenses before continuing.'
    if ((Read-Host 'Type DOWNLOAD to retrieve these files for local installation') -cne 'DOWNLOAD') {
        throw 'Retrieval cancelled.'
    }
    $Micromamba = Join-Path $cache 'micromamba.exe'
    $CondaPackages = Join-Path $cache 'conda'
    $Wheelhouse = Join-Path $cache 'wheels'
    $null = New-Item -ItemType Directory -Path $CondaPackages, $Wheelhouse
    Invoke-WebRequest -Uri 'https://github.com/mamba-org/micromamba-releases/releases/download/2.5.0-1/micromamba-win-64' -OutFile $Micromamba
}
$mamba = (Resolve-Path -LiteralPath $Micromamba).ProviderPath
if ((Get-FileHash -LiteralPath $mamba -Algorithm SHA256).Hash -ne $verifiedMamba) {
    throw 'The micromamba 2.5.0 win-64 executable digest differs from the locked tool.'
}
$condaCache = (Resolve-Path -LiteralPath $CondaPackages).ProviderPath
$wheelCache = (Resolve-Path -LiteralPath $Wheelhouse).ProviderPath
# Keep the original transaction order. Windows post-link hooks use DLLs from earlier packages.
$spec = @('@EXPLICIT')
foreach ($package in $packages) {
    $cache = if ($package.Kind -eq 'wheel') { $wheelCache } else { $condaCache }
    $location = Join-Path $cache $package.File
    if ($Download) {
        $uri = $package.Origin
        if ($package.Kind -eq 'wheel') {
            $release = Invoke-RestMethod -Uri $uri
            $match = @($release.urls | Where-Object {
                $_.filename -ceq $package.File -and $_.digests.sha256 -eq $package.Sha256 -and
                $_.url -cmatch '^https://files\.pythonhosted\.org/packages/'
            })
            if ($match.Count -ne 1) { throw "No unique official wheel matches $($package.File)." }
            $uri = $match[0].url
        }
        Invoke-WebRequest -Uri $uri -OutFile $location
    }
    $file = Get-Item -LiteralPath $location -ErrorAction Stop
    if ($file.Length -ne [long]$package.Bytes -or
        (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $package.Sha256) {
        throw "Original dependency failed verification: $($package.File)"
    }
    if ($package.Kind -eq 'conda') {
        $spec += ([uri]$file.FullName).AbsoluteUri + '#' + $package.Sha256
    }
}
Write-Host 'Verified micromamba, 172 Conda archives and 43 PyPI wheel hashes.'
$scratch = Join-Path (Split-Path -Parent $target) ('.photo-install-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratch
$explicit = Join-Path $scratch 'packages.txt'
Set-Content -LiteralPath $explicit -Value $spec -Encoding utf8NoBOM
$changes = @{
    'USERPROFILE' = $scratch
    'HOME' = $scratch
    'APPDATA' = $scratch
    'LOCALAPPDATA' = $scratch
    'CONDA_PKGS_DIRS' = (Join-Path $scratch 'pkgs')
    'MAMBA_EXTRACT_THREADS' = '2'
    'TEMP' = $scratch
    'TMP' = $scratch
    'PYTHONNOUSERSITE' = '1'
    'PROJ_NETWORK' = 'OFF'
    'OPENBLAS_NUM_THREADS' = '1'
    'OMP_NUM_THREADS' = '1'
    'MKL_NUM_THREADS' = '1'
    'GDAL_DATA' = (Join-Path $target 'Library/share/gdal')
    'PROJ_DATA' = (Join-Path $target 'Library/share/proj')
    'PATH' = "$target;$target\Library\bin;$target\Scripts;$env:SystemRoot\System32;$env:SystemRoot"
}
function Invoke-LocalProcess([string]$Executable, [string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.WorkingDirectory = $scratch
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -match '^(?:CONDA|MAMBA|PYTHON|PIP)_') { $null = $start.Environment.Remove($key) }
    }
    foreach ($key in $changes.Keys) { $start.Environment[$key] = $changes[$key] }
    foreach ($argValue in $Arguments) { $start.ArgumentList.Add($argValue) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "$Executable exited $($process.ExitCode). Retry with a fresh prefix." }
    } finally {
        $process.Dispose()
    }
}
Invoke-LocalProcess $mamba @('create', '--offline', '--no-rc', '--always-copy', '--no-pyc',
    '--root-prefix', (Join-Path $scratch 'root'), '--prefix', $target, '--file', $explicit, '--yes')
$python = Join-Path $target 'python.exe'
Invoke-LocalProcess $python @('-I', '-B', '-m', 'pip', '--isolated', '--disable-pip-version-check', 'install',
    '--no-cache-dir', '--no-index', '--no-compile', '--find-links', $wheelCache, '--only-binary=:all:',
    '--require-hashes', '--no-deps', '-r', $requirements)
$check = @'
import sys, os, json
from pathlib import Path
prefix = Path(sys.prefix).resolve()
dlls = os.add_dll_directory(str(prefix / "Library" / "bin"))
from osgeo import gdal, osr
import cv2, numpy, pyproj
for mod in (gdal, cv2, numpy, pyproj):
    if not Path(mod.__file__).resolve().is_relative_to(prefix):
        raise RuntimeError("Dependency resolved outside the fresh runtime")
crs = osr.SpatialReference()
if crs.ImportFromEPSG(6409) != 0 or gdal.GetDriverByName("GTiff") is None:
    raise RuntimeError("GDAL/PROJ data are unavailable")
if cv2.cvtColor(numpy.zeros((1, 1, 3), dtype=numpy.uint8), cv2.COLOR_BGR2GRAY).shape != (1, 1):
    raise RuntimeError("OpenCV image probe failed")
print(json.dumps(dict(python=sys.version.split()[0], gdal=gdal.VersionInfo("RELEASE_NAME"),
                      opencv=cv2.__version__, numpy=numpy.__version__, pyproj=pyproj.__version__)))
'@
Invoke-LocalProcess $python @('-I', '-B', '-c', $check)
Write-Host "Verified local dependencies at $target. OpenSfM must be built and installed separately."
Write-Host "Temporary installation cache: $scratch"
