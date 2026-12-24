"""Render the WYLAS Step 1 quality report from retained results."""

import csv
from datetime import datetime, timezone
import json
import math
import os
from pathlib import Path
import re
import sys
import textwrap

library_bin = Path(sys.prefix) / "Library" / "bin"
if sys.platform == "win32" and library_bin.is_dir():
    native_dlls = os.add_dll_directory(str(library_bin))

from matplotlib.backends.backend_pdf import PdfPages
from matplotlib.figure import Figure
from matplotlib.lines import Line2D
from matplotlib.ticker import FuncFormatter


INK = "0.08"
MUTED = "0.33"
RULE = "0.78"
MISSING = "Unavailable"
LEFT, RIGHT = 0.075, 0.925


def number(value):
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value) else None


def field(value, digits=2, unit="", minimum=None):
    value = number(value)
    if value is None or minimum is not None and value < minimum:
        return MISSING
    display = f"{value:,.{digits}f}"
    return f"{display} {unit}" if unit else display


def fraction(observed, total):
    if number(observed) is None or number(total) is None or total <= 0:
        return MISSING
    return f"{observed:,} / {total:,} ({observed / total:.1%})"


def unit_name(unit):
    return {"m": "metres (m)", "ft": "international feet (ft)", "ftUS": "US survey feet (ftUS)"}[unit]


