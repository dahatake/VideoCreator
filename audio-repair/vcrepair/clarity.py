"""Speech clarity: makes the voice of a recording easier to hear while keeping its words, timing and speaker.

1. MossFormer2_SE_48K (Alibaba Tongyi Lab, ClearerVoice-Studio, Apache-2.0): a full-band 48 kHz mask on the STFT of the recording. A mask only scales what
   was recorded, so it cannot invent words; it removes the noise and most of the room around the voice.
2. Only for narrow-band recordings (telephone, old recorders: almost nothing above ~7 kHz): Sidon (sidon.py) resynthesises the voice at 48 kHz and only its
   band above the recorded one is added. It is kept only for stretches where Sidon's own low band matches the recording (STOI), so where the generator
   strays nothing of it is used.
3. A part of the original is mixed back (the noise is lowered by at most `floor_db`), so pauses keep a little room and the voice no artefacts of a hard mask.
4. A gentle finish: an 80 Hz high-pass, a bounded presence correction towards a measured target and a split-band de-esser. Loudness is left to the render.

Writes <work>/clear.f32 (same length and channels, float32 48 kHz) and <work>/result.json.
"""
import json
import os
import platform
import sys
import time
from contextlib import contextmanager, nullcontext

import numpy as np

from .audioio import SR, emit, open_f32, progress

MODEL_REPO = "alibabasglab/MossFormer2_SE_48K"
WIN_LEN = 1920
WIN_INC = 384
NUM_MELS = 60
WINDOW = 4 * SR
HOP = 3 * SR
EDGE = SR // 4
FADE = WINDOW - HOP - 2 * EDGE
BLOCK = 10 * SR
NARROW_HZ = 7000
STOI_MIN = 0.75
FLOOR_DB = 30.0
PRESENCE_MAX_DB = 3.0
DEESS_MAX_DB = 6.0


def _log(msg):
    print(msg, file=sys.stderr, flush=True)


def checkpoint_path():
    from huggingface_hub import hf_hub_download
    from .sidon import _cached
    name = open(_cached(hf_hub_download, MODEL_REPO, "last_best_checkpoint"), encoding="utf-8").read().strip() or "last_best_checkpoint.pt"
    return _cached(hf_hub_download, MODEL_REPO, name)


def cuda_acceleration_supported():
    return sys.platform == "win32" and platform.machine().lower() in ("amd64", "x86_64")


class Profile:
    def __init__(self, torch, cuda):
        self.torch, self.cuda = torch, cuda
        self.seconds = dict.fromkeys(("load", "features", "model", "istft_ola", "sidon", "extend", "finish", "io"), 0.0)

    @contextmanager
    def measure(self, stage, gpu=False):
        if self.cuda and gpu:
            self.torch.cuda.synchronize()
        start = time.perf_counter()
        yield
        if self.cuda and gpu:
            self.torch.cuda.synchronize()
        self.seconds[stage] += time.perf_counter() - start


