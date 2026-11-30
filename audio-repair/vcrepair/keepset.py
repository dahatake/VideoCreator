"""Which sample positions of a damaged stretch can be trusted.

The app's detector gives, per damaged stretch, the residual of each of the 32 sample positions relative to the median (1.0 = healthy).
The trusted positions are the longest cyclic run of healthy-looking ones; its exact ends are chosen blind: every trimmed/extended
variant is filled by interpolation on a few seconds of speech and the one whose result shows the least leftover 32-periodic structure
in 1-12 kHz wins (healthy speech shows none).
"""
import os
from concurrent.futures import ProcessPoolExecutor

import numpy as np
from scipy import signal

from . import arfill
from .audioio import SR, open_f32

BANDS = ((1000, 2000), (2000, 4000), (4000, 8000), (8000, 12000))
HEALTHY_BELOW = 1.35


def candidates(profile, max_extend=2, max_trim=4, min_len=8):
    prof = np.asarray(profile, float)
    p = len(prof)
    ok = prof < HEALTHY_BELOW
    best = None
    for s in range(p):
        if ok[s] and not ok[(s - 1) % p]:
            n = 0
            while n < p and ok[(s + n) % p]:
                n += 1
            if best is None or n > best[1]:
                best = (s, n)
    if best is None:
        return []
    s, n = best
    seen, out = set(), []
    for a in range(-max_extend, max_trim + 1):
        for b in range(-max_extend, max_trim + 1):
            length = n - a - b
            if length < min_len or length > p - 4:
                continue
            keep = tuple(sorted((s + a + i) % p for i in range(length)))
            if keep not in seen:
                seen.add(keep)
                out.append(keep)
    return out


def leftover_structure(y, start):
    """Mean over bands of the spread (dB) between the strongest and weakest of 32 sample positions: 0 = none."""
    n = len(y) // arfill.P * arfill.P
    shift = (-start) % arfill.P
    vals = []
    for lo, hi in BANDS:
        z = signal.sosfiltfilt(signal.butter(6, [lo, hi], "bp", fs=SR, output="sos"), y)[shift:shift + n - arfill.P]
        m = len(z) // arfill.P * arfill.P
        e = (z[:m].reshape(-1, arfill.P) ** 2).mean(0)
        vals.append(10 * np.log10(e.max() / max(e.min(), 1e-30)))
    return float(np.mean(vals))


def _score(job):
    path, channels, c, excerpts, keep = job
    x = open_f32(path, channels)
    total = 0.0
    for a, b in excerpts:
        seg = np.array(x[a:b, c], dtype=np.float64)
        trusted = arfill.keep_mask(a, len(seg), keep)
        y = arfill.fill(seg, ~trusted)
        total += leftover_structure(y, a)
    return total / len(excerpts)


def pick_excerpts(path, channels, c, t0, t1, count=2, seconds=4):
    """Loudest few seconds of the stretch (the voice must be there for the damage to show)."""
    x = open_f32(path, channels)
    lo, hi = int((t0 + 2) * SR), int((t1 - 2 - seconds) * SR)
    if hi <= lo:
        lo, hi = int(t0 * SR), max(int(t0 * SR), int(t1 * SR) - seconds * SR)
    step = SR * seconds
    starts = list(range(lo // arfill.P * arfill.P, max(lo + 1, hi), step))
    # a spread of positions across the stretch, then the loudest of them
    if len(starts) > 40:
        starts = starts[::len(starts) // 40]
    rms = [float(np.sqrt(np.mean(np.square(np.asarray(x[s:s + step, c], dtype=np.float64))))) for s in starts]
    order = np.argsort(rms)[::-1]
    return [(starts[i], starts[i] + step) for i in order[:count]]


def search(path, channels, c, segment, workers=None):
    """segment: dict with t0, t1, profile. Returns (keep positions, table of scores)."""
    cands = candidates(segment["profile"])
    if not cands:
        return None, []
    excerpts = pick_excerpts(path, channels, c, segment["t0"], segment["t1"])
    jobs = [(path, channels, c, excerpts, k) for k in cands]
    workers = workers or max(1, (os.cpu_count() or 2) - 1)
    if workers == 1:
        scores = [_score(j) for j in jobs]
    else:
        with ProcessPoolExecutor(max_workers=workers) as pool:
            scores = list(pool.map(_score, jobs, chunksize=2))
    order = sorted(range(len(cands)), key=lambda i: (round(scores[i], 2), -len(cands[i])))
    table = [{"keep": list(cands[i]), "score": round(scores[i], 3)} for i in order[:5]]
    return list(cands[order[0]]), table