def utc(value):
    if not value:
        return MISSING
    # .NET trims trailing zeroes. Python 3.10 accepts exactly three or six fractional digits.
    value = re.sub(r"\.([0-9]{1,7})(?=Z$|[+-][0-9]{2}:[0-9]{2}$)",
                   lambda fraction: "." + fraction[1][:6].ljust(6, "0"), value).replace("Z", "+00:00")
    return datetime.fromisoformat(value).astimezone(timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC")


def read_cameras(path):
    if not path.is_file():
        return []
    rows = []
    with path.open(newline="", encoding="utf-8-sig") as stream:
        for row in csv.DictReader(stream):
            coordinates = tuple(float(row[name]) for name in ("easting", "northing", "height"))
            if not all(math.isfinite(value) for value in coordinates):
                raise ValueError("A project-grid camera position is nonfinite.")
            rows.append((row["image"], *coordinates))
    if len({row[0] for row in rows}) != len(rows):
        raise ValueError("The camera-position export repeats an image name.")
    return rows


class Sheet:
    def __init__(self, title, project, page):
        self.fig = Figure(figsize=(8.5, 11), facecolor="white")
        self.text(LEFT, .954, "WYLAS GNSS STUDIO", 9, MUTED, weight="bold")
        self.text(LEFT, .915, title, 23, weight="bold")
        title_lines = textwrap.wrap(project, width=72) or ["Imagery project"]
        for i, line in enumerate(title_lines[:2]):
            if i == 1 and len(title_lines) > 2:
                line = line[:68] + "..."
            self.text(LEFT, .886 - i * .017, line, 10, MUTED)
        self.y = .842 - min(1, len(title_lines) - 1) * .017
        self.line(self.y + .015)
        self.line(.052)
        self.text(LEFT, .031, "Step 1  /  Sparse reconstruction quality", 8, MUTED)
        self.text(RIGHT, .031, str(page), 8, MUTED, ha="right")

    def text(self, x, y, content, size=9, color=INK, **kwargs):
        self.fig.text(x, y, str(content), fontsize=size, color=color, parse_math=False, **kwargs)

    def line(self, y):
        self.fig.add_artist(Line2D(
            [LEFT, RIGHT], [y, y], transform=self.fig.transFigure, color=RULE, lw=.65))

    def section(self, title):
        self.text(LEFT, self.y, title, 13, weight="bold")
        self.y -= .024

    def facts(self, rows):
        for label, value in rows:
            self.text(LEFT, self.y, label, 9, MUTED)
            for line in textwrap.wrap(str(value), 65) or [MISSING]:
                self.text(.414, self.y, line)
                self.y -= .018
        self.y -= .012

    def note(self, content):
        for line in textwrap.wrap(content, 105):
            self.text(LEFT, self.y, line, 8.5, MUTED)
            self.y -= .016
        self.y -= .009

    def table(self, headings, rows, columns):
        for x, title in zip(columns, headings):
            self.text(x, self.y, title, 8, MUTED, weight="bold")
        self.line(self.y - .008)
        self.y -= .025
        for row in rows:
            for x, value in zip(columns, row):
                self.text(x, self.y, value, 8.5)
            self.y -= .021
        self.y -= .01


def render(settings, stats, cameras, output):
    project = settings.get("projectName") or "Imagery project"
    xy_unit, z_unit = settings["horizontalUnit"], settings["heightUnit"]
    xy, z = number(settings["horizontalMetresPerUnit"]), number(settings["heightMetresPerUnit"])
    if xy is None or xy <= 0 or z is None or z <= 0:
        raise ValueError("The report requires explicit positive XY and Z unit scales.")

    recon = stats.get("reconstruction_statistics") or {}
    processing = stats.get("processing_statistics") or {}
    overlap = stats.get("overlap") or {}
    gps = stats.get("gps_errors") or {}
    camera_models = stats.get("camera_errors") or {}
    calibration = settings.get("calibration") or {}
    features = stats.get("features_statistics") or {}
    checkpoints = settings.get("checkpointResults") or []
    limits = settings.get("checkpointLimits") or {}
    photo_limits = settings.get("photoAdmissionLimits") or {}
    fit_limits = settings.get("cameraFitLimits") or {}
    camera_fit_review = settings.get("cameraFitReview") or []
    missing_images = settings.get("unregisteredImages") or []
    fitted_gcp = settings.get("fittedGcpCount")
    fitting_control = settings.get("fittingControl") or {}
    camera_reference = ("Imported RTK camera positions held in final adjustment" if settings.get("cameraPositionsLocked") else
                        "RTK camera priors (GPS)" if recon.get("has_gps") is True else MISSING)
    independent_count = settings.get("withheldCheckpointCount")
    supplied = independent_count or len(checkpoints)
    stage_times = settings.get("stageTimes") or []

    def distance(value, vertical=False, digits=3, labeled=True):
        result = number(value)
        scale, unit = (z, z_unit) if vertical else (xy, xy_unit)
        return field(result / scale if result is not None else None, digits, unit if labeled else "")

    def area(value):
        value = number(value)
        return field(value / (xy * xy) if value is not None else None, 1, f"{xy_unit}²", minimum=0)

    def check_status(row):
        horizontal = number(row.get("horizontalErrorMetres"))
        up = number(row.get("residualUpMetres"))
        limit_h = number(limits.get("horizontalMetres"))
        limit_up = number(limits.get("upMetres"))
        if row.get("status") != "scored" or horizontal is None or up is None:
            return "Unscored"
        if limit_h is None or limit_up is None:
            return "Scored"
        return "Within limits" if 0 <= horizontal <= limit_h and abs(up) <= limit_up else "Outside limits"

    state = str(settings.get("state") or "")
    passed = sum(check_status(row) == "Within limits" for row in checkpoints)
    unscored = sum(check_status(row) == "Unscored" for row in checkpoints)
    if supplied:
        status = f"{passed:,} / {supplied:,} met the declared limits" if limits else f"{len(checkpoints):,} / {supplied:,} have results"
        if unscored:
            status += f"; {unscored:,} unscored"
        if state.lower() == "checkpointsfailed":
            status = "Checkpoint validation failed. " + status
        elif state.lower() == "checkpointspassed":
            status = "Checkpoint validation passed. " + status
    else:
        status = "No independent checkpoints supplied"

    page = 0
    with PdfPages(output, metadata={"Title": f"WYLAS Step 1 quality report - {project}", "Creator": "WYLAS GNSS Studio"}) as pdf:
        def sheet(title):
            nonlocal page
            page += 1
            return Sheet(title, project, page)

        cover = sheet("Step 1 quality report")
        cover.section("Reconstruction summary")
        cover.facts([
            ("Registered cameras", fraction(settings.get("cameraCount"), settings.get("expectedCameraCount"))),
            ("Unregistered cameras", field(len(missing_images), 0) if "unregisteredImages" in settings else MISSING),
            ("Reconstructed / initial points", fraction(settings.get("sparsePointCount"), recon.get("initial_points_count"))),
            ("Reconstructed components", field(recon.get("components"), 0, minimum=1)),
            ("Mean image reprojection error", field(settings.get("meanReprojectionErrorPixels"), 2, "px", minimum=0)),
            ("Average track length", field(recon.get("average_track_length"), 2, "images", minimum=0)),
            ("Ground sampling distance estimate", field(number(recon.get("gsd")) / xy if number(recon.get("gsd")) is not None else None,
                4, f"{xy_unit}/px", minimum=1e-12)),
            ("Native camera bounds area estimate", area(processing.get("area"))),
            ("Mean front / side overlap estimate", " / ".join(field(overlap.get(key), 1, "%", minimum=0)
                for key in ("front_overlap_mean", "side_overlap_mean"))),
            ("Studio elapsed time", field(settings.get("wallSeconds"), 2, "s", minimum=0)),
        ])
        cover.section("Project reference")
        cover.facts([
            ("Horizontal grid", settings["horizontalReference"]),
            ("Easting and northing units", unit_name(xy_unit)),
            ("Height reference", settings["heightReference"]),
            ("Height units", unit_name(z_unit)),
        ])
        cover.section("Control and independent checks")
        cover.facts([
            ("Camera position references", camera_reference),
            ("Ground control supplied for fitting", "None" if fitted_gcp == 0 else field(fitted_gcp, 0, minimum=0)),
            ("Independent withheld checkpoints", status),
        ])
        cover.note("Camera-prior residuals measure the internal fit. Independent checkpoints have their own outcome and are withheld from adjustment. Coverage and overlap are estimates from the reconstructed images.")
        if missing_images:
            cover.note("Unregistered image names are listed in the Step 1 review and in this report’s registration appendix.")
        pdf.savefig(cover.fig)

        grid = sheet("Camera grid and references")
        grid.facts([
            ("Declared source image reference", settings.get("imageReference") or MISSING),
            ("Normalized solver reference", settings.get("solverImageReference") or MISSING),
            ("Source coordinate epoch", settings.get("coordinateEpoch") if settings.get("coordinateEpoch") is not None else "Undeclared"),
            ("Sparse reconstruction axes", "Local east, north and up. Solver geometry and source residuals use metres."),
            ("Project horizontal grid", f"{settings.get('horizontalReference') or MISSING} ({xy_unit})"),
            ("Project height reference", f"{settings.get('heightReference') or MISSING} ({z_unit})"),
        ])
        grid.section("Calibrated camera locations in the project grid")
        grid.note("The plot shows camera positions and their grid extent for visual review.")
        if cameras:
            _, eastings, northings, heights = zip(*cameras)
            axes = grid.fig.add_axes([.19, .221, .695, grid.y - .238])
            axes.set_axisbelow(True)
            axes.grid(color="0.88", linewidth=.65)
            axes.scatter(eastings, northings, s=30, marker="o", facecolors="0.24", edgecolors="0.06", linewidths=.65)
            axes.set_aspect("equal", adjustable="datalim")
            axes.margins(.12)
            for axis, values, title in ((axes.xaxis, eastings, "Easting"), (axes.yaxis, northings, "Northing")):
                spread = max(values) - min(values)
                decimals = 2 if spread < 3 else 1 if spread < 25 else 0
                axis.set_major_formatter(FuncFormatter(lambda value, _, digits=decimals: f"{value:,.{digits}f}"))
                axis.set_label_text(f"{title} ({xy_unit})", color=INK, fontsize=9)
            axes.tick_params(labelsize=8, colors=MUTED)
            for spine in axes.spines.values():
                spine.set_color("0.55")
            grid.y = .144
            grid.facts([
                ("Exported camera locations", f"{len(cameras):,}"),
                ("Camera height range", f"{field(min(heights), 2, z_unit)} to {field(max(heights), 2, z_unit)}"),
            ])
        else:
            grid.note("Project-grid camera coordinates are unavailable for this revision.")
        pdf.savefig(grid.fig)

        quality = sheet("Calibration and residuals")
        quality.section("Fit to the camera position priors")
        quality.facts([
            ("Adjusted camera horizontal RMS", distance(calibration.get("horizontalRmsMetres"))),
            ("Adjusted camera up RMS", distance(calibration.get("upRmsMetres"), vertical=True)),
            ("Mean signed east / north", " / ".join(distance(calibration.get(key)) for key in ("meanEastMetres", "meanNorthMetres"))),
            ("Mean signed up", distance(calibration.get("meanUpMetres"), vertical=True)),
            ("Maximum horizontal / absolute up", f"{distance(calibration.get('maximumHorizontalMetres'))} / "
                f"{distance(calibration.get('maximumAbsoluteUpMetres'), vertical=True)}"),
            (f"Native mean 3D GPS residual ({xy_unit})", distance(gps.get("average_error"))),
            ("Camera models / largest focal change", f"{field(calibration.get('cameraModelCount'), 0)} / "
                f"{field(calibration.get('maximumFocalChangePercent'), 2, '%', minimum=0)}"),
        ])
        quality.note(f"East and north values use {xy_unit}. Up values use {z_unit}. The native 3D residual length uses {xy_unit} throughout. See independent checkpoint results for external accuracy measurements.")
        if photo_limits:
            quality.note(f"RTK photo admission limits · horizontal σ {distance(photo_limits.get('maximumHorizontalSigmaMetres'), digits=4)} · vertical σ {distance(photo_limits.get('maximumVerticalSigmaMetres'), vertical=True, digits=4)}.")
        if fit_limits:
            flagged = sum(bool(row.get("warning")) for row in camera_fit_review)
            quality.note(f"Camera fit limits · horizontal {distance(fit_limits.get('horizontalMetres'), digits=4)} · absolute Up {distance(fit_limits.get('upMetres'), vertical=True, digits=4)}. Flagged cameras: {flagged:,}.")
        quality.section("Image observations and features")
        quality.facts([
            ("Track observations", field(recon.get("observations_count"), 0, minimum=0)),
            ("Average track length above two", field(recon.get("average_track_length_over_two"), 2, "images", minimum=0)),
            ("Reprojection diagnostics", " / ".join((field(recon.get("reprojection_error_normalized"), 4, "normalized", minimum=0),
                field(recon.get("reprojection_error_pixels"), 3, "px", minimum=0),
                field(recon.get("reprojection_error_angular"), 6, "rad", minimum=0)))),
        ])
        quality.table(["Features per photo", "Minimum", "Maximum", "Mean", "Median"],
            [(label, *(field(data.get(key), 0, minimum=0) for key in ("min", "max", "mean", "median")))
             for label, data in [("Detected", features.get("detected_features") or {}),
                                 ("Reconstructed", features.get("reconstructed_features") or {})]],
            [LEFT, .39, .52, .65, .78])
        pdf.savefig(quality.fig)

        timing = sheet("Processing and camera models")
        timing.section("Wall time and engine stages")
        timing.facts([
            ("Started", utc(settings.get("startedUtc"))),
            ("Finished", utc(settings.get("finishedUtc"))),
            ("Studio elapsed time", field(settings.get("wallSeconds"), 2, "s", minimum=0)),
            ("Native engine timing total", field((processing.get("steps_times") or {}).get("Total Time"), 2, "s", minimum=0)),
        ])
        if not stage_times:
            stage_times = [{"label": key, "seconds": seconds} for key, seconds in (processing.get("steps_times") or {}).items()
                           if key != "Total Time"]
        timing.table(["Stage", "Elapsed"],
            [(str(row.get("label") or "Unnamed stage")[:66], field(row.get("seconds"), 2, "s", minimum=0))
             for row in stage_times[:12]], [LEFT, .74])
        timing.note("The native timing total and Studio wall time cover different parts of the run.")
        if fitting_control:
            timing.section("Fitting control evidence")
            timing.facts([
                ("GCP source calibration", fitting_control.get("fittingSourceRevision") or MISSING),
                ("Ground control in native statistics", "Reported present" if fitting_control.get("nativeGroundControl") else "Absent from native statistics"),
            ])
        pdf.savefig(timing.fig)

        for i, (name, model) in enumerate(camera_models.items()):
            if i % 2 == 0:
                optics = sheet("Camera model details")
            optics.section(textwrap.shorten(name, width=72, placeholder="..."))
            initial, fitted = model.get("initial_values") or {}, model.get("optimized_values") or {}
            parameters = dict.fromkeys([*initial, *fitted])
            optics.table(["Parameter", "Initial", "Adjusted"],
                [(key, field(initial.get(key), 7), field(fitted.get(key), 7)) for key in list(parameters)[:9]],
                [LEFT, .43, .66])
            if len(parameters) > 9:
                optics.note("Additional camera parameters are retained in the native reconstruction statistics.")
            focal_change = number((model.get("relative_difference") or {}).get("focal"))
            if focal_change is not None:
                optics.note(f"Native relative focal difference {field(focal_change, 2, '%')}.")
            if i % 2 == 1 or i == len(camera_models) - 1:
                pdf.savefig(optics.fig)

        if checkpoints:
            for start in range(0, len(checkpoints), 26):
                check_sheet = sheet("Independent checkpoint details")
                check_sheet.note(f"Checkpoint coordinates were held back from camera fitting. Horizontal limit {distance(limits.get('horizontalMetres'))}. Absolute up limit {distance(limits.get('upMetres'), vertical=True)}.")
                check_sheet.table(["Point", f"East ({xy_unit})", f"North ({xy_unit})", f"Up ({z_unit})", f"H ({xy_unit})", "Result"],
                    [(textwrap.shorten(str(row.get("id") or ""), width=18, placeholder="..."),
                      distance(row.get("residualEastMetres"), labeled=False),
                      distance(row.get("residualNorthMetres"), labeled=False),
                      distance(row.get("residualUpMetres"), vertical=True, labeled=False),
                      distance(row.get("horizontalErrorMetres"), labeled=False),
                      check_status(row)) for row in checkpoints[start:start + 26]],
                    [LEFT, .29, .42, .55, .66, .77])
                pdf.savefig(check_sheet.fig)

        for start in range(0, len(camera_fit_review), 26):
            fit = sheet("Camera fit review")
            fit.note("Flags compare each registered camera with its imported position. The dense input column shows saved decisions or default selections awaiting review.")
            fit.table(["Photo", f"H ({xy_unit})", f"Up ({z_unit})", "Fit flag", "Dense input"],
                [(textwrap.shorten(row["imageName"], width=36, placeholder="..."),
                  distance(row.get("horizontalResidualMetres"), labeled=False),
                  distance(row.get("upResidualMetres"), vertical=True, labeled=False),
                  row.get("warning") or "Within limits", "Included" if row["included"] else "Excluded")
                 for row in camera_fit_review[start:start + 26]], [LEFT, .44, .545, .65, .85])
            pdf.savefig(fit.fig)

        for start in range(0, len(missing_images), 28):
            rejected = sheet("Unregistered images")
            rejected.note("These admitted photos had no camera in the completed sparse reconstruction.")
            rejected.table(["Original photo"],
                [(textwrap.shorten(name, width=98, placeholder="..."),) for name in missing_images[start:start + 28]], [LEFT])
            pdf.savefig(rejected.fig)


if __name__ == "__main__":
    report_input, native_stats, camera_csv, pdf_output = (Path(value) for value in sys.argv[1:])
    with report_input.open(encoding="utf-8-sig") as stream:
        settings = json.load(stream)
    with native_stats.open(encoding="utf-8-sig") as stream:
        stats = json.load(stream)
    render(settings, stats, read_cameras(camera_csv), pdf_output)
