"""Score held-out geographic ellipsoid checkpoints against an installed OpenSfM sparse solution."""

import argparse
from contextlib import nullcontext
import hashlib
import itertools
import json
import math
import os
from pathlib import Path
import shutil
import sys


BERLIN_SOURCE = (
    "https://github.com/OpenSfM/OpenSfM/tree/"
    "dfa8f1cd692161831f3649f1d17700534ca8c951/data/berlin"
)
BERLIN_INPUTS = {
    "ground_control_points.json": "6d49272cb75928145a6229f2ade3d06980419beffb63f2dac08482bc8b444ca3",
    "images/01.jpg": "4b3fbfb5d2bda883f7e971535fb71ecb7b45c8fcda35606c6d856e1fb923ffce",
    "images/02.jpg": "d21b2fd5a3b41b9f244a6317400a8e4a44609dd318213598c2e894f9ead9141a",
    "images/03.jpg": "afec918e18fcf5ec6a66c5e3b2185117d3a04b583c31e8a1371f195a38b45501",
    "masks/01.jpg.png": "8e20340f016f97d87960f363f71d399b723f1f3adaa4cd46570e73a3d08329b0",
    "masks/02.jpg.png": "b2949261d0f465a6b05a252da3946c9876f2246d3b597225e9fdd5c152b1a8da",
    "masks/03.jpg.png": "e3cb710a9c7fed4fcecaf4c6b90fce212482d11c81c1e36c51224d6d3390ff6c",
}


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def read_json(path):
    with path.open("r", encoding="utf-8-sig") as stream:
        return json.load(stream)


def write_new_json(path, value):
    with path.open("x", encoding="utf-8", newline="\n") as stream:
        json.dump(value, stream, indent=2, allow_nan=False)
        stream.write("\n")


def stage_berlin(source, destination):
    """Freeze ID 0 before any solver command and stage copies of public inputs."""
    source = source.resolve(strict=True)
    destination = destination.resolve()
    if destination.is_relative_to(source):
        raise ValueError("The Berlin staging directory must be outside the source tree.")
    for filename, expected in BERLIN_INPUTS.items():
        if sha256(source / filename) != expected:
            raise ValueError(f"Berlin fixture hash mismatch for {filename}.")

    controls = read_json(source / "ground_control_points.json")
    held = [point for point in controls["points"] if point["id"] == "0"]
    if len(held) != 1:
        raise ValueError("The pinned fixture must contain one occurrence of point 0.")
    fit = [point for point in controls["points"] if point["id"] != "0"]
    for point in fit:
        point["role"] = "gcp"
    held[0]["role"] = "checkpoint"

    destination.mkdir(parents=True, exist_ok=False)
    run = destination / "dataset"
    (run / "images").mkdir(parents=True)
    (run / "masks").mkdir()
    for filename, expected in BERLIN_INPUTS.items():
        if filename != "ground_control_points.json":
            shutil.copyfile(source / filename, run / filename)
            if sha256(run / filename) != expected:
                raise ValueError(f"Staged Berlin fixture hash mismatch for {filename}.")
    write_new_json(
        destination / "checkpoints.json",
        {
            "crs": "EPSG:4979",
            "provenance": {
                "source": BERLIN_SOURCE,
                "sourceControlSha256": BERLIN_INPUTS["ground_control_points.json"],
                "referenceQuality": "Public fixture control with unspecified measurement provenance",
                "holdoutSelection": "ID 0, the coordinate-bearing point with two marked photographs",
            },
            "points": held,
        },
    )
    write_new_json(run / "ground_control_points.json", {"crs": "EPSG:4979", "points": fit})


def finite_number(value):
    if not isinstance(value, (int, float)) or isinstance(value, bool):
        return False
    try:
        return math.isfinite(value)
    except OverflowError:
        return False


def geographic_position(position):
    if not isinstance(position, dict):
        raise ValueError("Missing reference latitude, longitude, or ellipsoid height.")
    lat, lon, altitude = (position.get(key) for key in ("latitude", "longitude", "altitude"))
    if not all(map(finite_number, (lat, lon, altitude))) or abs(lat) > 90 or abs(lon) > 180:
        raise ValueError("Invalid reference latitude, longitude, or ellipsoid height.")
    return lat, lon, altitude


def read_checkpoint_points(document, crs="EPSG:4979"):
    if not isinstance(document, dict) or document.get("crs") != crs:
        raise ValueError(f"Declare {crs} with ellipsoidal heights in metres.")
    points = document.get("points")
    if not isinstance(points, list) or not points:
        raise ValueError("Supply at least one checkpoint point.")
    ids = set()
    for point in points:
        if not isinstance(point, dict) or not isinstance(point.get("id"), str) or not point["id"].strip():
            raise ValueError("Every checkpoint needs a stable nonempty string ID.")
        if point["id"] in ids:
            raise ValueError("Checkpoint IDs must be unique.")
        ids.add(point["id"])
    return points, ids


