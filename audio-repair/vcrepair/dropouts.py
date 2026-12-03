"""Gaps of exact silence in the recording.

Short ones (up to 50 ms) are interpolated like the damaged samples. A longer gap inside speech is filled, when the other microphone kept
sound, with that microphone's recording of the same voice (a filter fitted on the stretch around the gap, delay found by correlation:
the two microphones drift apart, so it is measured per gap). That is an estimate, so such gaps are reported for a listen. Gaps nobody can
fill stay as they are and are reported.
"""
import numpy as np
from scipy import linalg, signal

from .audioio import SR

SHORT_MS = 50
_BP = signal.butter(4, [200, 3500], "bp", fs=SR, output="sos")
_FR = int(0.02 * SR)


def _env(v):
    return np.convolve(v ** 2, np.ones(_FR) / _FR, "same")


def _extend(ctx, n, p=32):
    """Continue the 1-D signal ctx by n samples: its own LPC synthesis filter driven by its residual, repeated at the pitch period
    (voiced) or by noise of the same level (unvoiced)."""
    from .arfill import _ar
    if len(ctx) < 4 * p or float(np.max(np.abs(ctx))) < 1e-6:
        return None
    a = _ar(ctx, p)
    if a is None:
        return None
    e = signal.lfilter(a, [1.0], ctx)[p:]
    lo, hi = SR // 400, SR // 62
    tail = e[-min(len(e), 4 * hi):]
    seg = tail[-min(len(tail), 2 * hi):]
    best, lag = 0.0, 0
    for t in range(lo, min(hi, len(seg) // 2) + 1):
        u, v = seg[t:], seg[:-t]
        d = float(np.sqrt((u ** 2).sum() * (v ** 2).sum()))
        r = float((u * v).sum()) / d if d > 1e-20 else 0.0
        if r > best:
            best, lag = r, t
    rms = float(np.sqrt(np.mean(tail ** 2))) + 1e-12
    if best >= 0.3 and lag:
        cyc = tail[-lag:]
        exc = np.tile(cyc, n // lag + 1)[:n]
    else:
        exc = np.random.default_rng(0).standard_normal(n) * rms
    zi = signal.lfiltic([1.0], a, ctx[::-1][:p])
    y = signal.lfilter([1.0], a, exc, zi=zi)[0]
    return y


def bridge(sig, g0, g1, ctx=2048):
    """Fill [g0, g1) of sig (1-D float64, modified in place) by extending the sound on each side across the gap (forward from the
    left, backward from the right) and cross-fading the two. Works for any gap length; returns False only when there is no sound
    on either side to continue."""
    n = g1 - g0
    left = sig[max(0, g0 - ctx):g0]
    right = sig[g1:g1 + ctx][::-1]
    f = _extend(left, n)
    b = _extend(right, n)
    if f is None and b is None:
        return False
    b = b[::-1] if b is not None else None
    if f is None:
        sig[g0:g1] = b
    elif b is None:
        sig[g0:g1] = f
    else:
        w = 0.5 - 0.5 * np.cos(np.pi * (np.arange(n) + 0.5) / n)
        sig[g0:g1] = f * (1 - w) + b * w
    return True


def crossfill(tgt, src, g0, g1, ctx=4 * SR, half=192, fade=480):
    """tgt/src: float64 arrays around the gap. Returns (filled segment for [g0-fade, g1+fade), fit SNR dB, lag) or None."""
    a, b = max(0, g0 - ctx), min(len(tgt), g1 + ctx)
    dom = _env(tgt) > 8 * _env(src)
    dom[max(0, g0 - fade):g1 + fade] = False
    tb, sb = signal.sosfilt(_BP, tgt), signal.sosfilt(_BP, src)
    c = signal.correlate(sb[a:b], np.where(dom[a:b], tb[a:b], 0), "full", method="fft")
    lags = np.arange(-(b - a) + 1, b - a)
    k = np.abs(lags) <= 1500
    lag = int(lags[k][np.argmax(np.abs(c[k]))])
    ks = np.arange(lag - half, lag + half + 1)
    idx = np.arange(a + half + abs(lag) + 1, b - half - abs(lag) - 1)
    idx = idx[dom[idx]]
    if len(idx) < SR // 2:
        return None
    xm = np.stack([src[idx + k] for k in ks], 1)
    g = xm.T @ xm
    h = linalg.solve(g + 1e-3 * np.trace(g) / len(ks) * np.eye(len(ks)), xm.T @ tgt[idx], assume_a="pos")
    seg = np.arange(g0 - fade, g1 + fade)
    est = np.zeros(len(seg))
    for hk, k in zip(h, ks):
        est += hk * src[np.clip(seg + k, 0, len(src) - 1)]
    fit = xm @ h
    snr = 10 * np.log10((tgt[idx] ** 2).sum() / max(((tgt[idx] - fit) ** 2).sum(), 1e-30))
    w = np.ones(len(seg)); r = np.linspace(0, 1, fade); w[:fade] = r; w[-fade:] = r[::-1]
    return tgt[seg] * (1 - w) + est * w, float(snr), lag
