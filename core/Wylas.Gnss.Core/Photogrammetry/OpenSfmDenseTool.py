"""Isolated WYLAS adapter for pinned OpenSfM dense processing and egress."""

import argparse
import hashlib
import json
import math
from pathlib import Path
import struct

import numpy as np
import pyproj

UNITS = {
    "m": (1.0, "metres", 5703),
    "ft": (0.3048, "international feet", 8228),
    "us-ft": (1200.0 / 3937.0, "US survey feet", 6360),
}


def emit(name, value):
    with (Path("engine-logs") / name).open("x", encoding="utf-8") as output:
        json.dump(value, output, indent=2, allow_nan=False)


def horizontal_factor(crs):
    axes = crs.axis_info
    if not crs.is_projected or len(axes) != 2 or [axis.direction for axis in axes] != ["east", "north"]:
        raise ValueError("Use a projected EPSG easting/northing CRS.")
    for value, _, _ in UNITS.values():
        if all(math.isclose(axis.unit_conversion_factor, value, rel_tol=0, abs_tol=1e-12) for axis in axes):
            return value
    raise ValueError("Use a projection with metre, international foot or US survey foot axes.")


class VerticalDelivery:
    def __init__(self, source, unit, grid):
        self.unit = unit
        self.metres_per_unit, unit_name, self.navd_code = UNITS[unit]
        self.grid = grid
        self.grid_sha256 = None
        self.transformer = None
        self.pipeline = None
        self.reference = f"Ellipsoid height ({unit_name})"
        if grid is not None:
            if source != "EPSG:6319":
                raise ValueError("The GEOID18 height operation requires NAD83(2011) ellipsoid coordinates.")
            grid = Path(grid).resolve(strict=True)
            grid_for_proj = grid.as_posix()
            if '"' in grid_for_proj or ',' in grid_for_proj:
                raise ValueError("The verified GEOID18 path contains an unsupported character.")
            self.pipeline = (f'+proj=pipeline +step +proj=unitconvert +xy_in=deg +xy_out=rad '
                             f'+step +inv +proj=vgridshift +grids="{grid_for_proj}" +multiplier=1 '
                             f'+step +proj=unitconvert +xy_in=rad +xy_out=deg')
            self.transformer = pyproj.Transformer.from_pipeline(self.pipeline)
            with grid.open("rb") as stream:
                digest = hashlib.sha256()
                for block in iter(lambda: stream.read(1024 * 1024), b""):
                    digest.update(block)
                self.grid_sha256 = digest.hexdigest()
            self.reference = f"NAVD88 / GEOID18 CONUS ({unit_name})"

    def height(self, lon, lat, ellipsoid):
        if self.transformer is not None:
            _, _, orthometric = self.transformer.transform(lon, lat, ellipsoid, errcheck=True)
            if not np.all(np.isfinite(orthometric)) or np.any(np.abs(orthometric - ellipsoid) > 100):
                raise ValueError("The GEOID18 operation did not return a valid height for every location.")
            return orthometric / self.metres_per_unit
        return ellipsoid / self.metres_per_unit

    def crs(self, horizontal):
        if self.grid is not None:
            vertical = pyproj.CRS.from_epsg(self.navd_code)
            return pyproj.crs.CompoundCRS(f"{horizontal.name} + {vertical.name}", [horizontal, vertical])
        # Preserve the established 2-D header for the default metre ellipsoid case.
        if self.unit == "m":
            return horizontal
        projected = horizontal.to_3d().to_json_dict()
        projected["coordinate_system"]["axis"][2]["unit"] = {
            "type": "LinearUnit", "name": "foot" if self.unit == "ft" else "US survey foot",
            "conversion_factor": self.metres_per_unit,
            "id": {"authority": "EPSG", "code": 9002 if self.unit == "ft" else 9003},
        }
        return pyproj.CRS.from_json_dict(projected)


