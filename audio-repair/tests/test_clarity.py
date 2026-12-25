from pathlib import Path
import sys
import unittest
from unittest.mock import patch
from tempfile import TemporaryDirectory

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from vcrepair import clarity
from vcrepair.clarity import SR


def voice(seconds, seed=0, top=3800.0):
    """Harmonics of a gliding 120-220 Hz pitch up to `top`, syllable-gated: a stand-in for speech with a known band."""
    rng = np.random.default_rng(seed)
    t = np.arange(int(seconds * SR)) / SR
    f0 = 170 + 50 * np.sin(2 * np.pi * 0.7 * t)
    phase = 2 * np.pi * np.cumsum(f0) / SR
    x = sum(np.sin(k * phase) / k * (k * 220 < top) for k in range(1, 60))
    gate = (np.sin(2 * np.pi * 3 * t) > -0.3).astype(float)
    return (0.1 * x * np.convolve(gate, np.ones(480) / 480, "same") + 1e-4 * rng.standard_normal(len(t))).astype(np.float32)


class WindowTests(unittest.TestCase):
    def test_overlapping_window_weights_sum_to_one(self):
        for n in [clarity.WINDOW, clarity.WINDOW + 1, 11 * SR + 123]:
            starts = clarity.window_starts(n)
            total = np.zeros(n)
            for i, s in enumerate(starts):
                total[s:s + clarity.WINDOW] += clarity.window_weight(starts, i)[:n - s]
            np.testing.assert_allclose(total, 1, atol=1e-6)


class FinishTests(unittest.TestCase):
    def test_chunked_filtering_joins_exactly(self):
        rng = np.random.default_rng(1)
        x = rng.standard_normal(3 * SR)
        h = clarity.eq_fir(2.0)
        whole = clarity.fir_same(x, h, 0, len(x))
        parts = np.concatenate([clarity.fir_same(x, h, s, min(len(x), s + 7777)) for s in range(0, len(x), 7777)])
        np.testing.assert_allclose(parts, whole, atol=1e-9)

    def test_finish_keeps_the_voice_and_its_timing(self):
        x = voice(6)
        y, deessed = clarity.finish(x, 0.0, chunk=SR)
        self.assertEqual(len(y), len(x))
        lag = np.argmax(np.correlate(y[SR:SR + 4800], x[SR - 50:SR + 4850], "valid")) - 50
        self.assertEqual(lag, 0)                                    # linear phase without delay
        self.assertLess(abs(clarity.speech_level_db(y) - clarity.speech_level_db(x)), 0.5)
        self.assertEqual(deessed, 0)                                # no sibilance in a band-limited voice

    def test_deesser_only_lowers_and_by_at_most_its_limit(self):
        rng = np.random.default_rng(2)
        full = rng.standard_normal(SR) * 0.1
        band = full.copy()                                         # all the energy in the sibilant band
        gain, _, frames = clarity.deess_gain(full, band, 0.0)
        self.assertTrue(np.all(gain <= 1 + 1e-9))
        self.assertGreaterEqual(gain.min(), 10 ** (-clarity.DEESS_MAX_DB / 20) - 1e-6)
        self.assertGreater(frames, 0)
        quiet, _, none = clarity.deess_gain(full, band * 0.01, 0.0)
        np.testing.assert_allclose(quiet, 1)
        self.assertEqual(none, 0)

    def test_presence_is_lifted_only_on_dull_voices_and_capped(self):
        self.assertEqual(clarity.presence_gain_db(voice(6, top=1200)), clarity.PRESENCE_MAX_DB)
        bright = voice(6, top=12000)
        bright = bright + clarity.fir_same(bright, clarity.eq_fir(9.0), 0, len(bright)).astype(np.float32)
        self.assertEqual(clarity.presence_gain_db(bright), 0.0)


class BandTests(unittest.TestCase):
    def test_bandwidth_follows_the_recorded_band(self):
        self.assertLess(abs(clarity.bandwidth_hz(voice(6, top=3800), 25) - 3800), 600)
        self.assertGreater(clarity.bandwidth_hz(voice(6, top=16000)), clarity.NARROW_HZ)

    def test_generated_band_is_used_only_where_it_agrees_with_the_recording(self):
        d = voice(20, seed=3, top=3800)
        wide = voice(20, seed=3, top=12000)
        y, used, blocks, scores = clarity.extend_band(d, wide, 3800)
        self.assertEqual((used, blocks), (2, 2))
        self.assertGreater(clarity.band_ratio_db(y, 5000, 10000), clarity.band_ratio_db(d, 5000, 10000) + 20)
        other = voice(20, seed=9, top=12000)[::-1].copy()          # a different "voice": the gate must refuse it
        z, used, _, _ = clarity.extend_band(d, other, 3800)
        self.assertEqual(used, 0)
        np.testing.assert_allclose(z, d, atol=1e-6)