class Denoiser:
    """MossFormer2_SE_48K with the decoding of ClearerVoice-Studio (40 ms Hamming frames, 8 ms hop, 60 mel bins with deltas), on 4 s windows."""

    def __init__(self, device=None, *, profile=None, batch=None, legacy=False):
        import torch
        from clearvoice.models.mossformer2_se.mossformer2_se_wrapper import TestNet
        self.torch = torch
        self.dev = device or ("cuda" if torch.cuda.is_available() else "cpu")
        if self.dev not in ("cuda", "cpu"):
            raise ValueError(f"Unknown audio repair device: {self.dev}")
        if self.dev == "cuda" and not torch.cuda.is_available():
            raise RuntimeError("CUDA was selected for audio repair, but PyTorch cannot use it")
        # Leave the existing ARM64 and non-Windows execution paths alone.
        self.batched = self.dev == "cuda" and not legacy and cuda_acceleration_supported()
        self.profile = profile
        self.batch = batch if self.batched else 1
        self.auto_batch = self.batched and batch is None
        self.batch_used = 1
        self.retries = []
        if self.batched:
            torch.backends.cudnn.deterministic = True
            torch.backends.cudnn.benchmark = False
            torch.backends.cudnn.allow_tf32 = False
            torch.backends.cuda.matmul.allow_tf32 = False
        model = TestNet()
        ckpt = torch.load(checkpoint_path(), map_location="cpu", weights_only=False)
        state = ckpt["model"] if isinstance(ckpt, dict) and "model" in ckpt else ckpt
        own = model.state_dict()
        loaded = {}
        for k, v in state.items():
            key = k[7:] if k.startswith("module.") else k
            if key in own and own[key].shape == v.shape:
                loaded[key] = v
        missing = [k for k in own if k not in loaded]
        if missing:
            raise RuntimeError(f"The speech clarity model is incomplete ({len(missing)} weights missing, e.g. {missing[0]})")
        model.load_state_dict(loaded)
        self.model = model.to(self.dev).eval()
        self.window = torch.hamming_window(WIN_LEN, periodic=False)
        if self.batched:
            from .dsp import Fbank
            self.fbank = Fbank(SR, WIN_LEN, WIN_INC, NUM_MELS, self.dev)
            self.cuda_window = self.window.to(self.dev)

    def measure(self, stage, gpu=False):
        return self.profile.measure(stage, gpu) if self.profile else nullcontext()

    def _segment(self, seg, seed):
        """seg: 1-D float32 numpy, scaled like 16-bit PCM. Returns the enhanced segment, same length."""
        t = self.torch
        import torchaudio
        with self.measure("features", gpu=True):
            a = t.from_numpy(np.ascontiguousarray(seg, dtype=np.float32))
            t.manual_seed(seed)   # kaldi fbank dithers; keep the CPU reference unchanged
            fb = torchaudio.compliance.kaldi.fbank(a.unsqueeze(0), dither=1.0, frame_length=WIN_LEN / SR * 1000, frame_shift=WIN_INC / SR * 1000,
                                                   num_mel_bins=NUM_MELS, sample_frequency=SR, window_type="hamming")
            d1 = torchaudio.functional.compute_deltas(fb.transpose(0, 1))
            d2 = torchaudio.functional.compute_deltas(d1)
            feats = t.cat([fb, d1.transpose(0, 1), d2.transpose(0, 1)], dim=1).unsqueeze(0).to(self.dev)
            spec = t.stft(a, WIN_LEN, WIN_INC, WIN_LEN, center=False, window=self.window, return_complex=True)
        with self.measure("model", gpu=True):
            mask = self.model(feats)[-1].permute(2, 1, 0).float().cpu()
        with self.measure("istft_ola"):
            frames = min(spec.shape[1], mask.shape[1])
            out = spec[:, :frames] * mask[:, :frames, 0]
            return t.istft(out, WIN_LEN, WIN_INC, WIN_LEN, window=self.window, center=False, length=len(seg)).numpy()

    def _segments(self, segments, seeds):
        from .dsp import features
        t = self.torch
        with self.measure("features", gpu=True):
            a = t.from_numpy(segments).to(self.dev)
            feats = features(self.fbank(a, seeds))
            spec = t.stft(a, WIN_LEN, WIN_INC, WIN_LEN, center=False, window=self.cuda_window, return_complex=True)
        with self.measure("model", gpu=True):
            mask = self.model(feats)[-1].transpose(1, 2).float()
        with self.measure("istft_ola", gpu=True):
            frames = min(spec.shape[-1], mask.shape[-1])
            out = spec[..., :frames] * mask[..., :frames]
            return t.istft(out, WIN_LEN, WIN_INC, WIN_LEN, window=self.cuda_window, center=False, length=a.shape[-1]).cpu().numpy()

    def _batch(self, segments, start):
        while True:
            size = len(segments)
            try:
                output = self._segments(segments, range(start, start + size))
                self.batch_used = max(self.batch_used, size)
                return output
            except self.torch.cuda.OutOfMemoryError:
                if size == 1:
                    raise
            # Release the failed forward's traceback and tensors before clearing cached blocks.
            self.batch = size // 2
            message = f"CUDA out of memory: batch {size} -> {self.batch}"
            self.retries.append(message)
            _log(message)
            self.torch.cuda.empty_cache()
            segments = segments[:self.batch]

    def enhance(self, x, on_progress=None):
        """x: 1-D float32 at 48 kHz (any length). Overlapping 4 s windows; the 0.25 s at each window edge are dropped and the rest crossfaded."""
        n = len(x)
        if n == 0:
            return np.zeros(0, np.float32)
        scale = 32768.0
        if n <= WINDOW:
            pad = np.zeros(max(n, WIN_LEN), np.float32)
            pad[:n] = x
            with self.torch.inference_mode():
                seg = pad * scale
                y = self._batch(seg[None, :], 0)[0] if self.batched else self._segment(seg, 0)
                return (y[:n] / scale).astype(np.float32)
        starts = window_starts(n)
        out = np.zeros(n, np.float32)
        with self.torch.inference_mode():
            i = 0
            while i < len(starts):
                if self.batched:
                    size = 1 if self.auto_batch and i == 0 else self.batch or 1
                    calibrate = self.batch is None
                    if calibrate:
                        before = self.torch.cuda.memory_allocated()
                    with self.measure("features"):
                        segments = np.stack([x[s:s + WINDOW] for s in starts[i:i + size]]).astype(np.float32, copy=False) * scale
                    ys = self._batch(segments, i)
                    if calibrate:
                        per_window = max(1, self.torch.cuda.max_memory_allocated() - before)
                        free = self.torch.cuda.mem_get_info()[0]
                        self.batch = max(1, min(32, int(0.6 * free / per_window)))
                else:
                    s = starts[i]
                    ys = [self._segment(np.asarray(x[s:s + WINDOW], np.float32) * scale, i)]
                with self.measure("istft_ola"):
                    for y in ys:
                        s = starts[i]
                        out[s:s + WINDOW] += (y / scale) * window_weight(starts, i)
                        if on_progress and (i % 10 == 0 or i == len(starts) - 1):
                            on_progress((i + 1) / len(starts))
                        i += 1
        return out


