"""Draw the Studio timing and workstation report from retained run receipts."""

from datetime import datetime, timezone
import json
import os
from pathlib import Path
import sys
import textwrap

native_dlls = os.add_dll_directory(str(Path(sys.prefix) / "Library" / "bin"))
from matplotlib.figure import Figure


def opencl_devices():
    try:
        from opensfm import pydense
        adapter = pydense.DepthmapClusterEstimator
        if adapter.is_available():
            return [f"{adapter.device_name(i)} ({adapter.device_memory_bytes(i) / 2**30:.1f} GiB)"
                    for i in range(adapter.num_devices()) if adapter.device_is_gpu(i)]
    except (ImportError, OSError, RuntimeError):
        return []
    return []


def utc(value):
    return datetime.fromisoformat(value).astimezone(timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC")


def render(snapshot, receipt, output):
    titles = {1: "Initial reconstruction", 2: "Dense point cloud", 3: "DSM and orthomosaic"}
    fig = Figure(figsize=(8.5, 11), facecolor="white")
    ink, muted, accent = "#192c38", "#4d6470", "#14576b"

    def text(x, y, value, size=10, color=ink, **kwargs):
        fig.text(x, y, value, fontsize=size, color=color, parse_math=False, **kwargs)

    def fact(y, label, value):
        text(.08, y, label, color=muted)
        for line in textwrap.wrap(str(value), 64) or ["Unavailable"]:
            text(.31, y, line)
            y -= .023
        return y - .006

    text(.08, .946, "WYLAS GNSS Studio", 13, accent, weight="bold")
    text(.08, .9, f"Step {snapshot['stage']}  |  {titles[snapshot['stage']]}", 23, weight="bold")
    text(.08, .86, "Processing elapsed time", 11, muted)
    text(.08, .816, f"{snapshot['wallSeconds']:.2f} s", 28, weight="bold")
    text(.52, .851, "Started  " + utc(snapshot["startedUtc"]), 10, muted)
    text(.52, .822, "Finished  " + utc(snapshot["finishedUtc"]), 10, muted)
    text(.08, .784, "Elapsed time includes processing and export up to this report.", 9, muted)
    text(.08, .731, "Engine stages", 15, accent, weight="bold")
    y = .696
    for row in receipt.get("stages", ()):
        text(.08, y, row["stage"].replace("_", " ").replace("-", " ").capitalize())
        text(.89, y, f"{row['elapsedSeconds']:.2f} s", horizontalalignment="right")
        y -= .025
    text(.08, y - .033, "Workstation", 15, accent, weight="bold")
    specs = snapshot["workstation"]
    y = fact(y - .062, "Processor", specs.get("processor") or "Unavailable")
    y = fact(y, "Logical processors", specs["logicalProcessors"])
    ram = specs.get("totalRamGiB")
    y = fact(y, "System memory", f"{ram:.1f} GiB" if ram is not None else "Unavailable")
    y = fact(y, "Operating system", f"{specs['os']} {specs['architecture']}")
    devices = opencl_devices()
    shown = "; ".join(devices[:2])
    if len(devices) > 2:
        shown += f"; {len(devices) - 2} additional device(s)"
    y = fact(y, "Detected OpenCL GPU", shown or "Unavailable")
    limits = snapshot.get("resources") or {}
    settings = {"maximumCpuThreads": "logical processors", "maximumRamGiB": "GiB committed RAM",
                "maximumGpuImageDimension": "px GPU image cap", "gpuDepthJobsPerDevice": "depth jobs per GPU",
                "gpuOrthoCachePercent": "% GPU ortho cache"}
    selected = [f"{limits[name]} {unit}" for name, unit in settings.items() if limits.get(name) is not None]
    fact(y, "Requested limits", "; ".join(selected) or "Engine defaults")
    text(.08, .045, "Timing and hardware evidence for this run", 9, muted)
    fig.savefig(output, format="pdf", metadata={"Title": "WYLAS Studio processing report"})


if __name__ == "__main__":
    settings, timing, output_file = (Path(item) for item in sys.argv[1:])
    render(json.loads(settings.read_text(encoding="utf-8")), json.loads(timing.read_text(encoding="utf-8")), output_file)
