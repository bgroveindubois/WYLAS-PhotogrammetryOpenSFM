# WYLAS Photogrammetry OpenSfM

**Surveying Without Subscriptions · Episode 1 · Windows x64 course build**

## [Download Episode 1 for Windows](https://github.com/bgroveindubois/WYLAS-PhotogrammetryOpenSFM/archive/refs/heads/main.zip)

1. Extract the source ZIP into a short folder. Review [the prerequisites](COURSE.md) and the dependency notices first.
2. Install PowerShell 7.3+ and Git, .NET 10 SDK, Visual Studio 2022 C++ tools with CMake, Windows SDK and OpenCL. Double-click **Build-Windows.bat**. Confirm the downloads when ready. Setup needs a new folder at **C:\WYPhoto**. See the setup guide below for a different location.
3. After setup, open **C:\WYPhoto\portable\WYLAS-PhotogrammetryOpenSFM\Wylas.Photogrammetry.exe**. Keep the portable folder together.
4. For the tutorial, double-click **Check-Lesson.bat** after setup. Create and process 12 fictional images on this PC. Use a fresh C:\WYFlights\Lesson01.

This download builds the app locally. It needs developer tools and internet for initial setup. Compiled third-party runtime files are excluded from GitHub.

**New for the tutorial** · Full Brown estimates a lens per eligible flight with RTK positions locked. Review the Step 1 lens status and cut pavement cross sections before judging accuracy. Apply a site shift to release LAS and ortho deliverables. See [the flight checks](COURSE.md#field-checks).


**Next lesson** [WYLAS-TerrainVision](https://github.com/bgroveindubois/WYLAS-TerrainVision) opens the linked cloud, orthomosaic and photographs from this exercise.

Follow the path from overlapping UAV images to a point cloud, a digital surface model and an orthomosaic. Use the supplied generator to create a fictional 12-camera block before working with a field project. You can inspect the processing reports and export individual tiles.

**Start with the [Windows setup and first flight](COURSE.md).** This is a source preview for local builds. It requires developer tools and an initial dependency setup. The GitHub source ZIP contains no prebuilt processing runtime. The classroom exercise uses synthetic imagery without client survey data. Episode 2 opens its outputs in **WYLAS-TerrainVision**.

| What you want to do | Where to go |
| --- | --- |
| Get the source | In GitHub Desktop choose **File → Clone repository**, or extract GitHub's **Code → Download ZIP** into a short local path. |
| Verify your computer | Run the local engine and application checks in [Course setup](COURSE.md). |
| Try a flight | [Create the synthetic training project](tools/course/synthetic/README.md). |
| Use your own images | Set the project grid, height reference and units, then choose **Import → Import RTK photos**. Confirm the source reference from your flight records. |
| Review what you can share | [Software licenses and attribution](THIRD_PARTY.md) |

## What to expect in the lesson

On the Windows x64 development machine, the locally compiled worker accepted and reconstructed all 12 generated images. Terrain Vision opened both linked layers, verified the LAS and 0.2 m orthomosaic grid and read all 12 cameras. Your feature counts can differ. Record the environment, settings, CRS and control checks for each real job.

## Local Windows portable

Once you have built the engine, [make a self-contained folder](COURSE.md#keep-a-portable-windows-folder). Run `Wylas.Photogrammetry.exe` from that folder and keep the runtime next to it. Keep compiled bundles outside Git. Large flights need enough OpenCL GPU memory and disk space for all selected stages.

This edition focuses on RTK photo processing. It omits the company's accounts, GNSS/PPK preparation, drafting, standalone viewer payloads and private survey archive. It can use a locally installed engine without a paid inference service. Workspaces, worker builds and job folders belong outside this checkout.

**Accuracy check.** Treat the sample as a functional exercise. Measure independent checks on your own project before relying on dimensions or elevations. Keep checkpoints out of fitting and report failures alongside passes.
