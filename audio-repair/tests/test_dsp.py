from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
try:
    import torch
    import torchaudio
    from vcrepair.dsp import Fbank, features
except ImportError:
    torch = None


@unittest.skipIf(torch is None, "requires torch and torchaudio")
class FbankTests(unittest.TestCase):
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
