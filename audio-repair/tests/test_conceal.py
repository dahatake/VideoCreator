import json
import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from vcrepair import conceal  # noqa: E402
from vcrepair.audioio import SR  # noqa: E402

REPO = Path(__file__).resolve().parents[2]
FFMPEG = REPO / "tools" / "ffmpeg" / "bin" / ("ffmpeg.exe" if os.name == "nt" else "ffmpeg")


def _voice(n, seed=0):
    """Speech-like sound: voiced 1.0 s, pause 0.4 s (harmonics of a gliding pitch) over room tone at about -62 dBFS."""
    t = np.arange(n) / SR
    ph = 2 * np.pi * np.cumsum(130 + 15 * np.sin(2 * np.pi * 0.7 * t)) / SR
    gate = np.convolve(((t % 1.4) < 1.0).astype(float), np.ones(960) / 960, "same")
    v = sum(np.sin(k * ph) / k for k in range(1, 15)) * 0.05 * gate
    return v + np.random.default_rng(seed).standard_normal(n) * 10 ** (-62 / 20)


def _mute(x, z0, z1, seed=9):
    """What the receiver does on a lost link (measured on the real recording): a 70 ms fade of 50 dB, 60 ms of residue at about -93 dBFS,
    exact zeros, then a 30 ms fade back in."""
    y = x.copy()
    f0, f1 = z0 - int(0.13 * SR), z0 - int(0.06 * SR)
    y[f0:f1] *= 10 ** (np.linspace(0, -50, f1 - f0) / 20)
    y[f1:z0] = np.random.default_rng(seed).standard_normal(z0 - f1) * 10 ** (-93 / 20)
    y[z0:z1] = 0
    k = int(0.03 * SR)
    y[z1:z1 + k] *= 10 ** (np.linspace(-60, 0, k) / 20)
    return y


def _level(v):
    return 10 * np.log10(np.mean(np.square(v)) + 1e-24)


class ConcealTests(unittest.TestCase):
    def test_span_covers_the_fades_and_the_fill_leaves_no_hole(self):
        x = _voice(4 * SR)
        z0, z1 = int(1.8 * SR), int(1.8 * SR) + int(0.2 * SR)   # inside the voiced second from 1.4 s
        y = _mute(x, z0, z1)
        floor, quiet = conceal.room(y, z0, z1)
        self.assertAlmostEqual(floor, -62, delta=4)
        m0, m1 = conceal.muted_span(y, z0, z1, floor)
        self.assertLess(m0, z0 - int(0.06 * SR))          # the residue and the quiet end of the fade-out belong to the stretch
        self.assertGreater(m0, z0 - int(0.13 * SR))       # the audible start of the fade stays as it was
        self.assertGreaterEqual(m1, z1)
        self.assertGreater(conceal.holes(y, m0, m1, floor), 0)
        y[m0:m1] = conceal.fill(y, m0, m1, floor, quiet)
        self.assertEqual(conceal.holes(y, m0, m1, floor), 0)
        self.assertLess(_level(y[m0:m1]), _level(x[m0:m1]) + 3)   # never louder than the voice that was there
        self.assertLess(np.max(np.abs(np.diff(y[m0 - 4:m1 + 4]))), 0.05)   # no click at either edge

    def test_a_stretch_quietened_after_the_fill_is_found_again_from_the_old_span(self):
        x = _voice(4 * SR)
        z0, z1 = int(1.8 * SR), int(1.8 * SR) + int(0.2 * SR)
        y = _mute(x, z0, z1)
        floor, quiet = conceal.room(y, z0, z1)
        m0, m1 = conceal.muted_span(y, z0, z1, floor)
        y[m0:m1] = conceal.fill(y, m0, m1, floor, quiet)
        q0 = m0 - int(0.1 * SR)
        y[q0:m0] *= 10 ** (-60 / 20)                     # what a restoration model can do to low-level sound next to the stretch
        self.assertEqual(conceal.holes(y, m0, m1, floor), 0)   # the old span alone looks fine
        w0, w1 = conceal.muted_span(y, m0, m1, floor)
        self.assertLessEqual(w0, q0 + conceal.WIN)
        self.assertGreater(conceal.holes(y, w0, w1, floor), 0)
        y[w0:w1] = conceal.fill(y, w0, w1, floor, quiet)
        self.assertEqual(conceal.holes(y, w0, w1, floor), 0)

    def test_digital_silence_all_around_is_left_alone(self):
        y = np.zeros(4 * SR)
        floor, _ = conceal.room(y, SR, SR + 4800)
        self.assertIsNone(floor)
        self.assertEqual(conceal.muted_span(y, SR, SR + 4800, floor), (SR, SR + 4800))
        self.assertEqual(conceal.holes(y, SR, SR + 4800, floor), 0)

    @unittest.skipUnless(FFMPEG.exists(), "tools/ffmpeg is fetched by scripts/get-tools.ps1")
    def test_run_conceals_gaps_on_both_channels_and_leaves_nothing_to_review(self):
        from scipy.io import wavfile
        from vcrepair import pipeline
        work = tempfile.mkdtemp()
        try:
            n = 12 * SR
            x = np.stack([_voice(n, 1), _voice(n, 2)], 1)
            drops = []
            for t0, ms in ((3.2, 150), (6.0, 235), (8.8, 107)):   # inside voiced stretches
                z0, z1 = int(t0 * SR), int(t0 * SR) + int(ms * SR / 1000)
                for c in (0, 1):
                    x[:, c] = _mute(x[:, c], z0, z1)
                    drops.append({"channel": c, "t0": t0, "duration_ms": ms, "speech_context": True, "other_channel_alive": False})
            src = os.path.join(work, "in.wav")
            wavfile.write(src, SR, x.astype(np.float32))
            job = {"ffmpeg": str(FFMPEG), "source": src, "work_dir": work, "channels": 2,
                   "report": {"segments": [], "dropouts": drops}, "options": {"adapt": False}}
            r = pipeline.run(job)
            self.assertFalse([d for d in r["dropouts"] if d.get("review")])
            self.assertEqual(r["check"]["remaining"], 0)
            self.assertTrue(all(d["handling"] == "concealed" and d["estimated"] and d["span_t0"] < d["t0"] for d in r["dropouts"]))
            y = np.fromfile(r["output"], np.float32).reshape(-1, 2)
            for d in r["dropouts"]:
                m0, m1 = int(d["span_t0"] * SR), int(d["span_t1"] * SR)
                self.assertEqual(conceal.holes(y[:, d["channel"]], m0, m1, -62), 0)
            with open(os.path.join(work, "result.json"), encoding="utf-8") as f:
                self.assertEqual(json.load(f)["check"]["remaining"], 0)
        finally:
            shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    unittest.main()
