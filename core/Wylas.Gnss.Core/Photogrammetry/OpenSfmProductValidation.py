"""Verify merged rasters or georeference and verify separate fusion tiles.

Both paths check the exported CRS, height metadata and coverage from the
GeoTIFFs. Optional resampling changes only the delivery grid.
"""

import argparse
import json
import math
import os
import runpy
import sys
from pathlib import Path

if os.name == "nt":
    dll_directory = os.add_dll_directory(str(Path(sys.prefix) / "Library" / "bin"))

import numpy as np
import pyproj
from osgeo import gdal, osr

HEIGHT_REFERENCE = "Ellipsoid height (metres)"


def spatial_reference(code):
    reference = osr.SpatialReference()
    if reference.SetFromUserInput(code) != 0:
        raise ValueError("The declared raster coordinate reference is not supported.")
    reference.SetAxisMappingStrategy(osr.OAMS_TRADITIONAL_GIS_ORDER)
    return reference


def grid(data, reference):
    recorded = data.GetSpatialRef()
    if recorded is None:
        raise ValueError("The raster has no CRS.")
    recorded.SetAxisMappingStrategy(osr.OAMS_TRADITIONAL_GIS_ORDER)
    if not recorded.IsSame(reference):
        raise ValueError("The raster CRS disagrees with the resolved project CRS.")
    transform = data.GetGeoTransform(can_return_null=True)
    if (transform is None or not all(math.isfinite(value) for value in transform)
            or transform[1] <= 0 or transform[5] >= 0 or transform[2] != 0 or transform[4] != 0
            or not math.isclose(transform[1], -transform[5], rel_tol=1e-9)):
        raise ValueError("Expected a north-up raster with square grid pixels.")
    if data.RasterXSize <= 0 or data.RasterYSize <= 0:
        raise ValueError("The raster grid is empty.")
    return data.RasterXSize, data.RasterYSize, transform


def inspect_pair(dsm, ortho, reference, dsm_reference=None):
    applied_grid = grid(dsm, dsm_reference or reference)
    if grid(ortho, reference) != applied_grid:
        raise ValueError("DSM and orthomosaic grids do not agree.")
    if dsm.RasterCount != 1 or dsm.GetRasterBand(1).DataType not in (gdal.GDT_Float32, gdal.GDT_Float64):
        raise ValueError("Expected a one-band floating-point DSM.")
    dsm_band = dsm.GetRasterBand(1)
    nodata = dsm_band.GetNoDataValue()
    if nodata is None or not math.isfinite(nodata):
        raise ValueError("The DSM has no finite NoData marker.")
    if ortho.RasterCount != 4 or any(ortho.GetRasterBand(band).DataType != gdal.GDT_Byte for band in range(1, 5)):
        raise ValueError("Expected an RGBA byte orthomosaic.")
    channels = tuple(ortho.GetRasterBand(band).GetColorInterpretation() for band in range(1, 5))
    if channels != (gdal.GCI_RedBand, gdal.GCI_GreenBand, gdal.GCI_BlueBand, gdal.GCI_AlphaBand):
        raise ValueError("The orthomosaic color channel or coverage definitions are invalid.")
    return applied_grid, nodata


