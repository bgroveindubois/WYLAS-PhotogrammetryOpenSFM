"""Publish bounded display tiles while pinned OpenSfM renders its real surface rasters."""

import functools
import json
from pathlib import Path
import runpy
import sys

import cv2
import numpy as np
import pyproj


TILE_SIZE = 256
MERGE_MAX_EDGE = 1536
MAX_FUSION_TILES = 64
PREVIEW_ERRORS = (OSError, RuntimeError, ValueError, TypeError, MemoryError, cv2.error)


def report_unavailable(error):
    print(f"Orthomosaic map preview unavailable for this portion: {error}", file=sys.stderr, flush=True)


def sample_indices(length, count):
    """Take the native cell nearest each display pixel centre."""
    return np.floor((np.arange(count) + 0.5) * length / count).astype(np.int64)


def scaled_size(height, width, limit):
    factor = min(1, limit / max(height, width))
    return max(1, round(height * factor)), max(1, round(width * factor))


def sampled_pixels(dsm, ortho, rows, columns):
    y, x = np.ix_(rows, columns)
    rgb = ortho[y, x]
    valid = np.isfinite(dsm[y, x])
    result = np.empty((*valid.shape, 4), dtype=np.uint8)
    result[:, :, :3] = rgb[:, :, ::-1]  # OpenCV input is BGR with alpha last.
    result[:, :, 3] = valid.astype(np.uint8) * 255
    return result


class Publisher:
    def __init__(self, reference, source):
        ellipsoid = {"EPSG:6319": "GRS80", "EPSG:4979": "WGS84"}.get(source)
        if ellipsoid is None:
            raise ValueError("The camera datum has no orthomosaic map preview transform.")
        self.geographic = pyproj.Transformer.from_pipeline(
            f"+proj=pipeline +step +inv +proj=topocentric +ellps={ellipsoid} "
            f"+lat_0={reference.lat:.17g} +lon_0={reference.lon:.17g} +h_0={reference.alt:.17g} "
            f"+step +inv +proj=cart +ellps={ellipsoid} +step +proj=unitconvert +xy_in=rad +xy_out=deg"
        )
        self.directory = Path("ortho-preview")
        self.directory.mkdir(exist_ok=True)

    def tile(self, key, pixels, west, south, east, north, composited):
        if not np.any(pixels[:, :, 3]):
            return
        # The compositor works south-to-north. PNG rows start at the north edge.
        success, png = cv2.imencode(".png", np.ascontiguousarray(pixels[::-1]), [cv2.IMWRITE_PNG_COMPRESSION, 2])
        if not success:
            raise RuntimeError("Could not encode a generated display tile.")
        e = np.array([west, east, west, east])
        n = np.array([north, north, south, south])
        lon, lat, _ = self.geographic.transform(e, n, np.zeros(4), errcheck=True)
        corners = np.column_stack((lon, lat)).tolist()
        if not np.isfinite(corners).all():
            raise ValueError("Could not locate the generated display tile.")
        path = self.directory / f"{key}.png"
        pending = path.with_suffix(".tmp")
        with pending.open("wb") as output:
            output.write(png)
        pending.replace(path)
        payload = {"id": key, "corners": corners, "composited": composited}
        print("WYLAS_ORTHO_PREVIEW " + json.dumps(payload, separators=(",", ":"), allow_nan=False),
              file=sys.stderr, flush=True)


