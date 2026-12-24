"""Batched MossFormer2 features on the waveform's device."""
import torch
from torch.nn import functional as F
from torchaudio.compliance.kaldi import get_mel_banks
from torchaudio.functional import compute_deltas


class Fbank:
    def __init__(self, rate, window, hop, bins, device):
        self.window, self.hop = window, hop
        self.fft = 1 << (window - 1).bit_length()
        self.weights = torch.hamming_window(window, periodic=False, alpha=0.54, beta=0.46).to(device)
        bank, _ = get_mel_banks(bins, self.fft, rate, 20, 0, 100, -500, 1)
        self.bank = F.pad(bank, (0, 1)).T.contiguous().to(device)

    def __call__(self, waveforms, seeds, dither=True):
        frames = waveforms.unfold(-1, self.window, self.hop)
        if dither:
            # Keep the reference CPU RNG's shape and sequence for each window, independent of batch size.
            gen = torch.Generator(device="cpu")
            noise = [torch.randn(frames.shape[1:], generator=gen.manual_seed(seed), dtype=frames.dtype) for seed in seeds]
            frames = frames + torch.stack(noise).to(frames.device)
        frames = frames - frames.mean(dim=-1, keepdim=True)
        previous = torch.cat((frames[..., :1], frames[..., :-1]), dim=-1)
        frames = (frames - 0.97 * previous) * self.weights
        power = torch.fft.rfft(frames, n=self.fft).abs().pow(2)
        return (power @ self.bank).clamp_min(torch.finfo(power.dtype).eps).log()


def features(fbank):
    fb = fbank.transpose(1, 2).contiguous()
    d1 = compute_deltas(fb)
    d2 = compute_deltas(d1)
    return torch.cat((fb, d1, d2), dim=1).transpose(1, 2).contiguous()
