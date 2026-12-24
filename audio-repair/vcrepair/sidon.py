"""Sidon (University of Tokyo, MIT; sarulab-speech/sidon-v0.1): a w2v-BERT 2.0 feature predictor that cleans the features of degraded speech and a
vocoder that renders them at 48 kHz. Both ship as TorchScript with frozen weights, so the speaker adaptation (adapt.py) is a small residual
network between the two stages rather than a change inside w2v-BERT.
"""
import contextlib
import os
import sys
import time

import numpy as np

REPO = "sarulab-speech/sidon-v0.1"
EXTRACTOR = "facebook/w2v-bert-2.0"
CHUNK_SECONDS = 96


def _download(fetch, *args, attempts=5, wait=5.0):
    """Model downloads (GBs from the Hugging Face CDN) can drop mid-transfer; the hub resumes partial files, so retry with backoff."""
    from huggingface_hub.errors import EntryNotFoundError, RepositoryNotFoundError, RevisionNotFoundError
    for attempt in range(attempts):
        try:
            return fetch(*args)
        except (EntryNotFoundError, RepositoryNotFoundError, RevisionNotFoundError):
            raise
        except Exception as e:
            if attempt == attempts - 1:
                raise
            print(f"model download failed ({e.__class__.__name__}); retrying {attempt + 2}/{attempts}", file=sys.stderr, flush=True)
            time.sleep(wait * 2 ** attempt)


def _cached(fetch, *args):
    """Use the local Hugging Face cache without asking the hub; only a missing file goes to the network (a slow hub can otherwise cost minutes per load)."""
    try:
        return fetch(*args, local_files_only=True)
    except Exception:
        return _download(fetch, *args)


class Sidon:
    def __init__(self, device=None, adapter=None, stable_cuda=False):
        """stable_cuda: run the TorchScript graphs unoptimised (the profiling executor otherwise switches graphs, and output, after the first call)
        with cuDNN's default algorithms even when a caller made cuDNN deterministic, which makes the decoder ~9x slower and over twice as large."""
        import torch
        import transformers
        from huggingface_hub import hf_hub_download
        self.torch = torch
        self.dev = device or ("cuda" if torch.cuda.is_available() else "cpu")
        if self.dev not in ("cuda", "cpu"):
            raise ValueError(f"Unknown audio repair device: {self.dev}")
        if self.dev == "cuda" and not torch.cuda.is_available():
            raise RuntimeError("CUDA was selected for audio repair, but PyTorch cannot use it")
        suffix = "cuda" if self.dev == "cuda" else "cpu"
        self.fe = torch.jit.load(_cached(hf_hub_download, REPO, f"feature_extractor_{suffix}.pt"), map_location=self.dev).to(self.dev)
        self.dec = torch.jit.load(_cached(hf_hub_download, REPO, f"decoder_{suffix}.pt"), map_location=self.dev).to(self.dev)
        self.pre = _cached(transformers.SeamlessM4TFeatureExtractor.from_pretrained, EXTRACTOR)
        self.stable = stable_cuda and self.dev == "cuda"
        self.adapter = None
        if adapter:
            self.adapter = load_adapter(adapter, self.dev)

    def features(self, w16):
        """w16: 1-D float tensor, 16 kHz, one chunk. Returns (1, T, 1024) cleaned features on the device."""
        t = self.torch
        inputs = self.pre(t.nn.functional.pad(w16, (160, 160)), sampling_rate=16000, return_tensors="pt")
        return self.fe(inputs["input_features"].to(self.dev))["last_hidden_state"]

    def to_16k(self, x, sr=48000):
        t = self.torch
        import torchaudio
        w = t.tensor(x, dtype=t.float32).view(1, -1)
        w = torchaudio.functional.highpass_biquad(w, sr, 50)
        return torchaudio.functional.resample(w, sr, 16000).view(-1)

    def restore(self, x, on_progress=None, use_adapter=True):
        """x: 1-D float32 at 48 kHz. Returns the restored signal, same length and level."""
        t = self.torch
        peak = float(np.abs(x).max()) or 1.0
        w16 = self.to_16k(0.9 * x / peak)
        n_out = len(x)
        w16 = t.nn.functional.pad(w16, (0, 24000))
        outs, cache = [], None
        chunks = list(w16.split(16000 * CHUNK_SECONDS))
        scope = contextlib.ExitStack()
        if self.stable:
            scope.enter_context(t.backends.cudnn.flags(enabled=True, benchmark=False, deterministic=False, allow_tf32=False))
            scope.enter_context(t.jit.optimized_execution(False))
        with scope, t.inference_mode():
            for i, chunk in enumerate(chunks):
                f = self.features(chunk)
                if cache is not None:
                    f = t.cat([cache, f], 1)
                raw_last = f[:, -1:]
                g = self.adapter(f) if (self.adapter is not None and use_adapter) else f
                outs.append(self.dec(g.transpose(1, 2)).view(-1)[:-960])
                cache = raw_last
                if on_progress:
                    on_progress((i + 1) / len(chunks))
            y = t.cat(outs).float().cpu().numpy()[:n_out]
        if len(y) < n_out:
            y = np.pad(y, (0, n_out - len(y)))
        return y * peak / 0.9


def make_adapter(d=1024, hidden=1024, blocks=2, kernel=5):
    import torch.nn as nn

    class Block(nn.Module):
        def __init__(self):
            super().__init__()
            self.norm = nn.LayerNorm(d)
            self.up = nn.Linear(d, hidden)
            self.conv = nn.Conv1d(hidden, hidden, kernel, padding=kernel // 2, groups=hidden)
            self.down = nn.Linear(hidden, d)
            nn.init.zeros_(self.down.weight)
            nn.init.zeros_(self.down.bias)

        def forward(self, x):
            h = nn.functional.gelu(self.up(self.norm(x)))
            h = nn.functional.gelu(self.conv(h.transpose(1, 2)).transpose(1, 2))
            return x + self.down(h)

    class Adapter(nn.Module):
        def __init__(self):
            super().__init__()
            self.blocks = nn.ModuleList([Block() for _ in range(blocks)])

        def forward(self, x):
            for b in self.blocks:
                x = b(x)
            return x

    return Adapter()


def load_adapter(path, device):
    import torch
    a = make_adapter().to(device)
    a.load_state_dict(torch.load(path, map_location=device))
    return a.eval()