def install_fusion(publisher):
    from opensfm.dataset import UndistortedDataSet

    save = UndistortedDataSet.save_dsm_ortho_batch
    published = set()

    @functools.wraps(save)
    def save_batch(data, batch_num, dsm_grid, ortho_grid, origin_x, origin_y, gsd,
                   base_offset=(0, 0), global_shape=None, confidence=None):
        save(data, batch_num, dsm_grid, ortho_grid, origin_x, origin_y, gsd, base_offset, global_shape, confidence)
        if len(published) >= MAX_FUSION_TILES or batch_num in published:
            return
        try:
            if not data.dsm_ortho_batch_exists(batch_num):
                return
            published.add(batch_num)
            height, width = dsm_grid.shape
            py, px = scaled_size(height, width, TILE_SIZE)
            sample = sampled_pixels(dsm_grid, ortho_grid, sample_indices(height, py), sample_indices(width, px))
            row, column = base_offset
            x = origin_x + column * gsd
            y = origin_y + row * gsd
            publisher.tile(f"fusion-{batch_num}", sample, x, y, x + width * gsd, y + height * gsd, False)
        except PREVIEW_ERRORS as error:
            report_unavailable(error)

    UndistortedDataSet.save_dsm_ortho_batch = save_batch


class CompositePreview:
    def __init__(self, publisher, height, width, origin_x, origin_y, gsd):
        self.publisher = publisher
        self.py, self.px = scaled_size(height, width, MERGE_MAX_EDGE)
        self.rows = sample_indices(height, self.py)
        self.columns = sample_indices(width, self.px)
        self.origin_x, self.origin_y = origin_x, origin_y
        self.cell_width, self.cell_height = width * gsd / self.px, height * gsd / self.py
        self.buffer = np.empty((TILE_SIZE, self.px, 4), dtype=np.uint8)

    def emit_band(self, start, dsm, ortho):
        first, last = self.rows.searchsorted([start, start + len(dsm)])
        while first < last:
            block = first // TILE_SIZE
            begin = block * TILE_SIZE
            stop = min(begin + TILE_SIZE, self.py)
            end = min(last, stop)
            self.buffer[first - begin:end - begin] = sampled_pixels(dsm, ortho, self.rows[first:end] - start, self.columns)
            if end == stop:
                self.emit_row(block, begin, stop)
            first = end

    def emit_row(self, block, begin, stop):
        south = self.origin_y + begin * self.cell_height
        north = self.origin_y + stop * self.cell_height
        for column in range(0, self.px, TILE_SIZE):
            end = min(column + TILE_SIZE, self.px)
            west = self.origin_x + column * self.cell_width
            east = self.origin_x + end * self.cell_width
            self.publisher.tile(f"merge-{block}-{column // TILE_SIZE}", self.buffer[:stop - begin, column:end],
                                west, south, east, north, True)


def install_merge(data, reference, source):
    try:
        publisher = Publisher(reference, source)
    except PREVIEW_ERRORS as error:
        report_unavailable(error)
        return

    save = data.save_dsm_ortho_streamed

    @functools.wraps(save)
    def save_and_preview(gh, gw, origin_x, origin_y, gsd, fill_band, band_rows, **kwargs):
        try:
            preview = CompositePreview(publisher, gh, gw, origin_x, origin_y, gsd)
        except PREVIEW_ERRORS as error:
            report_unavailable(error)
            return save(gh, gw, origin_x, origin_y, gsd, fill_band, band_rows, **kwargs)

        def band_with_preview(first, last):
            nonlocal preview
            dsm, ortho = fill_band(first, last)
            if preview is not None:
                try:
                    preview.emit_band(first, dsm, ortho)
                except PREVIEW_ERRORS as error:
                    report_unavailable(error)
                    preview = None
            return dsm, ortho

        return save(gh, gw, origin_x, origin_y, gsd, band_with_preview, band_rows, **kwargs)

    data.save_dsm_ortho_streamed = save_and_preview


if __name__ == "__main__":
    from opensfm.dataset import DataSet

    _, entry_point, command, run_directory, source_crs = sys.argv
    try:
        reference = DataSet(run_directory).load_reference()
        install_fusion(Publisher(reference, source_crs))
    except PREVIEW_ERRORS as error:
        report_unavailable(error)
    sys.argv = [entry_point, command, run_directory]
    runpy.run_path(entry_point, run_name="__main__")