def projection(source, target, reference):
    base = {"EPSG:4979": 4326, "EPSG:6319": 6318}[source]
    zone = max(1, min(60, int((reference.lon + 180.0) // 6.0) + 1))
    if not target:
        if source == "EPSG:6319":
            nad83_utm = {59: 6328, 60: 6329, **{z: 6329 + z for z in range(1, 20)}}
            if reference.lat < 0 or zone not in nad83_utm:
                raise ValueError("Choose an explicit supported NAD83(2011) metre projection for this location.")
            code = nad83_utm[zone]
        else:
            code = (32600 if reference.lat >= 0 else 32700) + zone
        target = f"EPSG:{code}"

    target_crs = pyproj.CRS.from_user_input(target)
    horizontal_factor(target_crs)
    if target_crs.geodetic_crs.to_epsg() != base:
        raise ValueError("Use a projected EPSG CRS in the declared image datum.")
    west, south, east, north = target_crs.area_of_use.bounds
    longitude_covered = west <= reference.lon <= east if west <= east else reference.lon >= west or reference.lon <= east
    if not longitude_covered or not south <= reference.lat <= north:
        raise ValueError("The reconstruction origin falls outside this projected CRS area of use.")

    # Accept only the map projection from the declared base. There is no datum, epoch or geoid operation here.
    forward = pyproj.Transformer.from_crs(base, target_crs, always_xy=True, allow_ballpark=False)
    return target, target_crs, forward


class ProjectionAxes:
    """Adapt the native helper's geographic latitude/longitude argument order."""

    def __init__(self, forward):
        self.forward = forward

    def transform(self, lat, lon):
        return self.forward.transform(lon, lat, errcheck=True)


def project_cloud_points(origin, transformer, points, vertical):
    lat, lon, height = origin.to_lla(*points.T)
    x, y = transformer.transform(lat, lon)
    return np.column_stack((x, y, vertical.height(lon, lat, height)))


def open_dataset():
    raw = dataset.DataSet(str(Path.cwd()))
    return raw, dataset.UndistortedDataSet(raw, str(Path.cwd() / "undistorted"), io_handler=raw.io_handler)


def probe(source, target, vertical):
    raw = dataset.DataSet(str(Path.cwd()))
    reference = raw.load_reference()
    crs, horizontal, forward = projection(source, target, reference)
    origin_east, origin_north = forward.transform(reference.lon, reference.lat, errcheck=True)
    projected_height = vertical.height(reference.lon, reference.lat, reference.alt)
    available = pydense.DepthmapClusterEstimator
    indices = range(available.num_devices()) if available.is_available() else ()
    devices = [{"index": index, "name": available.device_name(index),
                "memoryBytes": available.device_memory_bytes(index)} for index in indices
               if available.device_is_gpu(index)]
    if not devices or not pydense.GPUDepthmapCleaner.is_available() or not pydense.SVOFuser.is_gpu_available():
        raise RuntimeError("The pinned OpenSfM estimate, cleanup and fusion operations require an available OpenCL GPU.")
    emit("dense-probe.json", {"horizontalCrs": crs, "horizontalMetresPerUnit": horizontal_factor(horizontal),
                             "originEasting": origin_east, "originNorthing": origin_north, "gpuDevices": devices,
                             "originOutputHeight": projected_height, "heightUnit": vertical.unit,
                             "heightReference": vertical.reference, "geoidGridSha256": vertical.grid_sha256})


def check_depthmaps():
    _, data = open_dataset()
    reconstruction, = data.load_undistorted_reconstruction()
    useful = []
    for name in sorted(reconstruction.shots):
        if not data.clean_depthmap_exists(name):
            continue
        depth, _, _, _ = data.load_clean_depthmap(name)
        # OpenSfM can successfully exit after writing only empty depth maps.
        valid = int(np.count_nonzero(np.isfinite(depth) & (depth > 0)))
        if valid:
            useful.append({"shot": name, "pixels": int(depth.size), "validPixels": valid})
    if len(useful) < 2:
        raise RuntimeError("Dense processing did not produce valid cleaned depth for at least two registered views.")
    tested_pixels = sum(view["pixels"] for view in useful)
    accepted_pixels = sum(view["validPixels"] for view in useful)
    emit("dense-depth-validation.json", {"undistortedViews": len(reconstruction.shots), "validDepthViews": useful,
                                         "validPixels": accepted_pixels, "pixelsInPassingViews": tested_pixels,
                                         "validPixelFractionInPassingViews": accepted_pixels / tested_pixels})


def merge(source, target, vertical, raster_only=False):
    raw, data = open_dataset()
    reconstruction, = data.load_undistorted_reconstruction()
    reference = raw.load_reference()
    if (reference.lat, reference.lon, reference.alt) != (
            reconstruction.reference.lat, reconstruction.reference.lon, reconstruction.reference.alt):
        raise ValueError("The undistorted reconstruction and the signed sparse origin disagree.")
    selected, horizontal, forward = projection(source, target, reference)
    if source == "EPSG:6319":
        # The scoped geographic egress uses the selected GRS80 ellipsoid about the recorded numeric origin.
        # Its local difference from the pinned sparse WGS 84-shaped tangent geometry was measured at Step 1.
        geo.WGS84_b = 6378137.0 * (1.0 - 1.0 / 298.257222101)
    axes = ProjectionAxes(forward)

    def construct(crs, inverse=False):
        if crs != selected or not inverse:
            raise ValueError("The dense merge requested a projection outside its fixed output declaration.")
        return axes

    def project_one(point, origin, transformer):
        lat, lon, height = origin.to_lla(*point)
        x, y = transformer.transform(lat, lon)
        return [x, y, vertical.height(lon, lat, height)]

    def project_many(origin, transformer, points):
        return project_cloud_points(origin, transformer, points, vertical)

    # Both paths keep the source datum. Only the cloud path delivers vertical coordinates here.
    geo.construct_proj_transformer = construct
    if raster_only:
        preview = Path(__file__).with_name("ortho_preview.py")
        if preview.is_file():
            import runpy

            runpy.run_path(str(preview))["install_merge"](data, reference, source)
        if not data.config["dsm_enabled"]:
            raise ValueError("The raster revision must enable DSM and orthomosaic generation.")
        hull = data.load_crop_hull() if data.config["dense_crop_to_sfm_hull"] and data.crop_hull_exists() else None
        factor = horizontal_factor(horizontal)
        warp_config = geo.gdal.WarpOptions

        def projected_warp_config(*args, **kwargs):
            # The pinned native call passes local/topocentric metre GSD to a target XY grid.
            if "xRes" in kwargs and "yRes" in kwargs:
                kwargs["xRes"] /= factor
                kwargs["yRes"] /= factor
            return warp_config(*args, **kwargs)

        geo.gdal.WarpOptions = projected_warp_config
        try:
            dense_merge.merge_dsm_ortho_batches(data, data.list_batch_indices("dsm_ortho_batch_", ".npz"),
                                               reconstruction.reference, output_crs=selected, crop_hull=hull)
        finally:
            geo.gdal.WarpOptions = warp_config
    else:
        geo.transform_to_proj = project_one
        geo.transform_points_to_proj = project_many
        if vertical.grid is not None or vertical.unit != "m":
            geo.crs_to_wkt = lambda _: vertical.crs(horizontal).to_wkt()
        dense.run_merge(data, reconstruction, output_crs=selected)


def las_declaration(path):
    with path.open("rb") as file:
        header = file.read(375)
        if len(header) < 227 or header[:4] != b"LASF":
            raise ValueError(f"Missing LAS signature in {path.name}.")
        header_bytes, point_offset, vlrs = struct.unpack_from("<HII", header, 94)
        record_bytes = struct.unpack_from("<H", header, 105)[0]
        legacy_count = struct.unpack_from("<I", header, 107)[0]
        count = (struct.unpack_from("<Q", header, 247)[0] if header_bytes >= 375 else 0) or legacy_count
        scales = np.array(struct.unpack_from("<ddd", header, 131))
        offsets = np.array(struct.unpack_from("<ddd", header, 155))
        if (count <= 0 or record_bytes <= 0 or not np.isfinite(scales).all() or np.any(scales <= 0)
                or not np.isfinite(offsets).all()):
            raise ValueError(f"Invalid LAS count, point format or scales in {path.name}.")
        if path.suffix == ".las" and path.stat().st_size < point_offset + count * record_bytes:
            raise ValueError(f"Truncated LAS point records in {path.name}.")
        file.seek(header_bytes)
        for _ in range(vlrs):
            record = file.read(54)
            if len(record) != 54:
                break
            user = record[2:18].rstrip(b"\x00")
            kind, size = struct.unpack_from("<HH", record, 18)
            if file.tell() + size > point_offset:
                break
            if user == b"LASF_Projection" and kind == 2112:
                return count, scales, offsets, pyproj.CRS.from_wkt(file.read(size).rstrip(b"\x00").decode("utf-8"))
            file.seek(size, 1)
    raise ValueError(f"Missing projected CRS WKT in {path.name}.")


def cloud_statistics(stream, count):
    body_offset = stream.tell()
    row = dense_merge._PLY_ROW_DT
    if count <= 0 or Path(stream.name).stat().st_size != body_offset + count * row.itemsize:
        raise ValueError("The merged PLY has an invalid vertex count or body length.")

    sample = np.frombuffer(stream.read(row.itemsize * min(1024, count)), dtype=row)

    def position_chunks():
        stream.seek(body_offset)
        for rows in iter(lambda: stream.read(row.itemsize * 262_144), b""):
            yield np.frombuffer(rows, dtype=row)["f"][:, :3]

    low = np.full(3, np.inf)
    high = np.full(3, -np.inf)
    for chunk in position_chunks():
        low = np.minimum(low, np.min(chunk, axis=0))
        high = np.maximum(high, np.max(chunk, axis=0))
    if not np.isfinite(low).all() or not np.isfinite(high).all():
        raise ValueError("The merged PLY contains invalid coordinates.")

    span = high[:2] - low[:2]
    area = float(np.prod(span))
    stats = {"minimumLocalEnuMetres": low.tolist(), "maximumLocalEnuMetres": high.tolist(),
             "horizontalBoundingAreaSquareMetres": area, "meanPointsPerBoundingSquareMetre": None}
    if area > 0:
        bins = 64
        weights = np.zeros(bins * bins, dtype=np.int64)
        for chunk in position_chunks():
            cells = ((chunk[:, :2] - low[:2]) * (bins / span)).astype(np.int64).clip(0, bins - 1)
            weights += np.bincount(cells[:, 1] * bins + cells[:, 0], minlength=bins * bins)
        counts = weights[weights > 0]
        cell_area = area / (bins * bins)
        stats.update({"meanPointsPerBoundingSquareMetre": count / area,
                      "coverageGridColumnsAndRows": [bins, bins], "gridCellDimensionsMetres": (span / bins).tolist(),
                      "occupiedCells": len(counts), "occupiedFractionOfBoundingGrid": len(counts) / (bins * bins),
                      "medianPointsPerOccupiedSquareMetre": np.median(counts) / cell_area})
    return sample, stats


def verify_cloud_file(path, count, sample, expected, expected_crs, factors):
    las_count, scale, offset, stored_crs = las_declaration(path)
    if las_count != count or not stored_crs.equals(expected_crs, ignore_axis_order=True):
        raise ValueError(f"The PLY/LAS count or declared coordinate reference differs in {path.name}.")
    reader = pypointcloud.open_reader(str(path))
    chunk = reader.read_chunk(len(sample))
    if chunk is None:
        raise ValueError(f"No point records could be read from {path.name}.")
    points, _, colours, _ = chunk
    if points.shape != expected.shape or colours is None or not np.array_equal(colours, sample["c"][:, :3]):
        raise ValueError(f"The point records or colours disagree in {path.name}.")
    delta = np.max(np.abs(points - expected), axis=0)
    if not np.isfinite(delta).all() or np.any(delta > scale + 0.000001):
        raise ValueError(f"Independent readback found shifted, corrupt or uncoloured points in {path.name}.")
    return {"extension": path.suffix[1:], "maximumSampleDeltaMetres": (delta * factors).tolist(),
            "sampleCount": len(points), "scalesMetres": (scale * factors).tolist(), "offsetsCrsUnits": offset.tolist()}


def check_cloud(source, target, include_laz, vertical):
    raw, data = open_dataset()
    reference = raw.load_reference()
    _, crs, forward = projection(source, target, reference)
    if source == "EPSG:6319":
        geo.WGS84_b = 6378137.0 * (1.0 - 1.0 / 298.257222101)
    ply_path = Path(data.point_cloud_file("fused.ply"))
    with ply_path.open("rb") as stream:
        count = io.read_ply_vertex_count(stream)
        sample, statistics = cloud_statistics(stream, count)
    expected = project_cloud_points(reference, ProjectionAxes(forward), sample["f"][:, :3].astype(np.float64), vertical)
    expected_crs = vertical.crs(crs)
    factors = np.array([horizontal_factor(crs), horizontal_factor(crs), vertical.metres_per_unit])
    exported = []
    for extension in (("las", "laz") if include_laz else ("las",)):
        path = Path(data.point_cloud_file(f"fused.{extension}"))
        exported.append(verify_cloud_file(path, count, sample, expected, expected_crs, factors))
    emit("dense-cloud-validation.json", {"pointCount": count, "horizontalCrs": target,
                                         "verticalCrsWkt": expected_crs.to_wkt(), "heightUnit": vertical.unit,
                                         "heightReference": vertical.reference, "geoidGridSha256": vertical.grid_sha256,
                                         "verticalPipeline": vertical.pipeline, "projVersion": pyproj.proj_version_str,
                                         "localCloudStatistics": statistics, "pointClouds": exported})


def write_cloud_tile(stream, paths, count, reference, axes, offset, crs_wkt):
    header = pypointcloud.PointCloudHeader()
    header.point_count = count
    header.has_normals = True
    header.has_colors = True
    header.has_labels = True
    header.crs_wkt = crs_wkt
    header.offset = offset
    writers = [pypointcloud.open_writer(str(path), header) for path in paths]
    layout = dense_merge._PLY_ROW_DT
    remaining = count
    while remaining:
        size = min(262_144, remaining)
        rows = np.frombuffer(stream.read(size * layout.itemsize), dtype=layout)
        if len(rows) != size or not np.isfinite(rows["f"]).all():
            raise ValueError(f"Invalid fusion tile records in {Path(stream.name).name}.")
        native = rows["f"][:, :3].astype(np.float64)
        normals = np.ascontiguousarray(rows["f"][:, 3:])
        points, normals = geo.transform_points_normals_to_proj(reference, axes, native, normals)
        if not np.isfinite(points).all() or not np.isfinite(normals).all():
            raise ValueError(f"Projecting {Path(stream.name).name} produced non-finite coordinates or normals.")
        normals = np.ascontiguousarray(normals, dtype=np.float32)
        colours = np.ascontiguousarray(rows["c"][:, :3])
        labels = np.ascontiguousarray(rows["c"][:, 3])
        for writer in writers:
            writer.write_chunk(points, normals=normals, colors=colours, labels=labels)
        remaining -= size
    for writer in writers:
        writer.finalize()


def cloud_tiles(source, target, include_laz, vertical, *, verify):
    raw, data = open_dataset()
    reference = raw.load_reference()
    reconstruction, = data.load_undistorted_reconstruction()
    if (reference.lat, reference.lon, reference.alt) != (
            reconstruction.reference.lat, reconstruction.reference.lon, reconstruction.reference.alt):
        raise ValueError("The undistorted reconstruction and the signed sparse origin disagree.")
    if data.config["dsm_enabled"] and data.config["dense_crop_to_sfm_hull"] and data.crop_hull_exists():
        raise ValueError("Separate Step 2 cloud export requires the dense fusion configuration without the raster crop.")
    _, crs, forward = projection(source, target, reference)
    if source == "EPSG:6319":
        geo.WGS84_b = 6378137.0 * (1.0 - 1.0 / 298.257222101)
    axes = ProjectionAxes(forward)
    geo.transform_points_to_proj = lambda origin, transformer, points: project_cloud_points(origin, transformer, points, vertical)
    grid_origin = project_cloud_points(reference, axes, np.zeros((1, 3)), vertical)
    offset = np.floor(grid_origin[0]).tolist()
    output_crs = vertical.crs(crs)
    wkt = output_crs.to_wkt() if vertical.grid is not None or vertical.unit != "m" else geo.crs_to_wkt(target)
    factors = np.array([horizontal_factor(crs), horizontal_factor(crs), vertical.metres_per_unit])
    tile_dir = Path(data.point_cloud_file("las-tiles"))
    if not verify:
        tile_dir.mkdir()
    tiles = []
    point_count = 0
    layout = dense_merge._PLY_ROW_DT
    for batch in data.list_batch_indices("fused_batch_", ".ply"):
        stem = f"fused_batch_{batch:04d}"
        batch_path = Path(data.point_cloud_file(stem + ".ply"))
        with batch_path.open("rb") as stream:
            count = io.read_ply_vertex_count(stream)
            if count < 0 or batch_path.stat().st_size != stream.tell() + count * layout.itemsize:
                raise ValueError(f"Invalid vertex count or body length in {batch_path.name}.")
            if count == 0:
                continue
            extensions = ("las", "laz") if include_laz else ("las",)
            paths = [tile_dir / f"{stem}.{extension}" for extension in extensions]
            if verify:
                sample = np.frombuffer(stream.read(min(count, 1024) * layout.itemsize), dtype=layout)
                expected = project_cloud_points(reference, axes, sample["f"][:, :3].astype(np.float64), vertical)
                reviewed = []
                for path in paths:
                    checked = verify_cloud_file(path, count, sample, expected, output_crs, factors)
                    checked["relativePath"] = path.relative_to(Path.cwd()).as_posix()
                    reviewed.append(checked)
                tiles.append({"batchIndex": batch, "pointCount": count, "pointClouds": reviewed})
            else:
                write_cloud_tile(stream, paths, count, reference, axes, offset, wkt)
        point_count += count
    if point_count == 0:
        raise ValueError("The retained fusion batches did not contain any points for cloud tiles.")
    if verify:
        emit("dense-cloud-validation.json", {"pointCount": point_count, "horizontalCrs": target,
                                             "verticalCrsWkt": output_crs.to_wkt(), "heightUnit": vertical.unit,
                                             "heightReference": vertical.reference, "geoidGridSha256": vertical.grid_sha256,
                                             "verticalPipeline": vertical.pipeline, "projVersion": pyproj.proj_version_str,
                                             "localCloudStatistics": {}, "tiles": tiles})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("probe", "depth-check", "merge", "raster-merge", "cloud-check", "cloud-tiles", "cloud-tiles-check"))
    parser.add_argument("source", nargs="?", choices=("EPSG:4979", "EPSG:6319"))
    parser.add_argument("target", nargs="?", default="")
    parser.add_argument("--laz", action="store_true")
    parser.add_argument("--height-unit", choices=tuple(UNITS), default="m")
    parser.add_argument("--geoid-grid", type=Path)
    args = parser.parse_args()
    pyproj.network.set_network_enabled(False)
    vertical = VerticalDelivery(args.source, args.height_unit, args.geoid_grid)
    if args.command == "probe":
        probe(args.source, args.target, vertical)
    elif args.command == "depth-check":
        check_depthmaps()
    elif args.command in ("merge", "raster-merge"):
        merge(args.source, args.target, vertical, raster_only=args.command == "raster-merge")
    elif args.command in ("cloud-tiles", "cloud-tiles-check"):
        cloud_tiles(args.source, args.target, args.laz, vertical, verify=args.command == "cloud-tiles-check")
    else:
        check_cloud(args.source, args.target, args.laz, vertical)


if __name__ == "__main__":
    from opensfm import dataset, dense, geo, io, pydense, pypointcloud
    from opensfm.dense import merge as dense_merge

    main()
