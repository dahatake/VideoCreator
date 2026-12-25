"""MossFormer2 features and Sidon preprocessing without torchaudio."""
import math

import numpy as np
import torch
from torch.nn import functional as F


def mel_bank(rate, fft, bins):
    def mel(hz):
        return 1127.0 * math.log(1.0 + hz / 700.0)

    low, high = mel(20), mel(rate / 2)
    step = (high - low) / (bins + 1)
    index = torch.arange(bins).unsqueeze(1)
    left, center, right = [low + (index + i) * step for i in range(3)]
    hz = torch.arange(fft // 2) * (rate / fft)
    freq = 1127.0 * (1.0 + hz / 700.0).log()
    slopes = torch.minimum((freq - left) / (center - left), (right - freq) / (right - center))
    return F.pad(slopes.clamp_min(0), (0, 1)).T.contiguous()


class Fbank:
    def __init__(self, rate, window, hop, bins, device):
        self.window, self.hop = window, hop
        self.fft = 1 << (window - 1).bit_length()
        self.weights = torch.hamming_window(window, periodic=False, alpha=0.54, beta=0.46).to(device)
        self.bank = mel_bank(rate, self.fft, bins).to(device)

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


def deltas(x):
    shape = x.shape
    packed = x.reshape(1, -1, shape[-1])
    channels = packed.shape[1]
    kernel = torch.arange(-2, 3, dtype=x.dtype, device=x.device).expand(channels, 1, 5)
    return F.conv1d(F.pad(packed, (2, 2), mode="replicate"), kernel, groups=channels).reshape(shape) / 10


def features(fbank):
    fb = fbank.transpose(1, 2).contiguous()
    d1 = deltas(fb)
    d2 = deltas(d1)
    return torch.cat((fb, d1, d2), dim=1).transpose(1, 2).contiguous()


def highpass_biquad(waveform, rate, cutoff):
    """CPU biquad with zero initial state and clipping after feedback, not during it."""
    angle = 2 * math.pi * waveform.new_tensor(cutoff) / rate
    alpha = angle.sin() / 2 / waveform.new_tensor(0.707)
    cosine = angle.cos()
    b0 = (1 + cosine) / 2
    a0 = 1 + alpha
    taps = torch.stack((b0, -1 - cosine, b0)) / a0
    a1, a2 = (torch.stack((-2 * cosine, 1 - alpha)) / a0).numpy()
    packed = waveform.reshape(-1, 1, waveform.shape[-1])
    drive = F.conv1d(F.pad(packed, (2, 0)), taps.view(1, 1, 3)).numpy()[:, 0]
    out = np.empty_like(drive)
    # Use a scalar recurrence to preserve FP32 rounding at each subtraction near the two unit poles.
    for data, row in zip(drive, out):
        last = previous = out.dtype.type(0)
        for i, sample in enumerate(data):
            value = (sample - a2 * previous) - a1 * last
            row[i] = value
            previous, last = last, value
    return torch.from_numpy(out).reshape_as(waveform).clamp_(-1, 1)


def resample(waveform, source_rate, target_rate):
    if source_rate == target_rate:
        return waveform
    gcd = math.gcd(source_rate, target_rate)
    source, target = source_rate // gcd, target_rate // gcd
    cutoff = 0.99 * min(source, target)
    width = math.ceil(6 * source / cutoff)
    grid = torch.arange(-width, width + source, dtype=waveform.dtype, device=waveform.device) / source
    phases = -torch.arange(target, dtype=waveform.dtype, device=waveform.device)[:, None] / target
    distance = ((grid + phases) * cutoff).clamp(-6, 6)
    window = (distance * math.pi / 12).cos().square()
    kernel = (torch.sinc(distance) * window * (cutoff / source)).unsqueeze(1)
    length = waveform.shape[-1]
    packed = F.pad(waveform.reshape(-1, 1, length), (width, width + source))
    result = F.conv1d(packed, kernel, stride=source).transpose(1, 2).reshape(packed.shape[0], -1)
    return result[:, :math.ceil(length * target / source)].reshape(*waveform.shape[:-1], -1)


def check(device):
    """Smoke-test the production operators with fixed input on the selected device."""
    samples = torch.full((1, 4800), 0.25, device=device)
    filtered = resample(samples, 48000, 16000)
    if filtered.shape != (1, 1600) or abs(filtered[0, 800].item() - 0.2501165) > 1e-6:
        raise RuntimeError("Audio DSP resampling failed its setup check")
    log_mels = Fbank(48000, 1920, 384, 60, device)(samples, (), dither=False)
    expected = math.log(torch.finfo(torch.float32).eps)
    if log_mels.shape != (1, 8, 60) or not torch.allclose(log_mels, torch.full_like(log_mels, expected), rtol=0, atol=1e-4):
        raise RuntimeError("Audio DSP fbank failed its setup check")
