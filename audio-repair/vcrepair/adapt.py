"""Speaker / damage adaptation of Sidon.

Sidon's feature predictor is frozen inside the released checkpoint, so the adaptation is a small residual network between it and the vocoder.
Training pairs come from the speaker's own healthy sound: a clip is damaged the way the repair sees the damaged stretch (only the trusted
sample positions kept, the rest interpolated), both versions go through the frozen feature predictor, and the adapter learns to turn the
degraded features into the clean ones (MSE, as Sidon's own feature-predictor training). Some clean clips are included unchanged so healthy
sound passes through untouched. The result is kept only if held-out clips improve.
"""
import os
import time
from concurrent.futures import ProcessPoolExecutor

import numpy as np

from . import arfill
from .audioio import SR, open_f32, progress

CLIP_SECONDS = 6
MIN_CLEAN_SECONDS = 150


def _damage(job):
    path, channels, c, start, n, keep, shift = job
    x = open_f32(path, channels)
    clip = np.array(x[start:start + n, c], dtype=np.float64)
    trusted = arfill.keep_mask(shift, n, keep)
    return arfill.fill(clip, ~trusted).astype(np.float32)


def healthy_ranges(path, channels, c, segments, dropouts, duration, floor_db=-42.0):
    """Start samples of clips from the channel's healthy, speech-active stretches."""
    x = open_f32(path, channels)
    n = CLIP_SECONDS * SR
    bad = [(s["t0"] - 1, s["t1"] + 1) for s in segments if s["channel"] == c]
    bad += [(d["t0"] - 0.2, d["t0"] + d["duration_ms"] / 1000 + 0.2) for d in dropouts if d["channel"] == c]
    starts = []
    t = 1.0
    while (t + CLIP_SECONDS) * SR < len(x) and t + CLIP_SECONDS < duration:
        if not any(a < t + CLIP_SECONDS and t < b for a, b in bad):
            s = int(t * SR) // arfill.P * arfill.P
            seg = np.asarray(x[s:s + n, c], dtype=np.float64)
            if 20 * np.log10(max(float(np.sqrt(np.mean(seg ** 2))), 1e-9)) > floor_db:
                starts.append(s)
        t += CLIP_SECONDS
    return starts


def train(sidon, path, channels, c, keepsets, starts, out_path, workers=None, steps=700, seed=0):
    """Returns a dict describing the run (also when the adapter was rejected)."""
    import torch
    rng = np.random.default_rng(seed)
    n = CLIP_SECONDS * SR
    if len(starts) * CLIP_SECONDS < MIN_CLEAN_SECONDS:
        return {"trained": False, "reason": f"healthy speech of this channel is too short ({len(starts) * CLIP_SECONDS} s, need {MIN_CLEAN_SECONDS} s)"}
    starts = list(rng.permutation(starts)[:120])
    val_n = max(3, len(starts) // 8)
    val_starts, train_starts = starts[:val_n], starts[val_n:]
    jobs = []
    for s in starts:
        for keep in keepsets:
            jobs.append((path, channels, c, s, n, keep, int(rng.integers(0, arfill.P))))
    workers = workers or max(1, (os.cpu_count() or 2) - 1)
    t0 = time.time()
    with ProcessPoolExecutor(max_workers=workers) as pool:
        damaged = list(pool.map(_damage, jobs, chunksize=2))
    x = open_f32(path, channels)

    def feats(w):
        with torch.inference_mode():
            return sidon.features(sidon.to_16k(w)).float().cpu()

    pairs = {}
    for i, s in enumerate(starts):
        clean = np.asarray(x[s:s + n, c], dtype=np.float32)
        fc = feats(clean)
        fds = [feats(damaged[i * len(keepsets) + k]) for k in range(len(keepsets))]
        t = min(fc.shape[1], *[f.shape[1] for f in fds])
        pairs[s] = (fc[:, :t], [f[:, :t] for f in fds])
    progress("adapt", 0.0, f"学習用の組を作りました（{len(starts)} クリップ、{time.time() - t0:.0f} 秒）")

    dev = sidon.dev
    adapter = None
    from .sidon import make_adapter
    adapter = make_adapter().to(dev)
    opt = torch.optim.AdamW(adapter.parameters(), lr=3e-4, weight_decay=1e-2)
    sched = torch.optim.lr_scheduler.OneCycleLR(opt, 3e-4, total_steps=steps, pct_start=0.1)

    def batch(pool_starts, size=8):
        xs, ys = [], []
        for s in rng.choice(pool_starts, size):
            fc, fds = pairs[s]
            fd = fc if rng.random() < 0.2 else fds[int(rng.integers(len(fds)))]   # 20 %: healthy sound must stay as it is
            xs.append(fd[0]); ys.append(fc[0])
        t = min(a.shape[0] for a in xs)
        return torch.stack([a[:t] for a in xs]).to(dev), torch.stack([a[:t] for a in ys]).to(dev)

    t0 = time.time()
    for step in range(1, steps + 1):
        a, b = batch(train_starts)
        loss = torch.nn.functional.mse_loss(adapter(a), b)
        opt.zero_grad(); loss.backward(); torch.nn.utils.clip_grad_norm_(adapter.parameters(), 1.0); opt.step(); sched.step()
        if step % 100 == 0:
            progress("adapt", step / steps, f"この話者向けの追加学習 {step}/{steps}（損失 {loss.item():.4f}）")

    adapter.eval()
    base_mse, tuned_mse, base_stoi, tuned_stoi = [], [], [], []
    from pystoi import stoi
    with torch.inference_mode():
        for s in val_starts:
            fc, fds = pairs[s]
            for fd in fds:
                a, b = fd.to(dev), fc.to(dev)
                base_mse.append(torch.nn.functional.mse_loss(a, b).item())
                tuned_mse.append(torch.nn.functional.mse_loss(adapter(a), b).item())
            fd = fds[0].to(dev); ref = sidon.dec(fc.to(dev).transpose(1, 2)).view(-1).float().cpu().numpy()
            for store, f in ((base_stoi, fd), (tuned_stoi, adapter(fd))):
                y = sidon.dec(f.transpose(1, 2)).view(-1).float().cpu().numpy()
                m = min(len(ref), len(y))
                store.append(stoi(ref[:m], y[:m], 48000, extended=True))
    res = {
        "trained": True, "clips": len(starts), "held_out": len(val_starts), "steps": steps,
        "base_mse": float(np.mean(base_mse)), "tuned_mse": float(np.mean(tuned_mse)),
        "base_estoi": float(np.mean(base_stoi)), "tuned_estoi": float(np.mean(tuned_stoi)),
    }
    res["mse_gain"] = 1 - res["tuned_mse"] / res["base_mse"]
    res["accepted"] = bool(res["mse_gain"] >= 0.05 and res["tuned_estoi"] >= res["base_estoi"] - 0.002)
    if res["accepted"]:
        torch.save({k: v.cpu() for k, v in adapter.state_dict().items()}, out_path)
    return res
