# Source and third-party scope

WYLAS contributor code carries the [MIT license](LICENSE). The WYLAS name and icon identify the project. This repository supplies source, patches, dependency lists and build instructions. It omits assembled environments, installers, native wheels, machine-specific build logs, project history, flight photos and survey data.

## Source included here

OpenSfM patch context is covered by the accompanying [Mapillary BSD notice](tools/course/OpenSfM-LICENSE.txt). The Windows compatibility changes originate in [1385c06](https://github.com/OpenSfM/OpenSfM/commit/1385c06d58d7834c13be0e57be03dc49bdc79d46) and [63569e7](https://github.com/OpenSfM/OpenSfM/commit/63569e7bc6849927b839393fd444dcacc15bbb69). WYLAS adds native ordering and camera-centre changes. The build checks the upstream archives and resulting patched source files. The patches are applied to a private local source tree. The application does not claim ownership of the upstream project.

## Installed on your machine

- [OpenSfM](https://github.com/OpenSfM/OpenSfM/tree/dfa8f1cd692161831f3649f1d17700534ca8c951), [OpenCL C++ headers](https://github.com/KhronosGroup/OpenCL-CLHPP), [GEOID18 grid and NOAA notices](https://cdn.proj.org/us_noaa_README.txt), [micromamba](https://github.com/mamba-org/micromamba-releases), Windows build tools and .NET are obtained separately.
- The [local dependency list](tools/course/photo-dependencies.lock.csv) records the upstream origins, file sizes and SHA-256 values. Source channels include Anaconda, conda-forge and PyPI. Check your own eligibility and provider terms before requesting files. [Anaconda terms](https://www.anaconda.com/legal/terms/terms-of-service)
- Native builds here use Ceres and SuiteSparse components including GPL-licensed SPQR. The local environment also includes GPL/LGPL software, codecs, fonts and proprietary runtimes. Building locally does not authorize republishing the resulting folder. Keep it on your workstation. Any binary release requires its own review including notices, corresponding source, linking, runtime terms and build provenance.
- The optional offline NCAT builder compiles a bridge against [NOAA source](https://github.com/noaa-ngs/ncat-lib) with a separately installed JDK. It retains the upstream notice. The project excludes the prebuilt Java runtime, RTKLIB executable, Potree converter and bundled viewer.
- The optional online map uses [OpenStreetMap attribution](https://www.openstreetmap.org/copyright). Inspect [tile usage terms](https://operations.osmfoundation.org/policies/tiles/) before running workshops. Map requests may reveal the area you are viewing. Keep external layers off when appropriate.

Preserve the original license files and notices for local dependencies. The software is supplied for evaluation. This course does not certify a survey product, guarantee checkpoint results, or grant rights to a client's photographs or other records.
