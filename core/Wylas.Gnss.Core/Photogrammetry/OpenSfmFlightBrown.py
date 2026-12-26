"""Derive a shared Brown calibration independently per eligible RTK flight and imaging mode."""
from collections import defaultdict
from pathlib import Path
import hashlib
import json
import shutil
import sys

import numpy as np
from scipy.spatial.transform import Rotation


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def sample_shots(roster):
    # Use contiguous groups, not an every-Nth-photo decimation that breaks overlap.
    # Every shot stays in the second native solve. Only the small Schur solve is bounded.
    if len(roster) <= 300:
        return roster
    starts = np.linspace(0, len(roster)-40, 7).round().astype(int)
    return [item for first in starts for item in roster[first:first+40]]


def training_block(seed, image_names, tracks, count=22000):
    """Only tracks seen by at least four views of this camera group can fit its lens."""
    rows = defaultdict(list)
    indices = {key: i for i, key in enumerate(image_names)}
    for key, obs in tracks.items():
        kept = [(indices[shot], x, y) for shot, x, y in obs if shot in indices]
        if len({v[0] for v in kept}) >= 4:
            rows[key] = kept
    if len(rows) < 400:
        raise ValueError('Lens fit needs 400 four-view tie tracks per flight and sensor. Review overlap or select Perspective.')
    chosen = np.random.default_rng(31416).choice(sorted(rows), min(len(rows), count), replace=False)
    xyz = np.asarray([seed['points'][str(i)]['coordinates'] for i in chosen], dtype=float)
    ids = np.repeat(np.arange(len(chosen)), [len(rows[k]) for k in chosen])
    obs = np.concatenate([rows[k] for k in chosen])
    cameras = obs[:, 0].astype(int)
    if np.bincount(cameras, minlength=len(image_names)).min() < 10:
        raise ValueError('Insufficient supported tie observations for a locked camera. Check weak photos in Step 1.')
    return xyz, cameras, ids, obs[:, 1:], chosen


def validate(width, height, initial, result, before, after):
    if not np.isfinite(result).all() or not np.isfinite(after).all() or not np.isfinite(before).all():
        raise ValueError('Non-finite Brown fit')
    f, cx, cy, k1, k2, k3, p1, p2 = result
    if (abs(f / initial[0]-1) > .15 or abs(cx-initial[1]) > .05*width or
            abs(cy-initial[2]) > .05*height or max(abs(p1), abs(p2)) > .04):
        raise ValueError('Brown focal length, lens center or tangential distortion exceeds the trial guard.')
    radius = np.hypot(max(cx,width-cx), max(cy,height-cy)) / f
    rr = np.linspace(0, radius**2, 128)
    if np.min(1+rr*(3*k1+rr*(5*k2+rr*7*k3))) <= .1:
        raise ValueError('The fitted Brown radial model folds within the image.')
    if np.median(after) > np.median(before) or np.percentile(after,90) > np.percentile(before,90)*1.05:
        raise ValueError('Brown fit did not preserve tie agreement. Choose Perspective and review the flight.')


