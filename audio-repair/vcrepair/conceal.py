"""Concealment of stretches where the recording went quiet.

The exact zeros the detector finds are only the core of such a stretch: the recorder (a wireless receiver muting on a lost link, as in the
recordings this was measured on) fades the sound out over about 100 ms before the zeros and back in over about 30 ms after them, both channels
at once. What cannot be heard is therefore the whole stretch whose level is far below the room tone around it (`muted_span`). The words in it
are lost; what can be restored is a sound without a hole: the voice before it dies away naturally, the room tone of the recording carries
on, and the voice after it starts from that (`fill`). `holes` is the check that nothing quieter than the room tone remains.
"""
import numpy as np
from scipy import signal

from .arfill import _ar
from .audioio import SR

WIN = 240            # 5 ms: level of the edge while walking outward
STEP = 48            # 1 ms
BLK = 480            # 10 ms blocks for the room tone and the check
MAX_EXTEND = int(0.35 * SR)
CTX = 3 * SR
HOLD = int(0.01 * SR)
DECAY = int(0.06 * SR)
SILENT_DB = -110     # digital silence (another dropout) does not count as room tone
MAX_THR_DB = -60     # a stretch louder than this is sound, whatever the room tone
HOLE_DB = 10         # a stretch this far below the room tone is muted; the check: no 10 ms block this far below it may remain


def _db(v):
    return 10 * np.log10(np.maximum(v, 1e-24))


def _blocks(x):
    m = len(x) // BLK
    return _db(np.mean(np.square(x[:m * BLK].reshape(m, BLK), dtype=np.float64), 1)) if m else np.zeros(0)


