"""Refit a native sparse model with the original RTK camera position held."""

import hashlib
import json
import shutil
import sys
from pathlib import Path

import numpy as np
from opensfm import dataset, pysfm, reconstruction
from scipy.spatial.transform import Rotation


def digest(path):
    # The bundled interpreter is Python 3.10.
    sha = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            sha.update(block)
    return sha.hexdigest()


def main(directory):
    if any((directory / name).exists() for name in ("ground_control_points.json", "gcp_list.txt")):
        raise ValueError("The camera geolocation lock uses camera priors. Fit ground control in a separate adjustment.")
    inputs = ["config.yaml", "tracks.csv", "reference_lla.json", "exif_overrides.json"]
    hashes = {name: digest(directory / name) for name in inputs}
    data = dataset.DataSet(str(directory))
    config = dict(data.config, optimize_camera_parameters=False, wylas_research_exact_camera_centres=True)
    if (not config["bundle_use_gps"] or config["bundle_use_gcp"] or config["bundle_compensate_gps_bias"] or
            config["optimize_rig_parameters"]):
        raise ValueError("The lock requires measured GPS priors, identity rigs, and no fitted coordinate bias.")

    final = directory / "reconstruction.json"
    seed = directory / "pre-lock-reconstruction.json"
    candidate = directory / "exact-camera-position-candidate.json"
    shutil.copyfile(final, seed)
    model, = data.load_reconstruction(seed.name)
    model.add_correspondences_from_tracks_manager(data.load_tracks_manager())
    report = reconstruction.bundle(model, data.load_camera_models(), data.load_rig_cameras(), [], 0, config)
    if not report["is_solution_usable"]:
        raise ValueError("The exact camera position bundle did not return a usable solution.")
    data.save_reconstruction([model], candidate.name)

    before, = json.loads(seed.read_bytes())
    after, = json.loads(candidate.read_bytes())
    if (before["cameras"] != after["cameras"] or before["shots"].keys() != after["shots"].keys() or
            before["points"].keys() != after["points"].keys() or before["reference_lla"] != after["reference_lla"]):
        raise ValueError("The locked bundle changed the frozen intrinsics, reference, or reconstructed roster.")
    differences = []
    for name, shot in after["shots"].items():
        original = before["shots"][name]
        if any(shot[key] != original[key] for key in ("gps_position", "gps_accuracy")):
            raise ValueError("The locked bundle changed a staged GPS position or uncertainty.")
        position = Rotation.from_rotvec(shot["rotation"]).inv().apply(-np.asarray(shot["translation"]))
        differences.append(position - original["gps_position"])
    offsets = np.asarray(differences)
    max_3d = float(np.linalg.norm(offsets, axis=1).max())
    if not np.isfinite(offsets).all() or max_3d >= 1e-6:
        raise ValueError("A saved camera centre missed its original RTK position by one micrometre or more.")
    if any(digest(directory / name) != hashes[name] for name in inputs):
        raise ValueError("A frozen input changed during the locked bundle.")

    evidence = {"heldAxes": ["east", "north", "up"], "adjusted": ["camera rotations", "landmarks"],
                "registered": len(offsets), "maximum3dOffsetMetres": max_3d,
                "fittingControlCount": 0, "seedSha256": digest(seed), "reconstructionSha256": digest(candidate),
                "moduleSha256": digest(Path(pysfm.__file__)), "frozenInputSha256": hashes, "nativeReport": report}
    with (directory / "exact-camera-position-lock.json").open("x", encoding="utf-8") as stream:
        json.dump(evidence, stream, indent=2, allow_nan=False)
    candidate.replace(final)


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(strict=True))