def window_starts(n):
    return [0] if n <= WINDOW else list(range(0, n - WINDOW, HOP)) + [n - WINDOW]


_RAMP = np.sin(np.linspace(0, np.pi / 2, FADE, dtype=np.float32)) ** 2


def window_weight(starts, i):
    """Weight of window i: between two windows the first EDGE samples of the overlap are left to the earlier one, then a FADE-long sin² crossfade;
    the weights of all windows sum to 1."""
    w = np.ones(WINDOW, np.float32)
    if i > 0:
        w[:EDGE] = 0
        w[EDGE:EDGE + FADE] = _RAMP
    if i < len(starts) - 1:
        hi = starts[i + 1] - starts[i] + EDGE
        w[hi:hi + FADE] *= 1 - _RAMP
        w[hi + FADE:] = 0
    return w

def frame_rms_db(x, frame=SR // 20):
    m = len(x) // frame
    if m == 0:
        return np.array([-120.0])
    f = np.asarray(x[:m * frame], np.float64).reshape(m, frame)
    return 10 * np.log10(np.mean(f * f, axis=1) + 1e-12)


def noise_floor_db(x):
    """Level of the quietest stretches (10th percentile of 50 ms frames): the noise between words."""
    return float(np.percentile(frame_rms_db(x), 10))


def speech_level_db(x):
    """Level of the loudest stretches (90th percentile of 50 ms frames): the voice."""
    return float(np.percentile(frame_rms_db(x), 90))


def long_term_spectrum(x, nfft=4096):
    """Mean power spectrum (dB) of the frames that carry the voice (the loudest 30 % of frames)."""
    hop = nfft
    m = len(x) // hop
    if m < 4:
        return np.fft.rfftfreq(nfft, 1 / SR), np.full(nfft // 2 + 1, -120.0)
    idx = np.arange(m)
    if m > 4000:
        idx = np.linspace(0, m - 1, 4000).astype(int)
    frames = np.stack([np.asarray(x[i * hop:(i + 1) * hop], np.float64) for i in idx])
    energy = np.mean(frames * frames, axis=1)
    keep = frames[energy >= np.percentile(energy, 70)]
    spec = np.abs(np.fft.rfft(keep * np.hanning(nfft), axis=1)) ** 2
    return np.fft.rfftfreq(nfft, 1 / SR), 10 * np.log10(np.mean(spec, axis=0) + 1e-20)


def bandwidth_hz(x, drop_db=50):
    """Highest frequency where the voice's long-term spectrum is within drop_db of its 300-3000 Hz level."""
    f, s = long_term_spectrum(x)
    ref = np.mean(s[(f >= 300) & (f <= 3000)])
    smooth = np.convolve(s, np.ones(9) / 9, mode="same")
    above = np.flatnonzero((smooth > ref - drop_db) & (f >= 1000))
    return float(f[above[-1]]) if len(above) else 0.0


def band_ratio_db(x, lo, hi, ref_lo=300, ref_hi=1000):
    f, s = long_term_spectrum(x)
    p = 10 ** (s / 10)
    return float(10 * np.log10(np.sum(p[(f >= lo) & (f < hi)]) + 1e-20) - 10 * np.log10(np.sum(p[(f >= ref_lo) & (f < ref_hi)]) + 1e-20))


# ANSI S3.5-1997 (R2017) Table 3: standard speech spectrum level, normal vocal effort (dB/Hz at the 1/3-octave centres). Clear speech's presence
# (2-5 kHz) against its low mids (0.3-1 kHz) is measured against it; a voice below it is dull (a distant or covered microphone, a mask that took some
# of the consonants). The correction only lifts, by at most PRESENCE_MAX_DB, so speech that is already clear is left as it is.
ANSI_FC = np.array([160, 200, 250, 315, 400, 500, 630, 800, 1000, 1250, 1600, 2000, 2500, 3150, 4000, 5000, 6300, 8000.0])
ANSI_NORMAL = np.array([32.41, 34.48, 34.75, 33.98, 34.59, 34.27, 32.06, 28.30, 25.01, 23.00, 20.15, 17.32, 13.18, 11.55, 9.33, 5.31, 2.59, 1.13])


def ansi_ratio_db(lo, hi, ref_lo=300, ref_hi=1000):
    f = np.arange(100, 10000, 1.0)
    p = 10 ** (np.interp(np.log(f), np.log(ANSI_FC), ANSI_NORMAL) / 10)
    return float(10 * np.log10(p[(f >= lo) & (f < hi)].sum()) - 10 * np.log10(p[(f >= ref_lo) & (f < ref_hi)].sum()))


PRESENCE_TARGET_DB = ansi_ratio_db(2000, 5000)


def presence_gain_db(x):
    return float(np.clip(PRESENCE_TARGET_DB - band_ratio_db(x, 2000, 5000), 0.0, PRESENCE_MAX_DB))


def peaking_sos(f0, gain_db, q):
    """RBJ cookbook peaking EQ as one second-order section."""
    a = 10 ** (gain_db / 40)
    w = 2 * np.pi * f0 / SR
    alpha = np.sin(w) / (2 * q)
    b = np.array([1 + alpha * a, -2 * np.cos(w), 1 - alpha * a])
    den = np.array([1 + alpha / a, -2 * np.cos(w), 1 - alpha / a])
    return np.concatenate([b / den[0], den / den[0]])[None, :]


EQ_TAPS = 4095
BAND_TAPS = 511


def eq_fir(presence_db):
    """Linear-phase FIR with the magnitude of an 80 Hz 2nd-order Butterworth high-pass and a 3.2 kHz peak: no phase change, so the voice's waveform
    (and its timing against the picture) is kept."""
    from scipy import signal
    f = np.linspace(0, SR / 2, 2049)
    mag = 1 / np.sqrt(1 + (80 / np.maximum(f, 1e-3)) ** 4)
    mag[0] = 0
    if presence_db > 0.05:
        _, h = signal.sosfreqz(peaking_sos(3200, presence_db, 0.9), worN=f, fs=SR)
        mag = mag * np.abs(h)
    return signal.firwin2(EQ_TAPS, f, mag, fs=SR, window="blackmanharris")


def fir_same(x, h, s, e):
    """Zero-delay filtering of x[s:e] by a symmetric FIR h, reading the neighbouring samples so that chunks join exactly."""
    from scipy import signal
    m = (len(h) - 1) // 2
    a, b = max(0, s - m), min(len(x), e + m)
    seg = np.zeros(e - s + 2 * m)
    seg[a - (s - m):b - (s - m)] = x[a:b]
    return signal.fftconvolve(seg, h, mode="valid")


def finish(x, presence_db, chunk=10 * SR):
    """High-pass and presence (eq_fir), then a split-band de-esser on 5-10 kHz; linear phase throughout, streamed through x in chunks."""
    from scipy import signal
    eq = eq_fir(presence_db)
    band = signal.firwin(BAND_TAPS, [5000, 10000], pass_zero=False, fs=SR)
    x = np.asarray(x, np.float64)
    c = np.empty(len(x))
    for s in range(0, len(x), chunk):
        c[s:s + chunk] = fir_same(x, eq, s, min(len(x), s + chunk))
    y = np.empty(len(x), np.float32)
    state, deessed = 0.0, 0
    for s in range(0, len(x), chunk):
        e = min(len(x), s + chunk)
        b = fir_same(c, band, s, e)
        g, state, n_cut = deess_gain(c[s:e], b, state)
        deessed += n_cut
        y[s:e] = (c[s:e] - b * (1 - g)).astype(np.float32)
    return y, deessed


DEESS_FRAME = SR // 200
DEESS_THRESHOLD_DB = -4.0


def deess_gain(full, band, state):
    """Per-sample gain (<= 1) for the 5-10 kHz band: 5 ms frames where that band is more than DEESS_THRESHOLD_DB against the whole signal are reduced
    (ratio 3:1, at most DEESS_MAX_DB), with an instant attack and 60 ms release. Returns (gain, release state in dB, frames reduced)."""
    m = (len(full) + DEESS_FRAME - 1) // DEESS_FRAME
    pad = m * DEESS_FRAME - len(full)
    f = np.pad(full, (0, pad)).reshape(m, DEESS_FRAME)
    b = np.pad(band, (0, pad)).reshape(m, DEESS_FRAME)
    lf = 10 * np.log10(np.mean(f * f, axis=1) + 1e-12)
    lb = 10 * np.log10(np.mean(b * b, axis=1) + 1e-12)
    want = -np.clip((lb - lf - DEESS_THRESHOLD_DB) * (1 - 1 / 3), 0, DEESS_MAX_DB)
    want[lf < -60] = 0
    rel = np.exp(-DEESS_FRAME / (0.060 * SR))
    gdb = np.empty(m)
    g = state
    for i in range(m):
        g = want[i] if want[i] < g else want[i] + (g - want[i]) * rel
        gdb[i] = g
    lin = 10 ** (gdb / 20)
    centers = (np.arange(m) + 0.5) * DEESS_FRAME
    per = np.interp(np.arange(len(full)), centers, lin)
    return per, g, int(np.sum(gdb < -1.0))

def stoi(ref, deg):
    from pystoi import stoi as _stoi
    return float(_stoi(ref, deg, SR, extended=False))


def lowpass(x, cutoff, taps=1023):
    from scipy import signal
    h = signal.firwin(taps, cutoff, fs=SR)
    return signal.fftconvolve(x, h, mode="same")


def extend_band(d, g, cutoff):
    """Adds the band of g above `cutoff` to d where g's band below it agrees with d (STOI >= STOI_MIN per 10 s block); 50 ms fades between blocks.
    Returns (signal, blocks used, blocks, per-block STOI)."""
    n = len(d)
    lo_d = lowpass(d, cutoff)
    lo_g = lowpass(g, cutoff)
    hi_g = g - lo_g
    use = np.zeros(n, np.float32)
    scores = []
    blocks = list(range(0, n, BLOCK))
    for s in blocks:
        a, b = lo_d[s:s + BLOCK], lo_g[s:s + BLOCK]
        if len(a) < SR or np.sqrt(np.mean(a * a)) < 1e-4:
            scores.append(None)
            continue
        score = stoi(a, b)
        scores.append(round(score, 3))
        level = 20 * np.log10((np.sqrt(np.mean(b * b)) + 1e-9) / (np.sqrt(np.mean(a * a)) + 1e-9))
        if score >= STOI_MIN and abs(level) <= 3:
            use[s:s + BLOCK] = 1
    fade = SR // 20
    kernel = np.ones(fade, np.float32) / fade
    use = np.convolve(use, kernel, mode="same").astype(np.float32)
    used = sum(1 for sc in scores if sc is not None and sc >= STOI_MIN)
    return (d + hi_g * use).astype(np.float32), used, len(blocks), scores


def clarify_channel(den, x, opts, on_progress, sidon_factory=None, profile=None):
    """x: 1-D float32. Returns (clear signal, report)."""
    t0 = time.perf_counter()
    info = {}
    d = den.enhance(x, on_progress=lambda p: on_progress("denoise", p))
    measure = profile.measure if profile else lambda *args, **kwargs: nullcontext()
    with measure("extend"):
        bw_in = bandwidth_hz(d)
    info["bandwidth_hz"] = round(bw_in)
    info["generative"] = {"applied": False}
    if bw_in < NARROW_HZ and opts.get("generative", True) and sidon_factory is not None:
        from . import timing
        on_progress("generative", 0.0)
        sidon = sidon_factory()
        with measure("sidon", gpu=True):
            g = sidon.restore(d, on_progress=lambda p: on_progress("generative", p))
        with measure("extend"):
            g, _ = timing.fix(d, g)
            cutoff = float(np.clip(bandwidth_hz(d, 25), 2000, NARROW_HZ))   # where the recorded band starts to fade
            d, used, total, scores = extend_band(d, g.astype(np.float32), cutoff)
        info["generative"] = {"applied": used > 0, "cutoff_hz": round(cutoff), "blocks_used": used, "blocks": total, "stoi": scores}
    floor = float(opts.get("floor_db", FLOOR_DB))
    on_progress("finish", 0.0)
    with measure("finish"):
        y = d + np.asarray(x, np.float32) * np.float32(10 ** (-floor / 20))
        presence = presence_gain_db(y)
        y, deessed = finish(y, presence)
        info.update({
            "floor_db": floor,
            "presence_db": round(presence, 2),
            "deessed_ms": deessed * 1000 // (SR // DEESS_FRAME),
            "noise_floor_db": {"before": round(noise_floor_db(x), 1), "after": round(noise_floor_db(y), 1)},
            "speech_level_db": {"before": round(speech_level_db(x), 1), "after": round(speech_level_db(y), 1)},
        })
    info["seconds"] = round(time.perf_counter() - t0, 1)
    return y, info


STAGES = {"denoise": (0.0, 0.75, "声以外の音を取り除いています"), "generative": (0.75, 0.95, "帯域の狭い音声の高音を補っています"), "finish": (0.95, 1.0, "声の聞き取りやすさを整えています")}


def cuda_oom(error, torch):
    # TorchScript can wrap the typed exception from an operator in a RuntimeError.
    return isinstance(error, torch.cuda.OutOfMemoryError) or any(
        phrase in str(error) for phrase in ("CUDA out of memory", "CUDA error: out of memory"))


def _process(job, device, profile, models, retries, notify):
    work = job["work_dir"]
    channels = int(job["channels"])
    opts = job.get("options", {})
    out_path = os.path.join(work, "clear.f32")
    with profile.measure("io"):
        x = open_f32(job["input"], channels)
        n = len(x)
        same = channels == 2 and all(np.array_equal(x[s:s + BLOCK, 0], x[s:s + BLOCK, 1]) for s in range(0, n, BLOCK))
        out = np.memmap(out_path, dtype=np.float32, mode="w+", shape=(n, channels))
    if "den" not in models:
        notify("denoise", 0.0, "音声のクリア化モデルを読み込んでいます")
        with profile.measure("load", gpu=True):
            models["den"] = Denoiser(device=device, profile=profile, batch=opts.get("batch"), legacy=opts.get("legacy", False))
    den = models["den"]
    den.profile = profile
    den.retries = retries
    den.batch_used = 1

    def sidon_factory():
        optimized = device == "cuda" and cuda_acceleration_supported() and not opts.get("legacy", False)
        if optimized:
            # Sidon's long chunks need different workspace sizes from the denoiser's batches.
            profile.torch.cuda.empty_cache()
        if "sidon" not in models:
            from .sidon import Sidon
            with profile.measure("load", gpu=True):
                models["sidon"] = Sidon(device=den.dev, stable_cuda=optimized)
        models["sidon"].stable = optimized
        return models["sidon"]

    todo = [0] if same else list(range(channels))
    result = {"channels": {}, "device": den.dev, "model": MODEL_REPO, "same_channels": bool(same)}
    for k, c in enumerate(todo):
        label = "" if len(todo) == 1 else f"（チャンネル {c + 1}）"

        def on_progress(stage, p, k=k, label=label):
            lo, hi, msg = STAGES[stage]
            notify(stage, (k + lo + (hi - lo) * p) / len(todo), msg + label)

        with profile.measure("io"):
            samples = np.array(x[:, c], dtype=np.float32)
        y, info = clarify_channel(den, samples, opts, on_progress, sidon_factory, profile)
        with profile.measure("io"):
            for ch in (range(channels) if same else [c]):
                out[:, ch] = y
        result["channels"][str(c)] = info
        _log(f"clarity channel {c}: {json.dumps(info, ensure_ascii=False)}")
    with profile.measure("io"):
        out.flush()
    result.update(samples=n, output=out_path)
    return result, den


def run(job, *, models=None, notify=progress, publish=True):
    import torch
    t_start = time.perf_counter()
    work = job["work_dir"]
    os.makedirs(work, exist_ok=True)
    device = job.get("options", {}).get("device") or ("cuda" if torch.cuda.is_available() else "cpu")
    models = {} if models is None else models
    if "den" in models and models["den"].dev != device:
        models.clear()
    retries = []
    cuda = device == "cuda" and torch.cuda.is_available()
    profile = Profile(torch, cuda)
    gpu = torch.cuda.get_device_name() if cuda else None
    if cuda:
        torch.cuda.reset_peak_memory_stats()
    fallback = None
    try:
        result, used = _process(job, device, profile, models, retries, notify)
    except RuntimeError as error:
        if not cuda or not cuda_acceleration_supported() or not cuda_oom(error, torch):
            raise
        fallback = "CUDA out of memory; restarted audio clarity on CPU"
    vram = {"allocated": round(torch.cuda.max_memory_allocated() / 2**20, 2),
            "reserved": round(torch.cuda.max_memory_reserved() / 2**20, 2)} if cuda else None
    if fallback:
        _log(fallback)
        notify("denoise", 0.0, "GPU メモリが不足したため、CPU で音声のクリア化をやり直します")
        models.clear()
        torch.cuda.empty_cache()
        profile.cuda = False
        # Do not keep CUDA models (or a failed CUDA run's partial output) for either channel.
        result, used = _process(job, "cpu", profile, models, retries, notify)
    elapsed = time.perf_counter() - t_start
    result.update(seconds={"total": elapsed}, timing=profile.seconds, rtf=elapsed * SR / result["samples"],
                  sidon_used=profile.seconds["sidon"] > 0, vram_peak_mb=vram,
                  runtime={"torch": str(torch.__version__), "arch": platform.machine().lower(),
                           "gpu": gpu, "batch": used.batch_used, "precision": "fp32",
                           "fallback": fallback, "retries": retries})
    with open(os.path.join(work, "result.json"), "w", encoding="utf-8") as f:
        json.dump(result, f, ensure_ascii=False, indent=1)
    if publish:
        emit("result", **result)
    return result