class ChannelTests(unittest.TestCase):
    def test_noise_is_lowered_and_the_original_kept_under_it(self):
        class Silencer:
            def enhance(self, x, on_progress=None):
                on_progress(1.0)
                return np.asarray(x) * 0                            # a denoiser that removed everything: only the dry mix is left
        x = voice(5, top=12000)
        stages = []
        y, info = clarity.clarify_channel(Silencer(), x, {}, lambda s, p: stages.append(s))
        self.assertEqual(stages[0], "denoise")
        self.assertEqual(stages[-1], "finish")
        self.assertFalse(info["generative"]["applied"])
        drop = clarity.speech_level_db(x) - clarity.speech_level_db(y)
        self.assertLess(abs(drop - clarity.FLOOR_DB), 1.5)          # the original returns 30 dB down, never silence


class CudaClarityTests(unittest.TestCase):
    def test_windows_arm64_uses_the_batched_cuda_path(self):
        with patch.object(clarity.sys, "platform", "win32"), patch.object(clarity.sysconfig, "get_platform", return_value="win-arm64"):
            self.assertTrue(clarity.cuda_acceleration_supported())
            self.assertEqual(clarity.worker_arch(), "arm64")

    def test_batch_oom_retries_from_the_same_window(self):
        import torch
        den = clarity.Denoiser.__new__(clarity.Denoiser)
        den.torch, den.batch, den.batch_used, den.retries = torch, 8, 1, []
        seen = []

        def segment(inputs, seeds):
            seen.append(list(seeds))
            if len(inputs) > 2:
                raise torch.cuda.OutOfMemoryError("test")
            return inputs

        den._segments = segment
        windows = np.arange(32).reshape(8, 4)
        with patch.object(torch.cuda, "empty_cache") as empty:
            np.testing.assert_array_equal(den._batch(windows, 11), windows[:2])
            self.assertEqual(empty.call_count, 2)
        self.assertEqual(seen, [list(range(11, 19)), list(range(11, 15)), [11, 12]])
        self.assertEqual(den.batch_used, 2)

    def test_sidon_oom_restarts_both_channels_on_cpu(self):
        import torch
        seen, stable = [], []
        oom = torch.cuda.OutOfMemoryError("Sidon")

        class FakeDenoiser:
            def __init__(self, device, **kwargs):
                self.dev = device

        class FakeSidon:
            def __init__(self, device, stable_cuda=False):
                self.dev = device
                self.stable = stable_cuda

        def channel(den, x, opts, progress, sidon_factory, profile):
            seen.append((den.dev, x[0]))
            if x[0] == 2:
                sidon = sidon_factory()
                stable.append(sidon.stable)
                if sidon.dev == "cuda":
                    raise oom
            return x + (10 if den.dev == "cuda" else 20), {}

        with TemporaryDirectory() as work, patch.multiple(torch.cuda, is_available=lambda: True, synchronize=lambda: None,
                get_device_name=lambda: "test GPU", reset_peak_memory_stats=lambda: None, max_memory_allocated=lambda: 1,
                max_memory_reserved=lambda: 2), patch.object(torch.cuda, "empty_cache") as empty, \
                patch.object(clarity, "Denoiser", FakeDenoiser), patch.object(clarity, "clarify_channel", side_effect=channel), \
                patch.object(clarity, "cuda_acceleration_supported", return_value=True), \
                patch("vcrepair.sidon.Sidon", FakeSidon):
            path = Path(work) / "in.f32"
            np.array([[1, 2], [3, 4]], np.float32).tofile(path)
            try:
                result = clarity.run({"work_dir": work, "input": str(path), "channels": 2}, notify=lambda *_: None, publish=False)
            finally:
                oom.__traceback__ = None
            y = np.fromfile(result["output"], dtype=np.float32)
        self.assertEqual(seen, [("cuda", 1), ("cuda", 2), ("cpu", 1), ("cpu", 2)])
        self.assertEqual(stable, [True, False])
        np.testing.assert_array_equal(y, [21, 22, 23, 24])
        self.assertEqual(result["device"], "cpu")
        self.assertIn("CUDA out of memory", result["runtime"]["fallback"])
        self.assertIn("sidon", result["timing"])
        self.assertEqual(empty.call_count, 2)


if __name__ == "__main__":
    unittest.main()
