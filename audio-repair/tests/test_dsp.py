from pathlib import Path
import sys
import unittest

import torch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from vcrepair.dsp import Fbank, check, deltas, features, highpass_biquad, resample

try:
    import torchaudio
except ImportError:
    torchaudio = None


class DspTests(unittest.TestCase):
    def test_prepare_dsp_without_torchaudio(self):
        check("cpu")
        if torch.cuda.is_available():
            check("cuda")

    @unittest.skipIf(torchaudio is None, "requires torchaudio as a reference")
    def test_batched_features_preserve_the_cpu_dither_and_kaldi_values(self):
        waveforms = torch.randn(2, 192000, generator=torch.Generator().manual_seed(7)) * 100
        seeds = [2, 13]
        for device in ["cpu", "cuda"] if torch.cuda.is_available() else ["cpu"]:
            fbank = Fbank(48000, 1920, 384, 60, device)
            for dither in (False, True):
                expected = []
                for seed, waveform in zip(seeds, waveforms):
                    torch.manual_seed(seed)
                    fb = torchaudio.compliance.kaldi.fbank(waveform[None], dither=float(dither), frame_length=40,
                        frame_shift=8, num_mel_bins=60, sample_frequency=48000, window_type="hamming")
                    d1 = torchaudio.functional.compute_deltas(fb.T)
                    d2 = torchaudio.functional.compute_deltas(d1)
                    expected.append(torch.cat((fb, d1.T, d2.T), dim=1))
                state = torch.random.get_rng_state()
                got = features(fbank(waveforms.to(device), seeds, dither))
                torch.testing.assert_close(got.cpu(), torch.stack(expected), rtol=0, atol=1e-4)
                self.assertTrue(torch.equal(state, torch.random.get_rng_state()))

    @unittest.skipIf(torchaudio is None, "requires torchaudio as a reference")
    def test_delta_and_sidon_filters_match_the_reference(self):
        torch.manual_seed(17)
        samples = torch.stack((torch.randn(48001) * 0.2, torch.sin(torch.arange(48001) * 0.006) * 1.2))
        torch.testing.assert_close(deltas(samples), torchaudio.functional.compute_deltas(samples), atol=1e-6, rtol=0)
        filtered = highpass_biquad(samples, 48000, 50)
        expected = torchaudio.functional.highpass_biquad(samples, 48000, 50)
        torch.testing.assert_close(filtered, expected, atol=1e-5, rtol=0)
        for rate in (48000, 44100):
            expected = torchaudio.functional.resample(samples, rate, 16000)
            torch.testing.assert_close(resample(samples, rate, 16000), expected, atol=1e-6, rtol=0)
