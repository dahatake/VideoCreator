from pathlib import Path
import sys
import unittest
from unittest.mock import patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from vcrepair import timing


class TimingTests(unittest.TestCase):
    def test_soxr_resampling_keeps_subsample_clock_precision(self):
        import soxr
        rate = timing.SR
        x = np.sin(2 * np.pi * 3000 * np.arange(rate * 4) / rate).astype(np.float32)
        for ratio in (0.99999876, 1.00001234567):
            with self.subTest(ratio=ratio):
                y = soxr.resample(x, rate, rate * ratio, quality="VHQ")
                expected = np.sin(2 * np.pi * 3000 * np.arange(len(y)) / (rate * ratio))
                self.assertLess(abs(len(y) - round(len(x) * ratio)), 2)
                self.assertLess(np.sqrt(np.mean((y[200:-200] - expected[200:-200]) ** 2)), 0.0002)

    def test_insufficient_offsets_leave_audio_unchanged(self):
        audio = np.arange(100, dtype=np.float32)
        with patch.object(timing, "offsets", return_value=(np.array([1., 2.]), np.array([3., 4.]))):
            result, drift = timing.fix(audio, audio)
        self.assertIs(result, audio)
        self.assertEqual(drift, (0.0, 0.0))

    def test_timing_correction_aligns_measured_offset_and_drift(self):
        rate = timing.SR
        samples = np.arange(rate * 4)
        offset, slope = 6.5, 0.000002345
        pre = np.sin(2 * np.pi * 250 * samples / rate).astype(np.float32)
        post = np.sin(2 * np.pi * 250 * (samples - offset) / ((1 + slope) * rate)).astype(np.float32)
        times = np.arange(5) * rate
        with patch.object(timing, "offsets", return_value=(times, offset + slope * times)):
            result, (measured_offset, drift) = timing.fix(pre, post)
        self.assertAlmostEqual(measured_offset, offset)
        self.assertAlmostEqual(drift, slope * rate * 60)
        self.assertLess(np.sqrt(np.mean((result[1000:-1000] - pre[1000:-1000]) ** 2)), 0.0002)


if __name__ == "__main__":
    unittest.main()