def fitting_control_hash(run, checkpoint_ids):
    if (run / "gcp_list.txt").exists():
        raise ValueError("Use role-aware JSON controls to verify that checkpoints were kept out of fitting.")
    control_file = run / "ground_control_points.json"
    if not control_file.exists():
        return None
    document = read_json(control_file)
    if not isinstance(document, dict) or not isinstance(document.get("points"), list):
        raise ValueError("The fitting controls must declare a JSON point list.")
    for point in document["points"]:
        if (not isinstance(point, dict) or not isinstance(point.get("id"), str)
                or point.get("role", "gcp") != "gcp" or point["id"] in checkpoint_ids):
            raise ValueError("The fitting dataset contains a checkpoint, overlapping point ID, or invalid control.")
    return sha256(control_file)


def observations_for_point(point, shots, np):
    observations = point.get("observations")
    if not isinstance(observations, list):
        raise ValueError("Checkpoint lacks an image observation list.")
    names = set()
    usable = []
    unavailable = []
    for observation in observations:
        if not isinstance(observation, dict) or not isinstance(observation.get("shot_id"), str):
            raise ValueError("Checkpoint observation lacks an image ID.")
        name = observation["shot_id"]
        if name in names:
            raise ValueError(f"Checkpoint has multiple observations on image {name}.")
        names.add(name)
        coordinates = observation.get("projection")
        if not isinstance(coordinates, list) or len(coordinates) != 2 or not all(map(finite_number, coordinates)):
            raise ValueError(f"Invalid normalized projection on image {name}.")
        if name not in shots:
            unavailable.append(name)
            continue
        shot = shots[name]
        dimensions = np.array([shot.camera.width, shot.camera.height], dtype=float)
        if min(dimensions) <= 0 or np.any(np.abs(coordinates) > dimensions / (2 * max(dimensions))):
            raise ValueError(f"Checkpoint projection lies outside image {name}.")
        center = shot.pose.get_origin()
        bearing = shot.pose.get_rotation_matrix().T @ shot.camera.pixel_bearing(np.array(coordinates))
        length = np.linalg.norm(bearing)
        if not np.all(np.isfinite(center)) or not np.isfinite(length) or length == 0:
            raise ValueError(f"Invalid reconstructed camera ray for image {name}.")
        usable.append((shot, np.array(coordinates), center, bearing / length))
    return usable, unavailable


def intersect(usable, np):
    """Least-squares intersection using perpendicular distances to adjusted camera rays."""
    directions = [entry[3] for entry in usable]
    angles = [
        math.degrees(math.atan2(np.linalg.norm(np.cross(first, second)), abs(first @ second)))
        for first, second in itertools.combinations(directions, 2)
    ]
    if max(angles) < 1:
        raise ValueError("No pair of checkpoint rays crosses at the 1 degree minimum.")
    projections = [np.eye(3) - np.outer(direction, direction) for direction in directions]
    origin = np.mean([entry[2] for entry in usable], axis=0)
    system = np.vstack(projections)
    right = np.concatenate([projection @ (entry[2] - origin) for projection, entry in zip(projections, usable)])
    position, _, rank, _ = np.linalg.lstsq(system, right, rcond=None)
    position += origin
    if rank != 3 or not np.all(np.isfinite(position)):
        raise ValueError("The checkpoint rays do not resolve a finite 3D intersection.")
    if any((position - entry[2]) @ entry[3] < 0.001 for entry in usable):
        raise ValueError("The checkpoint intersection lies behind or too close to a camera.")
    return position, max(angles)


def score_point(point, shots, reference_enu, np):
    observations = point.get("observations")
    result = {
        "id": point["id"],
        "status": "unscored",
        "reason": None,
        "expectedObservationCount": len(observations) if isinstance(observations, list) else None,
        "registeredObservationCount": None,
        "unregisteredImages": [],
        "referenceEnuMetres": None,
        "triangulatedEnuMetres": None,
        "residualEastMetres": None,
        "residualNorthMetres": None,
        "residualUpMetres": None,
        "horizontalErrorMetres": None,
        "verticalErrorMetres": None,
        "error3dMetres": None,
        "reprojectionRmsPixels": None,
        "maximumRayCrossingAngleDegrees": None,
    }
    try:
        if point.get("role") != "checkpoint":
            raise ValueError("Point role must explicitly be checkpoint.")
        target = reference_enu(geographic_position(point.get("position")))
        if not np.all(np.isfinite(target)):
            raise ValueError("The checkpoint reference did not transform into a finite local coordinate.")
        result["referenceEnuMetres"] = target.tolist()
        usable, unavailable = observations_for_point(point, shots, np)
        result["registeredObservationCount"] = len(usable)
        result["unregisteredImages"] = unavailable
        if len(usable) < 2:
            raise ValueError("Checkpoint needs observations on two distinct registered images.")

        position, angle = intersect(usable, np)
        image_errors_squared = []
        for shot, observed, _, _ in usable:
            normalized = shot.camera.project(shot.pose.transform(position))
            pixel_error = (normalized - observed) * max(shot.camera.width, shot.camera.height)
            image_errors_squared.append(pixel_error @ pixel_error)
        rms = float(np.sqrt(np.mean(image_errors_squared)))
        if not math.isfinite(rms):
            raise ValueError("Checkpoint reprojection is nonfinite.")
        east, north, up = map(float, position - target)
        result.update(
            status="scored", triangulatedEnuMetres=position.tolist(),
            residualEastMetres=east, residualNorthMetres=north, residualUpMetres=up,
            horizontalErrorMetres=math.hypot(east, north), verticalErrorMetres=abs(up),
            error3dMetres=math.hypot(east, north, up),
            reprojectionRmsPixels=rms, maximumRayCrossingAngleDegrees=angle,
        )
    except (ValueError, RuntimeError, np.linalg.LinAlgError) as error:
        result["reason"] = str(error)
    return result