def room(x, a, b, gaps=(), exclude=int(0.4 * SR)):
    """Room tone around [a, b): (level dBFS of the quietest 10 ms blocks, those blocks' samples), or (None, None) when there is only digital silence.
    The surroundings of every gap in `gaps` (sample ranges, this one included) are left out: their fades are no room tone."""
    n = len(x)
    for span in (CTX, 2 * CTX, 4 * CTX):
        lo, hi = max(0, a - span) // BLK * BLK, min(n, b + span)
        m = (hi - lo) // BLK
        if m <= 0:
            continue
        seg = np.asarray(x[lo:lo + m * BLK], np.float64).reshape(m, BLK)
        keep = np.ones(m, bool)
        for g0, g1 in list(gaps) + [(a, b)]:
            k0, k1 = max(0, (g0 - exclude - lo) // BLK), min(m, (g1 + exclude - lo) // BLK + 1)
            if k1 > k0:
                keep[k0:k1] = False
        lv = _db(np.mean(seg ** 2, 1))
        keep &= lv > SILENT_DB
        if keep.sum() >= 50 or (lo == 0 and hi == n):
            break
    if keep.sum() < 5:
        return None, None
    bl, lv = seg[keep], lv[keep]
    floor = float(np.percentile(lv, 10))
    quiet = bl[np.argsort(lv)[:max(5, len(lv) // 10)]]
    return floor, quiet.reshape(-1)


def muted_span(x, g0, g1, floor):
    """The whole inaudible stretch around the zeros [g0, g1): walks outward while the 5 ms level stays far below the room tone."""
    if floor is None:
        return g0, g1
    thr = min(floor - HOLE_DB, MAX_THR_DB)
    lim = 10 ** (thr / 10)
    a = g0
    while a - WIN >= max(0, g0 - MAX_EXTEND) and np.mean(np.square(x[a - WIN:a], dtype=np.float64)) < lim:
        a -= STEP
    b = g1
    while b + WIN <= min(len(x), g1 + MAX_EXTEND) and np.mean(np.square(x[b:b + WIN], dtype=np.float64)) < lim:
        b += STEP
    return a, b


def _voiced(ctx, n, p=32):
    """Continues ctx by n samples: its LPC synthesis filter driven by its last pitch cycle of residual (or noise of the residual's level)."""
    ctx = np.asarray(ctx, np.float64)
    if len(ctx) < 4 * p or float(np.max(np.abs(ctx))) < 1e-7:
        return None
    a = _ar(ctx, p)
    if a is None:
        return None
    e = signal.lfilter(a, [1.0], ctx)[p:]
    lo, hi = SR // 400, SR // 62
    tail = e[-min(len(e), 2 * hi):]
    best, lag = 0.0, 0
    for t in range(lo, min(hi, len(tail) // 2) + 1):
        u, v = tail[t:], tail[:-t]
        d = float(np.sqrt((u ** 2).sum() * (v ** 2).sum()))
        r = float((u * v).sum()) / d if d > 1e-30 else 0.0
        if r > best:
            best, lag = r, t
    if best >= 0.3 and lag:
        exc = np.tile(tail[-lag:], n // lag + 1)[:n]
    else:
        exc = np.random.default_rng(1).standard_normal(n) * (float(np.sqrt(np.mean(tail ** 2))) + 1e-12)
    zi = signal.lfiltic([1.0], a, ctx[::-1][:p])
    y = signal.lfilter([1.0], a, exc, zi=zi)[0]
    # an unstable continuation is never louder than its context
    lim = 2 * float(np.max(np.abs(ctx)))
    return np.clip(np.nan_to_num(y), -lim, lim)


def _ambience(quiet, level_db, n, seed):
    """n samples of room tone: white noise through the LPC envelope of the quiet blocks, at their level."""
    rng = np.random.default_rng(seed)
    w = rng.standard_normal(n + 512)
    if quiet is not None and len(quiet) >= 4 * BLK and float(np.max(np.abs(quiet))) > 1e-9:
        a = _ar(np.asarray(quiet, np.float64), 16)
        if a is not None:
            w = signal.lfilter([1.0], a, w)
    w = w[512:]
    rms = float(np.sqrt(np.mean(w ** 2))) + 1e-30
    return w / rms * 10 ** (level_db / 20)


def fill(x, m0, m1, floor, quiet, ctx=2048, seed=0):
    """Returns the n = m1 - m0 samples for [m0, m1): the voice before dying away and the voice after starting up (equal-power mix), over the
    room tone that runs through the whole stretch, as it runs under the voice in the rest of the recording."""
    n = m1 - m0
    f = _voiced(x[max(0, m0 - ctx):m0], n)
    b = _voiced(np.asarray(x[m1:m1 + ctx])[::-1], n)
    b = b[::-1] if b is not None else None
    t = np.arange(n, dtype=np.float64)
    def env(k):
        e = np.ones(n)
        d = np.clip((k - HOLD) / DECAY, 0, 1)
        return e * np.cos(0.5 * np.pi * d)
    ef = env(t) if f is not None else np.zeros(n)
    eb = env(n - 1 - t) if b is not None else np.zeros(n)
    s = ef ** 2 + eb ** 2
    over = s > 1
    ef[over] /= np.sqrt(s[over]); eb[over] /= np.sqrt(s[over])
    y = np.zeros(n)
    if f is not None:
        y += f * ef
    if b is not None:
        y += b * eb
    if floor is not None:
        r = min(WIN, n // 2)
        ea = np.ones(n)
        if r:
            ramp = np.sin(0.5 * np.pi * (np.arange(r) + 0.5) / r)
            ea[:r] = ramp; ea[-r:] = ramp[::-1]
        y += _ambience(quiet, floor, n, seed) * ea
    return y


def holes(x, m0, m1, floor):
    """10 ms blocks inside [m0, m1) more than HOLE_DB below the room tone (or exact zeros of 10 ms): what the check rejects."""
    if floor is None:
        return 0
    seg = np.asarray(x[m0:m1], np.float64)
    lv = _blocks(seg)
    bad = int((lv < floor - HOLE_DB).sum())
    z = np.concatenate([[0], (seg == 0).astype(np.int8), [0]])
    d = np.diff(z)
    if ((np.flatnonzero(d == -1) - np.flatnonzero(d == 1)) >= BLK).any():
        bad += 1
    return bad
