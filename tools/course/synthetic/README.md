# A generated twelve-camera flight

Use this exercise to check RTK image intake and compare the local engine against a known, connected image block. It uses a made-up scene, camera path, timestamps, uncertainties and fixed-status flags. The DJI-compatible names let the normal intake reader parse them. Keep these files out of survey projects.

Use Windows x64, PowerShell 7.3 or newer, the .NET 10 SDK and a locally built Photo runtime. Run from the course source root. `-AppRoot` points to the folder containing `runtime/opensfm`. Choose a **new** output directory for every trial.

```powershell
pwsh -File .\tools\course\synthetic\New-CourseFlight.ps1 -AppRoot C:\Photo -OutputDirectory C:\Course\Block01 -ThroughStep 1
```

| Last step | Expected result |
| --- | --- |
| 0 (default) | Twelve original synthetic JPEGs in `photos`, SHA-256 inventory in `synthetic-flight.json`, project `SyntheticCourse.pwylas` with all twelve included. |
| 1 | Sparse reconstruction using all twelve cameras. The probe reports sparse point count and mean reprojection error in pixels. |
| 2 | Accept the generated Step 1 cameras for this test, solve depth with a 640-pixel limit, and verify Step 2 artifacts. Requires a compatible OpenCL GPU. |
| 3 | Accept the generated dense result, produce the DSM and orthomosaic with a 0.2 metre pixel target and check that delivery is blocked until a synthetic shift is applied, export SyntheticRegistered.las and save a linked `SyntheticTerrain.wylas` with the twelve photo references for Episode 2. |

The script uses the core DLL from your local application and checks its fingerprint before running. It uses two processing threads, full-resolution tie point extraction, RTK neighbour matching and the fixed camera centre worker. Use the project file to review the results in the desktop application. The output also includes the probe's local .NET build artifacts in `probe-build`. Leave that working folder outside your repository. A failed run keeps its diagnostics. Re-run with a new output folder.

The deterministic scene uses seed 51027, a multiscale noise texture with coloured rings and a smooth analytic surface. Twelve north-facing, downward-looking 1200 × 900 pinhole images sample that surface on a four-by-three grid. Spacing is 14 m east and 12 m north. Cameras are 60–61.3 m above the reference plane. The geographic origin is an arbitrary mathematical location at 35° N, 117° W, 800 m ellipsoid height. The generator converts horizontal metre offsets using local WGS 84 curvature radii. Its 800-pixel focal length gives a nominal 0.075 m ground pixel at 60 m height. The working reference is WGS 84 / UTM zone 11N (EPSG:32611), metres, ellipsoid heights.

The texture, GPS tags and standard deviations all come from the generator. The test uses an ideal perspective lens and omits factory calibration. The images are unsuitable as camera-library evidence. Two trials with the same local runtime produced identical photo inventories. Compare the saved manifests to check repeatability of generation. Project IDs, run timestamps and processing paths are specific to each trial.

Coordinate agreement against those synthetic priors is a software diagnostic. Independent positional accuracy requires separate withheld survey control.

The shift is derived from the model itself. It checks product handling only. Keep survey control independent when testing a real site.
