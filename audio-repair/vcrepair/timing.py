"""The restored sound must stay on the picture's clock: Sidon's output drifts against its input by a few milliseconds per minute, so it is
measured against the input (loudness envelope, every minute) and resampled/shifted back with a straight-line fit."""
import numpy as np
from scipy import signal

from .audioio import SR

_BP = signal.butter(4, [200, 4000], "bp", fs=SR, output="sos")
_LP = signal.butter(4, 40, "lp", fs=SR, output="sos")


def _env(v):
    return signal.sosfiltfilt(_LP, np.abs(signal.sosfilt(_BP, v.astype(np.float64))))[::12]


def offsets(a, b, step=60, window=30, maxlag=200):
    """Per-window delay (samples) of b against a, from the loudness envelope."""
    ts, off = [], []
    for t in range(0, max(1, int(len(a) / SR) - window), step):
        x = _env(a[t * SR:(t + window) * SR]); y = _env(b[t * SR:(t + window) * SR])
        if len(x) < 100 or x.std() < 1e-6 or y.std() < 1e-6:
            continue
        x = x - x.mean(); y = y - y.mean()
        c = signal.correlate(y, x, "full")
        lags = np.arange(-len(x) + 1, len(y))
        k = np.abs(lags) <= maxlag
        ts.append((t + window / 2) * SR); off.append(lags[k][np.argmax(c[k])] * 12)
    return np.array(ts, float), np.array(off, float)


def fix(pre, post):
    """Returns post aligned to pre (same length) and the fitted (offset samples, drift samples/minute)."""
    import soxr
    t, o = offsets(pre, post)
    if len(t) < 3:
        return post, (0.0, 0.0)
    p = np.polyfit(t, o, 1)
    r = np.abs(o - np.polyval(p, t))
    k = r <= np.quantile(r, 0.9)
    p = np.polyfit(t[k], o[k], 1)
    ratio = 1.0 / (1.0 + p[0])
    ys = soxr.resample(post.astype(np.float32), SR, SR * ratio, quality="VHQ")
    idx = np.arange(len(pre)) + p[1] * ratio
    i0 = np.clip(np.floor(idx).astype(np.int64), 0, len(ys) - 2)
    fr = (idx - np.floor(idx)).astype(np.float32)
    out = ((1 - fr) * ys[i0] + fr * ys[i0 + 1]).astype(np.float32)
    return out, (float(p[1]), float(p[0] * SR * 60))

