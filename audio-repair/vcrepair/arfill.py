"""Interpolation of unknown samples from the known ones (autoregressive model, least squares).

A damaged stretch keeps only some sample positions of every 32 (the others are wrong); the wrong ones are treated as unknown and
re-estimated. Also used for short dropouts. The model is fitted on the block itself and refitted three times.
"""
import numpy as np
from scipy.linalg import solve_toeplitz, solveh_banded

P = 32


def _ar(x, p):
    w = np.hanning(len(x))
    xx = x * w
    r = np.correlate(xx, xx, "full")[len(xx) - 1:len(xx) + p]
    if r[0] <= 1e-20:
        return None
    r = r.copy()
    r[0] *= 1.0 + 1e-6
    r[1:] *= np.exp(-0.5 * (np.arange(1, p + 1) * 0.0005) ** 2)
    a = solve_toeplitz(r[:p], -r[1:p + 1])
    return np.concatenate([[1.0], a])


def _solve_block(x, bad, p, iters):
    idx = np.flatnonzero(bad)
    if len(idx) == 0:
        return x
    y = x.copy()
    good = np.flatnonzero(~bad)
    if len(good) < 2 * p:
        return y
    y[idx] = np.interp(idx, good, x[good])
    for _ in range(iters):
        a = _ar(y, p)
        if a is None:
            return y
        raa = np.correlate(a, a, "full")[p:]
        x0 = y.copy()
        x0[idx] = 0.0
        e0 = np.convolve(x0, a, "full")
        b = np.convolve(e0, a[::-1], "valid")
        rhs = -b[idx]
        u = len(idx)
        ab = np.zeros((p + 1, u))
        ab[p] = raa[0]
        for k in range(1, p + 1):
            if k >= u:
                break
            d = idx[k:] - idx[:-k]
            ab[p - k, k:] = np.where(d <= p, raa[np.minimum(d, p)], 0.0)
        try:
            y[idx] = solveh_banded(ab, rhs)
        except Exception:
            return y
    return y


def fill(x, bad, p=32, block=4096, margin=512, iters=3):
    """Returns a copy of x (1-D float) with the samples where bad is True re-estimated."""
    x = np.asarray(x, np.float64)
    n = len(x)
    y = x.copy()
    hop = block - 2 * margin
    for s in range(-margin, n, hop):
        a0, a1 = max(s, 0), min(s + block, n)
        bm = bad[a0:a1]
        if not bm.any():
            continue
        r = _solve_block(x[a0:a1], bm, p, iters)
        c0, c1 = max(s + margin, 0), min(s + margin + hop, n)
        y[c0:c1] = r[c0 - a0:c1 - a0]
    return y


def keep_mask(n_start, n, keep):
    """True where the sample is trusted: position (absolute index mod 32) in keep."""
    ph = (np.arange(n_start, n_start + n) % P)
    return np.isin(ph, np.asarray(sorted(keep)))
