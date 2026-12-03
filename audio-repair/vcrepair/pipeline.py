"""Orchestration of one repair run. Reads a job file, writes <work>/repaired.f32 (same length, same channels, float32 48 kHz) and <work>/result.json."""
import json
import os
import time
from concurrent.futures import ProcessPoolExecutor

import numpy as np

from . import adapt, arfill, dropouts, keepset, timing
from .audioio import SR, decode, db, emit, open_f32, progress

CHUNK = 20 * SR
MARGIN = 8192


def _bad_mask(a, b, c, segments, gaps):
    bad = np.zeros(b - a, bool)
    for s in segments:
        if s["channel"] != c or s["kind"] != "periodic" or not s.get("keep"):
            continue
        s0, s1 = max(a, int(s["t0"] * SR)), min(b, int(s["t1"] * SR))
        if s1 > s0:
            bad[s0 - a:s1 - a] |= ~arfill.keep_mask(s0, s1 - s0, s["keep"])
    for g0, g1 in gaps:
        s0, s1 = max(a, g0), min(b, g1)
        if s1 > s0:
            bad[s0 - a:s1 - a] = True
    return bad


def _ar_chunk(args):
    path, channels, c, s, e, n, segments, gaps = args
    a, b = max(0, s - MARGIN), min(n, e + MARGIN)
    x = np.array(open_f32(path, channels)[a:b, c], dtype=np.float64)
    bad = _bad_mask(a, b, c, segments, gaps)
    y = arfill.fill(x, bad) if bad.any() else x
    return c, s, y[s - a:e - a].astype(np.float32)


