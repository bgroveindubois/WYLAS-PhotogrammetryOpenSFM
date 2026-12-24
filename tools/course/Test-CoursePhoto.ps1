#requires -Version 7.3
<#
.SYNOPSIS
Checks a locally built Windows Photo runtime using synthetic inputs only.
.EXAMPLE
./Test-CoursePhoto.ps1 -AppRoot C:\Photo -ReportFolder C:\PhotoChecks\first -CheckApp
.DESCRIPTION
Supply a new report folder. Use -CheckApp only with a build supporting --course-check.
-RequireGpu fails on machines without an OpenCL GPU available to the dense engine.
No Java, Potree, drone files, online services or credentials are required.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppRoot,
    [string] $ReportFolder = (Join-Path ([IO.Path]::GetTempPath()) ('photo-check-' + [Guid]::NewGuid().ToString('N'))),
    [switch] $CheckApp,
    [switch] $RequireGpu
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Use Windows x64 and PowerShell 7.3 or newer.' }
$app = (Resolve-Path -LiteralPath $AppRoot).ProviderPath
$prefix = Join-Path $app 'runtime/opensfm/runtime'
$report = [IO.Path]::GetFullPath($ReportFolder, $PWD.ProviderPath)
if (Test-Path -LiteralPath $report) { throw "Select a new location for the report folder: $report" }
$expected = @('python.exe', 'Library/bin/gdal.dll', 'Library/bin/OpenCL.dll', 'Library/share/proj/proj.db')
foreach ($item in $expected) {
    if (-not (Test-Path -LiteralPath (Join-Path $prefix $item) -PathType Leaf)) { throw "Missing local runtime file: $item" }
}
$exe = Join-Path $app 'Wylas.Photogrammetry.exe'
if ($CheckApp -and !(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing application: $exe" }
$null = New-Item -ItemType Directory -Path $report
Write-Host "Course build diagnostics: $report"

function Invoke-CourseProbe([string]$Name, [string]$Command, [string[]]$Parameters, [int]$TimeoutSeconds) {
    $start = [Diagnostics.ProcessStartInfo]::new($Command)
    $start.WorkingDirectory = $report
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -match '^(WYLAS_|PYTHON|CONDA|MAMBA|GDAL_|PROJ_|OCL_ICD_|OPENCL_)') {
            [void]$start.Environment.Remove($key)
        }
    }
    $start.Environment['PATH'] = "$prefix;$prefix\Library\bin;$env:SystemRoot\System32;$env:SystemRoot"
    $start.Environment['PROJ_NETWORK'] = 'OFF'
    $start.Environment['PROJ_DATA'] = Join-Path $prefix 'Library/share/proj'
    $start.Environment['GDAL_DATA'] = Join-Path $prefix 'Library/share/gdal'
    $start.Environment['OMP_NUM_THREADS'] = '1'
    $start.Environment['OPENBLAS_NUM_THREADS'] = '1'
    foreach ($item in $Parameters) { $start.ArgumentList.Add($item) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $completed = $process.WaitForExit($TimeoutSeconds * 1000)
        if (!$completed) { $process.Kill($true); $process.WaitForExit() }
        [IO.File]::WriteAllText((Join-Path $report "$Name.stdout.log"), $stdout.GetAwaiter().GetResult())
        $message = $stderr.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $report "$Name.stderr.log"), $message)
        if (!$completed) { throw "$Name timed out after $TimeoutSeconds seconds." }
        if ($process.ExitCode) { throw "$Name failed with exit code $($process.ExitCode). Check $Name.stderr.log in $report. $message" }
    } finally { $process.Dispose() }
}

$probe = @'
import ctypes as c
import json
import os
from pathlib import Path
import sys

prefix = Path(sys.executable).resolve().parent
lib = prefix / 'Library' / 'bin'
directory = os.add_dll_directory(str(lib))
if sys.version_info[:2] != (3, 10) or Path(sys.prefix).resolve() != prefix:
    raise RuntimeError('Expected the local CPython 3.10 interpreter')
import numpy as np
import cv2
from osgeo import gdal, osr, _gdal
from opensfm import pydense, pysfm, pygeometry, pyfeatures, pypointcloud
for module in (np, cv2, _gdal, pydense, pysfm, pygeometry, pyfeatures, pypointcloud):
    if not Path(module.__file__).resolve().is_relative_to(prefix):
        raise RuntimeError(f'{module.__name__} was loaded outside the local runtime')

gdal.UseExceptions()
osr.UseExceptions()
win32 = c.WinDLL('kernel32', use_last_error=True)
win32.GetModuleHandleW.argtypes = [c.c_wchar_p]
win32.GetModuleHandleW.restype = c.c_void_p
win32.GetModuleFileNameW.argtypes = [c.c_void_p, c.c_wchar_p, c.c_uint]
win32.GetModuleFileNameW.restype = c.c_uint
shared = win32.GetModuleHandleW('gdal.dll')
dll_name = c.create_unicode_buffer(32768)
if not shared or not win32.GetModuleFileNameW(shared, dll_name, len(dll_name)) or not Path(dll_name.value).samefile(lib / 'gdal.dll'):
    raise RuntimeError('GDAL did not load the local shared gdal.dll')
osr.SetPROJSearchPaths([os.environ['PROJ_DATA']])
crs = osr.SpatialReference()
if crs.ImportFromEPSG(6409) or not np.isclose(crs.GetLinearUnits(), 0.3048, atol=1e-10, rtol=0):
    raise RuntimeError('GDAL failed to resolve Arizona West in international feet')