def score(run, checkpoints, output, *, coordinate_reference_system="EPSG:4979"):
    run = run.resolve(strict=True)
    checkpoints = checkpoints.resolve(strict=True)
    if checkpoints.is_relative_to(run):
        raise ValueError("The checkpoint file must be outside the engine fitting dataset.")
    frozen_checkpoints = checkpoints.read_bytes()
    expected, ids = read_checkpoint_points(json.loads(frozen_checkpoints), coordinate_reference_system)
    fit_hash = fitting_control_hash(run, ids)
    reconstruction_file = run / "reconstruction.json"
    reference_file = run / "reference_lla.json"
    components = read_json(reconstruction_file)
    if not isinstance(components, list) or len(components) != 1 or not isinstance(components[0], dict):
        raise ValueError("Checkpoint scoring requires one connected reconstruction component.")
    model = components[0]
    reference = geographic_position(read_json(reference_file))
    if "reference_lla" in model and geographic_position(model["reference_lla"]) != reference:
        raise ValueError("The reconstruction and dataset disagree on the local reference position.")

    os.environ["PROJ_NETWORK"] = "OFF"
    prefix = Path(sys.prefix).resolve()
    library_bin = prefix / "Library" / "bin"
    dlls = os.add_dll_directory(str(library_bin)) if os.name == "nt" and library_bin.is_dir() else nullcontext()
    with dlls:
        import numpy as np
        import opensfm
        from opensfm import io
        from pyproj import Transformer, network

        if not Path(opensfm.__file__).resolve(strict=True).is_relative_to(prefix):
            raise ValueError("OpenSfM must come from the selected private Python environment.")
        network.set_network_enabled(False)

        # Sparse scene points are unnecessary for checkpoint intersection.
        model.pop("points", None)
        reconstruction = io.reconstruction_from_json(model)
        shots = reconstruction.shots
        geocentric = {"EPSG:4979": "EPSG:4978", "EPSG:6319": "EPSG:6317"}[coordinate_reference_system]
        to_ecef = Transformer.from_crs(coordinate_reference_system, geocentric, always_xy=True)
        lat0, lon0, altitude0 = reference
        reference_ecef = np.array(to_ecef.transform(lon0, lat0, altitude0, errcheck=True))
        lat, lon = map(math.radians, (lat0, lon0))
        slat, clat, slon, clon = math.sin(lat), math.cos(lat), math.sin(lon), math.cos(lon)
        ecef_to_enu = np.array([
            [-slon, clon, 0],
            [-slat * clon, -slat * slon, clat],
            [clat * clon, clat * slon, slat],
        ])

        def reference_enu(position):
            latitude, longitude, altitude = position
            ecef = np.array(to_ecef.transform(longitude, latitude, altitude, errcheck=True))
            return ecef_to_enu @ (ecef - reference_ecef)

        results = [score_point(point, shots, reference_enu, np) for point in expected]

    scored = sum(result["status"] == "scored" for result in results)
    write_new_json(output, {
        "schemaVersion": 1,
        "coordinateReferenceSystem": coordinate_reference_system,
        "residualUnits": "metres",
        "residualFrame": "East, north, up at reconstruction reference_lla.json",
        "residualSign": "triangulated minus withheld reference",
        "expectedCount": len(results),
        "scoredCount": scored,
        "unscoredCount": len(results) - scored,
        "checkpointInputSha256": hashlib.sha256(frozen_checkpoints).hexdigest(),
        "fittingControlSha256": fit_hash,
        "referenceSha256": sha256(reference_file),
        "reconstructionSha256": sha256(reconstruction_file),
        "checkpoints": results,
    })


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    scoring = commands.add_parser("score")
    scoring.add_argument("run", type=Path)
    scoring.add_argument("--checkpoints", type=Path, required=True)
    scoring.add_argument("--output", type=Path, required=True)
    scoring.add_argument("--crs", choices=("EPSG:4979", "EPSG:6319"), default="EPSG:4979")
    staging = commands.add_parser("stage")
    staging.add_argument("berlin", type=Path)
    staging.add_argument("destination", type=Path)
    arguments = parser.parse_args()
    try:
        if arguments.command == "score":
            score(arguments.run, arguments.checkpoints, arguments.output, coordinate_reference_system=arguments.crs)
        else:
            stage_berlin(arguments.berlin, arguments.destination)
    except (OSError, ValueError, RuntimeError) as error:
        parser.exit(1, f"OpenSfM checkpoint evaluation failed. {error}\n")


if __name__ == "__main__":
    main()
