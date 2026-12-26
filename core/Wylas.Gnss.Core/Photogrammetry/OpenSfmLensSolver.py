"""Position-locked lens and orientation fit for a single flight and camera."""
import numpy as np
from scipy.linalg import solve
from scipy.sparse import bsr_matrix, csr_matrix
from scipy.spatial.transform import Rotation


TERMS = {
    'fixed': [], 'focal': [0], 'radial': [0, 3, 4],
    'center': [0, 1, 2, 3, 4], 'brown': list(range(8)),
}
# Lens order: f, cx, cy in pixels, then k1, k2, k3, p1, p2 in camera space.
SIGMA = np.array([90, 60, 60, .25, .25, .30, .012, .012])


def project(rotations, centers, points, lens):
    cam = np.einsum('ijk,ik->ij', rotations, points - centers)
    if not np.isfinite(cam).all() or (cam[:, 2] <= 0).any():
        raise ValueError('Track outside the positive camera half space')
    x, y = (cam[:, :2] / cam[:, 2:]).T
    r2 = x*x + y*y
    f, cx, cy, k1, k2, k3, p1, p2 = lens
    radial = 1 + r2*(k1 + r2*(k2 + k3*r2))
    return np.c_[cx + f*(x*radial + 2*x*y*p1 + (r2 + 2*x*x)*p2),
                 cy + f*(y*radial + 2*x*y*p2 + (r2 + 2*y*y)*p1)]


def refit(centers, rotations, points, view, track, pixels, initial, mode, iterations=7):
    """Robust block adjustment. Camera translations are excluded from the unknowns."""
    active = TERMS[mode]
    n_angles = 3 * len(centers)
    n_vars = n_angles + len(active)
    camera_columns = 3*view[:, None] + np.arange(3)
    if active:
        extra = np.broadcast_to(n_angles + np.arange(len(active)), (len(track), len(active)))
        camera_columns = np.c_[camera_columns, extra]
    point_columns = 3*track[:, None] + np.arange(3)
    row_id = np.arange(2*len(track))
    lens, poses, xyz = initial.copy(), rotations.copy(), points.copy()
    fixed = centers[view]
    for _ in range(iterations):
        mats, world = poses[view], xyz[track]

        def predict(rot=mats, pts=world, cal=lens):
            return project(rot, fixed, pts, cal)

        expected = predict()
        residuals = pixels - expected
        weights = 1 / np.sqrt(1 + np.sum(residuals**2, axis=1) / 2.25)
        dr = np.stack([(predict(Rotation.from_rotvec(v).as_matrix() @ mats) - expected)/1e-7
                       for v in np.eye(3)*1e-7], axis=2)
        dp = np.stack([(predict(pts=world+v) - expected)/1e-5
                       for v in np.eye(3)*1e-5], axis=2)
        if active:
            dc = [(predict(cal=lens+np.eye(8)[i]*1e-5) - expected)/1e-5 for i in active]
            dr = np.concatenate([dr, np.stack(dc, axis=2)], axis=2)

        def jacobian(values, columns, size):
            data = (values*weights[:, None, None]).ravel()
            indices = np.repeat(row_id, values.shape[2]), np.repeat(columns, 2, axis=0).ravel()
            return csr_matrix((data, indices), shape=(len(row_id), size))

        u = jacobian(dr, camera_columns, n_vars)
        v = jacobian(dp, point_columns, len(points)*3)
        rhs = (residuals*weights[:, None]).ravel()
        # Eliminate each point using its own damped 3x3 normal matrix.
        cross = (u.T @ v).tocsr()
        normal = (v.T @ v).tocsr()
        blocks = np.array([normal[a::3, b::3].diagonal()
                           for a in range(3) for b in range(3)]).T.reshape(-1,3,3)
        inv = np.linalg.inv(blocks + np.eye(3)*1e-5)
        winv = bsr_matrix((inv, np.arange(len(inv)), np.arange(len(inv)+1)), shape=normal.shape)
        reduced = cross @ winv
        lhs = (u.T @ u - reduced @ cross.T).toarray()
        prior = np.zeros(n_vars)
        prior[n_angles:] = SIGMA[active]**-2
        target = np.r_[np.zeros(n_angles), initial[active] - lens[active]]
        delta = solve(lhs + np.diag(prior+1e-7),
                      u.T @ rhs - reduced @ (v.T @ rhs) + prior*target, assume_a='pos')
        xyz += (winv @ (v.T @ rhs - cross.T @ delta)).reshape(-1, 3)
        poses = Rotation.from_rotvec(delta[:n_angles].reshape(-1, 3)).as_matrix() @ poses
        lens[active] += delta[n_angles:]
    return lens, poses, xyz