def run(job):
    t_start = time.time()
    work = job["work_dir"]
    os.makedirs(work, exist_ok=True)
    channels = int(job["channels"])
    report = job["report"]
    opts = job.get("options", {})
    segments = [dict(s) for s in report["segments"]]
    drops = report["dropouts"]
    src = os.path.join(work, "source.f32")
    progress("decode", 0.0, "音声を取り出しています")
    decode(job["ffmpeg"], job["source"], channels, src)
    x = open_f32(src, channels)
    n = len(x)
    out_path = os.path.join(work, "repaired.f32")
    out = np.memmap(out_path, dtype=np.float32, mode="w+", shape=x.shape)
    for s in range(0, n, 10 * SR):
        out[s:s + 10 * SR] = x[s:s + 10 * SR]
    out.flush()
    result = {"channels": {}, "dropouts": [], "seconds": {}}

    # 1. which sample positions of each damaged stretch can be trusted
    periodic = [s for s in segments if s["kind"] == "periodic"]
    for i, s in enumerate(periodic):
        progress("keepset", i / max(1, len(periodic)), f"壊れた位置を見分けています（{i + 1}/{len(periodic)}）")
        keep, table = keepset.search(src, channels, s["channel"], s)
        s["keep"] = keep
        s["keep_table"] = table
    # 2. interpolate the untrusted samples and every gap
    gaps = {c: [] for c in range(channels)}
    for d in drops:
        g0 = int(round(d["t0"] * SR)); gaps[d["channel"]].append((g0, g0 + int(round(d["duration_ms"] * SR / 1000))))
    jobs = []
    for c in range(channels):
        if not gaps[c] and not any(s["channel"] == c and s["kind"] == "periodic" for s in segments):
            continue
        lo = min([int(s["t0"] * SR) for s in segments if s["channel"] == c and s["kind"] == "periodic"] + [g[0] for g in gaps[c]] + [n])
        hi = max([int(s["t1"] * SR) for s in segments if s["channel"] == c and s["kind"] == "periodic"] + [g[1] for g in gaps[c]] + [0])
        for st in range(lo // CHUNK * CHUNK, min(n, hi), CHUNK):
            jobs.append((src, channels, c, st, min(n, st + CHUNK), n, segments, gaps[c]))
    workers = max(1, (os.cpu_count() or 2) - 1)
    with ProcessPoolExecutor(max_workers=workers) as pool:
        for i, (c, st, y) in enumerate(pool.map(_ar_chunk, jobs)):
            out[st:st + len(y), c] = y
            if i % 5 == 0:
                progress("interpolate", i / max(1, len(jobs)), "壊れたサンプルと音切れを補間しています")
    out.flush()

    # 3. longer gaps inside speech: the other microphone's recording of the same voice
    for d in drops:
        c = d["channel"]; g0 = int(round(d["t0"] * SR)); g1 = g0 + int(round(d["duration_ms"] * SR / 1000))
        entry = {"channel": c, "t0": d["t0"], "duration_ms": d["duration_ms"], "handling": "interpolated"}
        if d["duration_ms"] > dropouts.SHORT_MS:
            filled = False
            damaged_src = channels == 2 and any(s["channel"] == 1 - c and s["kind"] == "periodic" and s["t0"] <= d["t0"] <= s["t1"] for s in segments)
            if d["speech_context"] and channels == 2 and d["other_channel_alive"] and not damaged_src:
                a, b = max(0, g0 - 6 * SR), min(n, g1 + 6 * SR)
                tgt = np.array(out[a:b, c], dtype=np.float64); other = np.array(out[a:b, 1 - c], dtype=np.float64)
                r = dropouts.crossfill(tgt, other, g0 - a, g1 - a)
                if r is not None and r[1] >= 2.0:
                    out[max(0, g0 - 480):g1 + 480, c] = r[0].astype(np.float32)[max(0, 480 - g0):]
                    entry.update(handling="filled-from-other-microphone", fit_db=round(r[1], 1))
                    filled = True
            if not filled:
                # every gap is filled: continue the voice from both sides across it
                a, b = max(0, g0 - 4096), min(n, g1 + 4096)
                seg = np.array(out[a:b, c], dtype=np.float64)
                if dropouts.bridge(seg, g0 - a, g1 - a):
                    out[g0:g1, c] = seg[g0 - a:g1 - a].astype(np.float32)
                    entry.update(handling="bridged")
                else:
                    entry.update(handling="no-sound-around", review=True)
        result["dropouts"].append(entry)
    out.flush()

    # 4. Sidon, with the speaker adaptation when the damage is the periodic kind
    damaged = sorted({s["channel"] for s in segments})
    if damaged:
        from .sidon import Sidon
        device = opts.get("device")
        base = Sidon(device=device)
        result["device"] = base.dev
        for c in damaged:
            info = {"segments": [s for s in segments if s["channel"] == c]}
            adapter_path = None
            keepsets = [s["keep"] for s in info["segments"] if s["kind"] == "periodic" and s.get("keep")]
            if opts.get("adapt", True) and keepsets:
                uniq = [list(k) for k in {tuple(k) for k in keepsets}]
                starts = adapt.healthy_ranges(src, channels, c, segments, drops, n / SR)
                cand = os.path.join(work, f"adapter_ch{c}.pt")
                if os.path.exists(cand):
                    os.remove(cand)
                info["adapter"] = adapt.train(base, src, channels, c, uniq, starts, cand, workers=workers)
                if info["adapter"].get("accepted"):
                    adapter_path = cand
            sidon = base
            if adapter_path:
                base.adapter = __import__("vcrepair.sidon", fromlist=["load_adapter"]).load_adapter(adapter_path, base.dev)
            pre = np.array(out[:, c], dtype=np.float32)
            progress("restore", 0.0, f"音声を修復しています（チャンネル {c + 1}）")
            y = sidon.restore(pre, on_progress=lambda p, c=c: progress("restore", p, f"音声を修復しています（チャンネル {c + 1}）"))
            y, (off, drift) = timing.fix(pre, y)
            out[:, c] = y
            out.flush()
            base.adapter = None
            info["timing"] = {"offset_samples": round(off, 1), "drift_samples_per_minute": round(drift, 2)}
            info["adapter_used"] = bool(adapter_path)
            result["channels"][str(c)] = info
    result["seconds"]["total"] = round(time.time() - t_start, 1)
    result["samples"] = int(n)
    result["output"] = out_path
    del out
    with open(os.path.join(work, "result.json"), "w", encoding="utf-8") as f:
        json.dump(result, f, ensure_ascii=False, indent=1)
    emit("result", **result)
    return result