if not gdal.GetDriverByName('GTiff'):
    raise RuntimeError('The local GDAL runtime lacks the GeoTIFF driver')
pixels = np.arange(64, dtype=np.uint8).reshape(8, 8)
tile = gdal.GetDriverByName('MEM').Create('', 8, 8, 1, gdal.GDT_Byte)
tile.GetRasterBand(1).WriteArray(pixels)
if not np.array_equal(tile.ReadAsArray(), pixels):
    raise RuntimeError('The GDAL NumPy raster round trip failed')
if not np.array_equal(cv2.cvtColor(cv2.cvtColor(pixels, cv2.COLOR_GRAY2BGR), cv2.COLOR_BGR2GRAY), pixels):
    raise RuntimeError('The OpenCV pixel conversion failed')

# Two unit camera rays from +/-1 metre intersect at a known target four metres ahead.
origins = np.array([[-1., 0., 0.], [1., 0., 0.]])
bearings = np.array([[1., 0., 4.], [-1., 0., 4.]]) / np.sqrt(17.)
ok, xyz = pygeometry.triangulate_two_bearings_midpoint(origins, bearings)
if not ok or not np.allclose(xyz.reshape(3), [0., 0., 4.], rtol=0, atol=1e-10):
    raise RuntimeError('The native synthetic intersection failed')

# Enumerate every device exposed through this runtime's OpenCL ICD, including CPU adapters.
icd = c.WinDLL(str(lib / 'OpenCL.dll'))
def handles(call, *lead):
    count = c.c_uint()
    status = call(*lead, 0, None, c.byref(count))
    if status in (-1001, -1):
        return []  # CL_PLATFORM_NOT_FOUND_KHR or CL_DEVICE_NOT_FOUND
    if status or count.value > 4096:
        raise RuntimeError(f'OpenCL {call.__name__} count failed: {status}')
    result = (c.c_void_p * count.value)()
    if count.value and call(*lead, count.value, result, None):
        raise RuntimeError(f'OpenCL {call.__name__} enumeration failed')
    return [c.c_void_p(item) for item in result]

def info(device, field, buffer):
    if icd.clGetDeviceInfo(device, field, c.c_size_t(c.sizeof(buffer)), c.byref(buffer), None):
        raise RuntimeError(f'OpenCL device query failed: {field}')
    val = buffer.value
    return val.decode('utf-8', 'replace') if isinstance(val, bytes) else val

devices = []
for platform in handles(icd.clGetPlatformIDs):
    for dev in handles(icd.clGetDeviceIDs, platform, c.c_uint64(0xffffffff)):
        vendor = info(dev, 0x102c, c.create_string_buffer(2048))
        name = info(dev, 0x102b, c.create_string_buffer(2048))
        gpu = bool(info(dev, 0x1000, c.c_uint64()) & 4)
        devices.append(dict(vendor=vendor, name=name, gpu=gpu,
                            nvidiaGpu=gpu and 'nvidia' in (vendor + ' ' + name).lower()))
estimator = pydense.DepthmapClusterEstimator
engine_devices = [dict(name=estimator.device_name(i), memoryBytes=estimator.device_memory_bytes(i))
                  for i in range(estimator.num_devices() if estimator.is_available() else 0)
                  if estimator.device_is_gpu(i)]
dense_ready = bool(engine_devices and pydense.GPUDepthmapCleaner.is_available() and pydense.SVOFuser.is_gpu_available())
results = dict(python=sys.version.split()[0], gdal=gdal.VersionInfo('RELEASE_NAME'), localGdalDll=True, opencv=cv2.__version__,
               numpy=np.__version__, modules=['pydense', 'pysfm', 'pygeometry', 'pyfeatures', 'pypointcloud'],
               syntheticIntersectionMetres=xyz.reshape(3).tolist(), rasterPixels=int(pixels.size),
               openClDevices=devices, nvidiaGpu=any(d['nvidiaGpu'] for d in devices),
               denseDevices=engine_devices, denseGpuAvailable=dense_ready)
with open('course-engine.json', 'x', encoding='utf-8') as report:
    json.dump(results, report, indent=2)
'@
Invoke-CourseProbe 'engine' (Join-Path $prefix 'python.exe') @('-I', '-B', '-c', $probe) 120
$result = Get-Content -LiteralPath (Join-Path $report 'course-engine.json') -Raw | ConvertFrom-Json
Write-Host "Synthetic ray and raster tests passed. Python $($result.python), GDAL $($result.gdal), OpenCV $($result.opencv)."
Write-Host "OpenCL NVIDIA GPU detected: $($result.nvidiaGpu). Dense GPU available: $($result.denseGpuAvailable)."
foreach ($device in $result.openClDevices) { Write-Host "  $($device.vendor) - $($device.name)" }
if ($CheckApp) {
    Invoke-CourseProbe 'app' $exe @('--course-check', $report) 240
    $receipt = Get-Content -LiteralPath (Join-Path $report 'portable-stack-smoke.json') -Raw | ConvertFrom-Json
    if (!$receipt) { throw 'The application did not produce a valid stack receipt.' }
    Write-Host 'Application runtime discovery and coordinate checks passed.'
}
if (!$result.denseGpuAvailable) {
    if ($RequireGpu) { throw 'The OpenSfM dense pipeline could not find a supported OpenCL GPU.' }
    Write-Warning 'No supported dense OpenCL GPU was detected. Check the workstation graphics driver before dense processing.'
}
Write-Host "Course checks complete. See $report."
