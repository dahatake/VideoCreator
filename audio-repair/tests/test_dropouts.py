import os
import sys

import numpy as np

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from vcrepair import dropouts  # noqa: E402
from vcrepair.audioio import SR  # noqa: E402


def _voice(n):
    t = np.arange(n) / SR
    f0 = 140 + 10 * np.sin(2 * np.pi * 0.7 * t)
    ph = 2 * np.pi * np.cumsum(f0) / SR
    return sum(np.sin(k * ph) / k for k in range(1, 12)) * 0.2


def test_bridge_fills_long_gap_with_matching_level():
    x = _voice(SR)
    y = x.copy()
    g0, g1 = SR // 2, SR // 2 + int(0.235 * SR)
    y[g0:g1] = 0
    assert dropouts.bridge(y, g0, g1)
    rms_gap = np.sqrt(np.mean(y[g0:g1] ** 2))
    rms_ref = np.sqrt(np.mean(x[g0:g1] ** 2))
    assert 0.5 * rms_ref < rms_gap < 1.6 * rms_ref
    assert np.abs(y[g0] - y[g0 - 1]) < 0.3 and np.abs(y[g1] - y[g1 - 1]) < 0.3


def test_bridge_one_sided():
    x = _voice(SR // 2)
    y = x.copy()
    g0 = SR // 2 - int(0.15 * SR)
    y[g0:] = 0
    assert dropouts.bridge(y, g0, len(y))
    assert np.abs(y[g0:]).max() > 0.01


def test_bridge_no_sound_returns_false():
    y = np.zeros(SR)
    assert not dropouts.bridge(y, 1000, 12000)