def estimate(block, tracks, fit):
    shots = block['shots']
    observations = defaultdict(list)
    points = set(block['points'])
    with tracks.open(encoding='utf-8') as stream:
        if not next(stream).startswith('OPENSFM_TRACKS_VERSION_v2'):
            raise ValueError('Expected normalized OpenSfM v2 tracks')
        for line in stream:
            key, tid, _, x, y, *_ = line.split()
            if key in shots and tid in points:
                observations[int(tid)].append((key, float(x), float(y)))

    models, summary = {}, []
    for camera_id, model in sorted(block['cameras'].items()):
        width, height = model['width'], model['height']
        if model['projection_type'] != 'perspective' or min(width, height) < 1:
            raise ValueError('Use an adjusted perspective seed for RTK Brown calibration.')
        roster = sorted(k for k, v in shots.items() if v['camera'] == camera_id)
        if len(roster) < 12:
            raise ValueError('RTK Brown needs at least 12 registered images per flight and lens group.')
        if len(roster)>300:
            roster.sort(key=lambda k: shots[k].get('capture_time',0))
        names = sample_shots(roster)
        centers = np.array([shots[k]['gps_position'] for k in names], dtype=float)
        poses = Rotation.from_rotvec([shots[k]['rotation'] for k in names]).as_matrix()
        misfit = centers + np.einsum('nji,nj->ni', poses, [shots[k]['translation'] for k in names])
        if not np.isfinite(misfit).all() or np.max(np.linalg.norm(misfit, axis=1)) >= 1e-6:
            raise ValueError('Start from verified locked RTK centers.')
        edge = max(width, height)
        cx, cy = (width-1)/2, (height-1)/2
        initial = np.array([model['focal']*edge, cx, cy, model['k1'], model['k2'], 0., 0., 0.])
        xyz, view, index, pixels, chosen = training_block(block, names, observations)
        pixels = pixels*edge + [cx, cy]
        def errors(angles, points, lens):
            predicted = fit.project(angles[view], centers[view], points[index], lens)
            return np.linalg.norm(predicted-pixels, axis=1)
        before = errors(poses, xyz, initial)
        lens, solved, world = fit.refit(centers, poses, xyz, view, index, pixels, initial, 'brown')
        after = errors(solved, world, lens)
        validate(width, height, initial, lens, before, after)
        f, x, y, k1, k2, k3, p1, p2 = lens
        models[camera_id] = dict(projection_type='brown',width=width,height=height,focal_x=f/edge,
            focal_y=f/edge,c_x=(x-cx)/edge,c_y=(y-cy)/edge,k1=k1,k2=k2,k3=k3,p1=p1,p2=p2)
        summary.append(dict(id=camera_id, photos=len(roster), fittedViews=len(names), tracks=len(chosen), observations=len(view),
            viewsSha256=hashlib.sha256(json.dumps(names,ensure_ascii=False).encode()).hexdigest(),
            sampleSha256=hashlib.sha256(chosen.astype('<i8').tobytes()).hexdigest(),
            beforeMedianPixels=float(np.median(before)), afterMedianPixels=float(np.median(after)),
            beforeP90Pixels=float(np.percentile(before,90)), afterP90Pixels=float(np.percentile(after,90)),
            initialPixels=initial.tolist(), fittedPixels=lens.tolist()))
    return models, summary


def prepare(root, candidate, solver):
    import runpy
    from types import SimpleNamespace
    fit = SimpleNamespace(**runpy.run_path(str(solver)))
    block, = json.loads((root/'reconstruction.json').read_bytes())
    models, summary = estimate(block, root/'tracks.csv', fit)
    candidate.mkdir()
    for name in ('image_list.txt','reference_lla.json','tracks.csv','exif_overrides.json'):
        shutil.copyfile(root/name,candidate/name)
    shutil.copytree(root/'exif',candidate/'exif')
    for path in (candidate/'exif').glob('*.exif'):
        meta=json.loads(path.read_bytes())
        if meta['camera'] not in models:
            raise ValueError('Missing calibrated flight model in the sparse block.')
        meta.update(projection_type='brown',focal_ratio=models[meta['camera']]['focal_x'])
        path.write_text(json.dumps(meta,allow_nan=False),encoding='utf8')
    config=(root/'config.yaml').read_text(encoding='utf8')
    if config.count('optimize_camera_parameters: true') != 1:
        raise ValueError('Missing adjustable perspective lens bootstrap')
    (candidate/'config.yaml').write_text(config.replace('optimize_camera_parameters: true',
        'optimize_camera_parameters: false'),encoding='utf8')
    (candidate/'camera_models.json').write_text(json.dumps(models,allow_nan=False),encoding='utf8')
    evidence=dict(schema=1, seed=31416, iterations=7, sharedFocal=True, solverSha256=digest(solver),
        initialLockedSha256=digest(root/'reconstruction.json'), tracksSha256=digest(root/'tracks.csv'),
        groups=summary, frozenModelsSha256=digest(candidate/'camera_models.json'))
    (candidate/'flight-brown.json').write_text(json.dumps(evidence,indent=2,allow_nan=False),encoding='utf8')
    print('Per-flight Brown calibrations ready:',len(summary),flush=True)


if __name__=='__main__':
    prepare(*[Path(k).resolve() for k in sys.argv[1:]])
