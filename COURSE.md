# Episode 1 · Windows setup and first flight

This is a **local source build for Windows x64**. One-time setup compiles the native processor. It takes longer than extracting a ready-made portable. Use a dedicated, short path on a local drive. The built environment contains absolute paths, so keep it at its original location.

## 1. Before recording or processing

1. Open GitHub Desktop and use **Repository → Show in Explorer** for this project. Open a PowerShell 7 terminal in the folder containing this file. The same steps work with a freshly extracted source ZIP.
2. Install [PowerShell 7.3+](https://github.com/PowerShell/PowerShell/releases), [Git for Windows](https://gitforwindows.org/), the [Windows x64 .NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) including Windows Desktop, and [Visual Studio 2022 C++ Build Tools](https://visualstudio.microsoft.com/visual-cpp-build-tools/) with the Desktop development with C++ workload, MSVC v143 x64/x86 and Windows SDK. Install a compatible graphics driver providing OpenCL for dense processing. Reopen PowerShell after installation.
3. Check that the tools are available. Use a new folder outside the source tree, with a short path containing only letters, digits, hyphens and underscores. Allow substantial free space for downloads, the compiler, environment and build files. Choose a different folder for your survey projects.

```powershell
git --version
dotnet --list-sdks
dotnet --list-runtimes
$PSVersionTable.PSVersion
```

## 2. Prepare your workstation

Read [third-party terms](THIRD_PARTY.md) first. Use the setup below if you are eligible to use the source channels. One prompt asks you to type `DOWNLOAD`. The installer obtains packages directly from their providers, checks the locked inputs and installs them in a dedicated local folder. The engine then downloads its pinned source archives and GEOID18 grid. A mismatch stops setup. Keep the locked digests in place.

```powershell
pwsh -NoProfile -File .\Setup.ps1 -Work C:\WYPhoto -Download
```

The first native compile can take several minutes. The default is two compiler threads. On the development machine, Windows reported a GDK image-loader entry point warning during package setup. The processing checks exercise OpenCV and GDAL. GDK image plugins remain unverified. If setup fails, record the first failing stage and keep the log locally. Use a fresh work folder when retrying.

For a preverified private cache, replace the download setup with these steps. The cache contains original micromamba, flat Conda archives, wheelhouse, and the three pinned engine inputs. Use your own files obtained from their publishers.

```powershell
$w = 'C:\WYPhoto'
$cache = 'C:\MyPhotoCache'
./tools/course/Install-PhotoDependencies.ps1 -Prefix "$w/app/runtime/opensfm/runtime" -Micromamba "$cache/micromamba.exe" -CondaPackages "$cache/conda" -Wheelhouse "$cache/wheels"
./tools/course/Build-CourseEngine.ps1 -Work $w -Micromamba "$cache/micromamba.exe" -Archives "$cache/inputs"
./tools/course/Build-CourseApp.ps1 -Work $w
./tools/course/Test-CoursePhoto.ps1 -AppRoot "$w/app" -CheckApp -RequireGpu
```

The engine inputs are `opensfm-v1.0.tar.gz`, `opencl-clhpp-v2025.07.22.tar.gz` and `us_noaa_g2018u0.tif`. The build checks the input archives and patched sources. It compiles three local wheels, records their SHA-256 digests in `app/runtime/opensfm/local-engine.json`, then compiles a copy of the desktop source against the local fingerprints. Keep the generated files private. Existing field-run receipts from other builds may reference different engine hashes.

## 3. Run the first lesson

Use a fresh exercise folder. The generator writes fictional images on your computer. The trial uses UTM 11N and ellipsoidal heights. You can replace `3` with `0` to open the imported flight before any processing, or `1` to stop after camera registration.

```powershell
./tools/course/synthetic/New-CourseFlight.ps1 -AppRoot C:\WYPhoto\app -OutputDirectory C:\WYFlights\Lesson01 -ThroughStep 3
& C:\WYPhoto\app\Wylas.Photogrammetry.exe C:\WYFlights\Lesson01\SyntheticCourse.pwylas
```

1. On the map, compare the 12 camera locations with the admitted photo count.
2. In **Processing → Processing options**, inspect feature scale, camera lock, depth selection, ortho target and resource limits. A 1× GSD target can request full-resolution depth when adaptive detail is enabled. Use fixed detail to choose the depth workload explicitly.
3. For the automatic Episode 2 handoff, enable both merge choices in **Exports** before starting Steps 2 and 3. The generated Step 3 exercise uses these merged products automatically. Large projects can leave both choices clear to export separate batches for manual import. A small block can produce one batch. Review and accept the camera solution before Step 2, then review the cloud before Step 3.
4. Review and apply a surveyed site shift before delivery. The automatic exercise uses a fictional self-projected control to test the delivery gates. It supplies no independent accuracy evidence. In **Results → Open deliverables**, identify the LAS, DSM and colour orthomosaic. In QGIS, build a virtual raster from just the colour tiles, and another from the elevations. Record the actual delivered spacing and units.

For real work, start with original supported DJI Matrice 4E RTK JPEGs. Confirm the project CRS, input datum, epoch, height reference, geoid and foot definition. Use independently surveyed, withheld checkpoints to score the result. Marked fitting points and synthetic image residuals cannot establish field accuracy.

## Continue into WYLAS-TerrainVision

The exercise also generates `C:\WYFlights\Lesson01\SyntheticTerrain.wylas`. Open that file with Terrain Vision. The file keeps links to the calibrated photos and exported products. Keep the lesson folder intact at its original location. In an interactive project, right-click **Step 4 · Work deliverables** in the workflow and select **Create WYLAS Terrain Vision project**. When prompted, browse to `WYLAS_Terrain_Vision.exe`.

## Keep a portable Windows folder

After a successful app build, the following commands compile a self-contained x64 app and copy the local processing engine into a separate folder. Keep the entire folder together. The destination must be new. The companion check starts the app and verifies the raster grid and the local engine.

```powershell
./tools/course/Build-CourseApp.ps1 -Work C:\WYPhoto -LocalPortable
./tools/course/Test-CoursePhoto.ps1 -AppRoot C:\WYPhoto\portable\WYLAS-PhotogrammetryOpenSFM -CheckApp -RequireGpu
```

The portable build can use .NET runtime packages from NuGet. Your Windows graphics driver must still provide OpenCL. Keep this generated folder for personal use. Distribute the source and setup instructions for class.

## Optional tools

An optional [NCAT builder](tools/course/Install-CourseNcat.ps1) supports the Arizona West cross-check using a locally installed pinned JDK. The synthetic exercise uses GDAL/PROJ. The course source does not supply the independent Potree, PPK or Java binary packs. Keep work folders and generated reports off GitHub. When reporting an issue send the failing step, software version and redacted error text only.

## Field checks

Check **Full Brown** and **Lock camera geolocation** under Step 1 for eligible RTK originals. Review the lens status. Keep each flight separate. The fit needs at least twelve registered views per flight and camera mode with valid uncorrected metadata and adequate overlap. Existing approved fixed optics take priority. Confirm the base and vertical reference before locking positions.

A fuzzy or doubled pavement surface can persist even when the camera centers are locked. Review a thin cross section on hard ground along and across the flight strips. Remove the surface slope before comparing thickness. A translation cannot remove a thick band. Check independent surveyed points separately. Fine raster spacing and low image residuals alone cannot qualify a survey.

Review your marks and choose **Apply shift** before exporting. Use the latest registered products in Results. Changes to the fitted marks or calibration can put exports back on hold. Keep earlier exports and processing inputs out of your delivery folder. Leave the linked project and original images together for Terrain Vision, which applies the recorded site placement once.