def check_cells(dsm, ortho, width, height, nodata):
    depth = dsm.GetRasterBand(1)
    alpha = ortho.GetRasterBand(4)
    ground_count = image_count = overlap_count = 0
    min_height, max_height = math.inf, -math.inf
    # A bounded slab leaves Python/GDAL memory independent of raster height.
    block_height = max(1, min(128, 262144 // width))
    for y in range(0, height, block_height):
        rows = min(block_height, height - y)
        values = depth.ReadAsArray(0, y, width, rows)
        valid_surface = values != nodata
        real_image = alpha.ReadAsArray(0, y, width, rows) > 0
        real_surface = values[valid_surface]
        if not np.all(np.isfinite(real_surface)):
            raise ValueError("The DSM contains nonfinite elevations outside NoData.")
        if real_surface.size:
            min_height = min(min_height, float(np.min(real_surface)))
            max_height = max(max_height, float(np.max(real_surface)))
        ground_count += int(real_surface.size)
        image_count += int(np.count_nonzero(real_image))
        overlap_count += int(np.count_nonzero(valid_surface & real_image))
    if ground_count <= 0 or image_count <= 0 or overlap_count <= 0:
        raise ValueError("The DSM and orthomosaic have no shared valid coverage.")
    return ground_count, image_count, overlap_count, min_height, max_height


def convert_surface_heights(dsm, horizontal, width, height, transform, nodata, vertical):
    if vertical.transformer is None and vertical.unit == "m":
        return
    base = horizontal.geodetic_crs
    inverse = pyproj.Transformer.from_crs(horizontal, base, always_xy=True, allow_ballpark=False)
    band = dsm.GetRasterBand(1)
    block_height = max(1, min(128, 262144 // width))
    for y in range(0, height, block_height):
        rows = min(block_height, height - y)
        values = band.ReadAsArray(0, y, width, rows)
        row, col = np.nonzero(values != nodata)
        if not row.size:
            continue
        x_grid = transform[0] + (col + 0.5) * transform[1]
        y_grid = transform[3] + (y + row + 0.5) * transform[5]
        lon, lat = inverse.transform(x_grid, y_grid, errcheck=True)
        heights = vertical.height(lon, lat, values[row, col].astype(np.float64)).astype(values.dtype)
        if not np.all(np.isfinite(heights)) or np.any(heights == nodata):
            raise ValueError("A delivered height cannot be represented separately from DSM NoData.")
        values[row, col] = heights
        band.WriteArray(values, 0, y)


def resolve_pixel_size(requested, native, allow_native_if_finer):
    limited = requested is not None and requested < native * (1 - 1e-9)
    if limited and not allow_native_if_finer:
        raise ValueError("The requested raster pixel size is finer than the native product. "
                         "Choose a coarser pixel size or rerun Step 2 at a higher dense image dimension.")
    return native if limited else requested, limited


def write_pair(source_dsm, source_ortho, destination, reference, horizontal, pixel_size, geographic_crs,
               epoch, vertical, allow_native_if_finer=False, output_paths=None):
    dsm = gdal.Open(str(source_dsm), gdal.GA_ReadOnly)
    ortho = gdal.Open(str(source_ortho), gdal.GA_ReadOnly)
    (width, height, transform), nodata = inspect_pair(dsm, ortho, reference)
    native_size = transform[1]
    pixel_size, native_resolution_limited = resolve_pixel_size(pixel_size, native_size, allow_native_if_finer)
    output_dsm, output_ortho = output_paths or (destination / "dsm.tif", destination / "ortho.tif")
    common = ["TILED=YES", "COMPRESS=DEFLATE", "BIGTIFF=IF_SAFER"]
    resample = pixel_size is not None and not math.isclose(pixel_size, native_size, rel_tol=1e-9)
    if resample:
        columns = math.ceil(width * native_size / pixel_size)
        rows = math.ceil(height * native_size / pixel_size)
        box = (transform[0], transform[3] - rows * pixel_size,
               transform[0] + columns * pixel_size, transform[3])
        alignment = dict(outputBounds=box, width=columns, height=rows,
                         dstSRS=reference.ExportToWkt(), resampleAlg="average", multithread=False)
        for source, output, flags, co in (
                (dsm, output_dsm, {"srcNodata": nodata, "dstNodata": nodata}, [*common, "PREDICTOR=3"]),
                (ortho, output_ortho, {"srcAlpha": True, "dstAlpha": True}, [*common, "PREDICTOR=2"])):
            product = gdal.Warp(str(output), source, format="GTiff", creationOptions=co, **alignment, **flags)
            product.FlushCache()
            product = None
    else:
        for source, output, predictor in ((dsm, output_dsm, "3"), (ortho, output_ortho, "2")):
            product = gdal.Translate(str(output), source, format="GTiff", creationOptions=[*common, "PREDICTOR=" + predictor])
            product.FlushCache()
            product = None
    dsm = ortho = None

    dsm = gdal.Open(str(output_dsm), gdal.GA_Update)
    ortho = gdal.Open(str(output_ortho), gdal.GA_Update)
    (width, height, transform), nodata = inspect_pair(dsm, ortho, reference)
    coverage_before_conversion = check_cells(dsm, ortho, width, height, nodata)[:3]
    convert_surface_heights(dsm, horizontal, width, height, transform, nodata, vertical)
    delivery_wkt = vertical.crs(horizontal).to_wkt()
    delivered_reference = reference
    if vertical.grid is not None:
        delivered_reference = spatial_reference(delivery_wkt)
        dsm.SetSpatialRef(delivered_reference)
    dsm.SetMetadataItem("VERTICAL_REFERENCE", vertical.reference)
    dsm.SetMetadataItem("DELIVERY_COORDINATE_WKT", delivery_wkt)
    if vertical.grid is None:
        dsm.SetMetadataItem("GEOID_OFFSET_METRES", "0")
    else:
        dsm.SetMetadataItem("GEOID_GRID_SHA256", vertical.grid_sha256)
        dsm.SetMetadataItem("GEOID_MODEL", "GEOID18 CONUS")
    dsm.GetRasterBand(1).SetUnitType(vertical.unit)
    dsm.GetRasterBand(1).SetDescription("NAVD88 height" if vertical.grid is not None else "Ellipsoid height")
    ortho.SetMetadataItem("ORTHORECTIFICATION_HEIGHT_REFERENCE", HEIGHT_REFERENCE)
    for product in (dsm, ortho):
        if geographic_crs is not None:
            product.SetMetadataItem("SOURCE_GEOGRAPHIC_CRS", geographic_crs)
        if epoch is not None:
            product.SetMetadataItem("SOURCE_COORDINATE_EPOCH", epoch)
        product.FlushCache()
    dsm = ortho = product = None

    dsm = gdal.Open(str(output_dsm), gdal.GA_ReadOnly)
    ortho = gdal.Open(str(output_ortho), gdal.GA_ReadOnly)
    (width, height, transform), nodata = inspect_pair(dsm, ortho, reference, delivered_reference)
    if (dsm.GetRasterBand(1).GetUnitType() != vertical.unit or dsm.GetMetadataItem("VERTICAL_REFERENCE") != vertical.reference
            or dsm.GetMetadataItem("DELIVERY_COORDINATE_WKT") != delivery_wkt
            or dsm.GetMetadataItem("GEOID_GRID_SHA256") != vertical.grid_sha256
            or ortho.GetMetadataItem("ORTHORECTIFICATION_HEIGHT_REFERENCE") != HEIGHT_REFERENCE):
        raise ValueError("The GeoTIFFs could not retain their height reference and elevation units.")
    for product in (dsm, ortho):
        if geographic_crs is not None and product.GetMetadataItem("SOURCE_GEOGRAPHIC_CRS") != geographic_crs:
            raise ValueError("A GeoTIFF could not retain its source geographic reference.")
        if epoch is not None and product.GetMetadataItem("SOURCE_COORDINATE_EPOCH") != epoch:
            raise ValueError("A GeoTIFF could not retain its source coordinate epoch.")
    coverage = check_cells(dsm, ortho, width, height, nodata)
    if coverage[:3] != coverage_before_conversion:
        raise ValueError("The height conversion changed the DSM or orthomosaic coverage.")
    dsm = ortho = None
    return width, height, transform, nodata, native_size, coverage, native_resolution_limited


def write_tiles(args, helper, reference, horizontal, vertical, requested, factor):
    from opensfm import dataset, geo

    root = args.source.parent.parent
    raw = dataset.DataSet(str(root))
    data = dataset.UndistortedDataSet(raw, str(args.source.parent), io_handler=raw.io_handler)
    reconstruction, = data.load_undistorted_reconstruction()
    origin = raw.load_reference()
    if (origin.lat, origin.lon, origin.alt) != (reconstruction.reference.lat, reconstruction.reference.lon,
                                                reconstruction.reference.alt):
        raise ValueError("The undistorted reconstruction and the signed sparse origin disagree.")
    indices = data.list_batch_indices("dsm_ortho_batch_", ".npz")
    if not indices or len(indices) != len(set(indices)):
        raise ValueError("Raster fusion did not produce a distinct nonempty set of tiles.")
    selected, _, forward = helper["projection"](args.geographic_crs, args.horizontal_crs, origin)
    axes = helper["ProjectionAxes"](forward)

    def construct(crs, inverse=False):
        if crs != selected or not inverse:
            raise ValueError("Raster tile projection differs from the resolved project CRS.")
        return axes

    dsm_dir, ortho_dir = args.destination / "dsm-tiles", args.destination / "ortho-tiles"
    dsm_dir.mkdir()
    ortho_dir.mkdir()
    scratch = args.destination / "staging"
    scratch.mkdir()
    raw_dsm, raw_ortho = scratch / "dsm.tif", scratch / "ortho.tif"
    original_warp, original_projection, original_ellipsoid = gdal.WarpOptions, geo.construct_proj_transformer, geo.WGS84_b
    native, delivered, grid_identity, nodata = None, None, None, None
    tile_pixels = ground = image = overlap = 0
    minimum, maximum = math.inf, -math.inf
    left, bottom, right, top = math.inf, math.inf, -math.inf, -math.inf

    def aligned_warp(*values, **keywords):
        # Both bands use one grid in the project's horizontal axis units, even
        # when the projected tile footprints overlap or have different sizes.
        keywords.update(xRes=delivered, yRes=delivered, targetAlignedPixels=True, multithread=False)
        if delivered > native * (1 + 1e-9):
            keywords["resampleAlg"] = "average"
        return original_warp(*values, **keywords)

    geo.construct_proj_transformer = construct
    gdal.WarpOptions = aligned_warp
    if args.geographic_crs == "EPSG:6319":
        geo.WGS84_b = 6378137.0 * (1.0 - 1.0 / 298.257222101)
    try:
        for completed, index in enumerate(indices, 1):
            dsm, ortho, row, col, shape, geometry, _ = data.load_dsm_ortho_batch(index)
            height, width = dsm.shape
            x, y, gsd = geometry
            if (width < 1 or height < 1 or row < 0 or col < 0 or row + height > shape[0] or col + width > shape[1]
                    or dsm.dtype != np.float32 or ortho.dtype != np.uint8 or ortho.shape != (height, width, 3)
                    or not all(map(math.isfinite, geometry)) or gsd <= 0 or np.isinf(dsm).any()):
                raise ValueError(f"The native raster tile {index} has invalid geometry or cells.")
            if grid_identity is None:
                grid_identity = (shape, geometry)
                native = gsd / factor
                chosen, limited = resolve_pixel_size(requested, native, args.allow_native_if_finer)
                delivered = native if chosen is None or math.isclose(chosen, native, rel_tol=1e-9) else chosen
            elif (shape, geometry) != grid_identity:
                raise ValueError("Native raster tiles disagree on their shared grid and sampling distance.")

            def fill(start, end):
                return dsm[start:end], ortho[start:end]

            geo.save_dsm_ortho_streamed_georeferenced(
                str(raw_dsm), str(raw_ortho), height, width, x + col * gsd, y + row * gsd, gsd,
                fill, max(1, min(128, 262144 // width)), origin, selected,
                str(scratch / "dsm-topocentric.tif"), str(scratch / "ortho-topocentric.tif"))
            label = f"tile-{index:04d}.tif"
            columns, rows, transform, marker, _, coverage, _ = write_pair(
                raw_dsm, raw_ortho, args.destination, reference, horizontal, None, args.geographic_crs,
                args.coordinate_epoch, vertical, output_paths=(dsm_dir / label, ortho_dir / label))
            if (not math.isclose(transform[1], delivered, rel_tol=1e-9)
                    or any(abs(edge / delivered - round(edge / delivered)) > 1e-5 for edge in (transform[0], transform[3]))
                    or (nodata is not None and marker != nodata)):
                raise ValueError(f"The delivered tile {label} is outside the common project pixel grid.")
            nodata = marker
            tile_pixels += columns * rows
            ground += coverage[0]
            image += coverage[1]
            overlap += coverage[2]
            minimum = min(minimum, coverage[3])
            maximum = max(maximum, coverage[4])
            left, top = min(left, transform[0]), max(top, transform[3])
            right = max(right, transform[0] + columns * delivered)
            bottom = min(bottom, transform[3] - rows * delivered)
            raw_dsm.unlink()
            raw_ortho.unlink()
            del dsm, ortho
            print(f"WYLAS_RASTER_TILE {completed}/{len(indices)} {label} {coverage[2]} shared valid cells",
                  file=sys.stderr, flush=True)
    finally:
        gdal.WarpOptions, geo.construct_proj_transformer, geo.WGS84_b = original_warp, original_projection, original_ellipsoid
    scratch.rmdir()
    extent = (round((right - left) / delivered), round((top - bottom) / delivered))
    transform = (left, delivered, 0.0, top, 0.0, -delivered)
    coverage = (ground, image, overlap, minimum, maximum)
    return (*extent, transform, nodata, native, coverage, limited), {
        "rasterTileCount": len(indices), "tilePixelCount": tile_pixels}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path, help="Native undistorted/depthmaps directory")
    parser.add_argument("destination", type=Path, help="Fresh product directory")
    parser.add_argument("horizontal_crs")
    parser.add_argument("--pixel-size", type=float)
    parser.add_argument("--allow-native-if-finer", action="store_true")
    parser.add_argument("--tiles", action="store_true", help="Project and verify native fusion tiles individually")
    parser.add_argument("--geographic-crs", choices=("EPSG:6319", "EPSG:4979"))
    parser.add_argument("--coordinate-epoch")
    parser.add_argument("--height-unit", choices=("m", "ft", "us-ft"), default="m")
    parser.add_argument("--geoid-grid", type=Path)
    parser.add_argument("--coordinate-helper", type=Path, default=Path(__file__).with_name("dense-tool.py"))
    args = parser.parse_args()
    if args.pixel_size is not None and (not math.isfinite(args.pixel_size) or args.pixel_size <= 0):
        raise ValueError("Raster pixel size must be finite and positive.")
    if args.allow_native_if_finer and args.pixel_size is None:
        raise ValueError("A GSD-based native fallback requires a requested raster pixel size.")
    if args.tiles and args.geographic_crs is None:
        raise ValueError("Projecting native tiles requires a declared geographic camera reference.")
    if args.coordinate_epoch is not None and (args.geographic_crs is None or not math.isfinite(float(args.coordinate_epoch))):
        raise ValueError("A coordinate epoch requires a known source geographic reference and a finite value.")
    if args.geoid_grid is not None and (args.geographic_crs != "EPSG:6319" or
                                       args.coordinate_epoch is None or float(args.coordinate_epoch) != 2010):
        raise ValueError("GEOID18 requires verified NAD83(2011) epoch 2010.0 ellipsoid coordinates.")
    gdal.UseExceptions()
    gdal.SetConfigOption("GDAL_PAM_ENABLED", "NO")
    gdal.SetConfigOption("GDAL_NUM_THREADS", "1")
    pyproj.network.set_network_enabled(False)
    helper = runpy.run_path(str(args.coordinate_helper))
    reference = spatial_reference(args.horizontal_crs)
    horizontal = pyproj.CRS.from_user_input(args.horizontal_crs)
    factor = helper["horizontal_factor"](horizontal)
    if args.geographic_crs is not None and horizontal.geodetic_crs.to_epsg() != {"EPSG:6319": 6318, "EPSG:4979": 4326}[args.geographic_crs]:
        raise ValueError("The projected raster and image coordinates do not share the declared datum.")
    vertical = helper["VerticalDelivery"](args.geographic_crs, args.height_unit, args.geoid_grid)
    pixel_size = args.pixel_size / factor if args.pixel_size is not None else None
    args.destination.mkdir()
    tile_audit = {}
    if args.tiles:
        result, tile_audit = write_tiles(args, helper, reference, horizontal, vertical, pixel_size, factor)
    else:
        result = write_pair(args.source / "dsm.tif", args.source / "ortho.tif", args.destination, reference, horizontal,
                            pixel_size, args.geographic_crs, args.coordinate_epoch, vertical, args.allow_native_if_finer)
    width, height, transform, nodata, native, coverage, limited = result
    ground, image, overlap, minimum, maximum = coverage
    audit = dict(
        width=width, height=height, pixelSizeMetres=transform[1] * factor, nativePixelSizeMetres=native * factor,
        requestedPixelSizeMetres=args.pixel_size, nativeResolutionLimited=limited,
        pixelSizeGridUnits=transform[1], horizontalMetresPerUnit=factor, geotransform=transform,
        horizontalCrs=args.horizontal_crs, geographicCrs=args.geographic_crs, coordinateEpoch=args.coordinate_epoch,
        heightReference=vertical.reference, heightUnit=vertical.unit,
        verticalPipeline=vertical.pipeline, geoidGridSha256=vertical.grid_sha256,
        geoidOffsetMetres=0. if vertical.grid is None else None,
        noData=nodata, validDsmCells=ground, validOrthomosaicCells=image, sharedValidCells=overlap,
        minDeliveredHeight=minimum, maxDeliveredHeight=maximum,
        gdalVersion=gdal.VersionInfo("RELEASE_NAME"), projVersion=pyproj.proj_version_str, **tile_audit)
    if vertical.grid is None:
        audit.update(minEllipsoidHeightMetres=minimum * vertical.metres_per_unit,
                     maxEllipsoidHeightMetres=maximum * vertical.metres_per_unit)
    with (args.destination / "raster-validation.json").open("x", encoding="utf-8") as output:
        json.dump(audit, output, indent=2, allow_nan=False)
    if args.tiles:
        print(f"Validated {tile_audit['rasterTileCount']} tile pairs with {overlap} shared tile cells, including overlaps.")
    else:
        print(f"Validated aligned {width} by {height} products with {overlap} shared valid cells.")


if __name__ == "__main__":
    main()
