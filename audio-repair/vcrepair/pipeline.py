"""Orchestration of one repair run. Reads a job file, writes <work>/repaired.f32 (same length, same channels, float32 48 kHz) and <work>/result.json."""
import json
import os
import time
from concurrent.futures import ProcessPoolExecutor

import numpy as np

from . import adapt, arfill, conceal, dropouts, keepset, timing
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
    # 2. the whole inaudible stretch of every gap (the zeros and the fades around them), measured against the room tone
    zeros = {c: [] for c in range(channels)}
    for d in drops:
        g0 = int(round(d["t0"] * SR)); zeros[d["channel"]].append((g0, g0 + int(round(d["duration_ms"] * SR / 1000))))
    spans = {c: [] for c in range(channels)}
    seen = {c: 0 for c in range(channels)}
    for i, d in enumerate(drops):
        if i % 20 == 0:
            progress("interpolate", 0.0, f"音切れの範囲を測っています（{i + 1}/{len(drops)}）")
        c = d["channel"]; g0, g1 = zeros[c][seen[c]]; seen[c] += 1
        floor, _ = conceal.room(x[:, c], g0, g1, zeros[c])
        m0, m1 = conceal.muted_span(x[:, c], g0, g1, floor)
        spans[c].append([m0, m1, [d]])
    for c in spans:
        merged = []
        for s in sorted(spans[c], key=lambda s: s[0]):
            if merged and s[0] <= merged[-1][1] + conceal.WIN:
                merged[-1][1] = max(merged[-1][1], s[1]); merged[-1][2] += s[2]
            else:
                merged.append(s)
        spans[c] = merged
    short = {c: [(s[0], s[1]) for s in spans[c] if s[1] - s[0] <= dropouts.SHORT_MS * SR // 1000] for c in spans}

    # 3. interpolate the untrusted samples and the short gaps
    jobs = []
    for c in range(channels):
        if not short[c] and not any(s["channel"] == c and s["kind"] == "periodic" for s in segments):
            continue
        lo = min([int(s["t0"] * SR) for s in segments if s["channel"] == c and s["kind"] == "periodic"] + [g[0] for g in short[c]] + [n])
        hi = max([int(s["t1"] * SR) for s in segments if s["channel"] == c and s["kind"] == "periodic"] + [g[1] for g in short[c]] + [0])
        for st in range(lo // CHUNK * CHUNK, min(n, hi), CHUNK):
            jobs.append((src, channels, c, st, min(n, st + CHUNK), n, segments, short[c]))
    workers = max(1, (os.cpu_count() or 2) - 1)
    if jobs:
        with ProcessPoolExecutor(max_workers=workers) as pool:
            for i, (c, st, y) in enumerate(pool.map(_ar_chunk, jobs)):
                out[st:st + len(y), c] = y
                if i % 5 == 0:
                    progress("interpolate", i / max(1, len(jobs)), "壊れたサンプルと音切れを補間しています")
    out.flush()

    # 4. longer stretches: the other microphone's recording of the same voice when it kept sound, otherwise concealment
    for c in range(channels):
        for k, (m0, m1, ds) in enumerate(spans[c]):
            handling, fit = "interpolated", None
            if m1 - m0 > dropouts.SHORT_MS * SR // 1000:
                handling = "concealed"
                alive = channels == 2 and all(d["other_channel_alive"] for d in ds)
                damaged_src = channels == 2 and any(s["channel"] == 1 - c and s["kind"] == "periodic" and s["t0"] * SR <= m1 and m0 <= s["t1"] * SR for s in segments)
                floor, quiet = conceal.room(out[:, c], m0, m1, zeros[c])
                if alive and not damaged_src and m0 >= 480 and m1 + 480 <= n:
                    a, b = max(0, m0 - 6 * SR), min(n, m1 + 6 * SR)
                    tgt = np.array(out[a:b, c], dtype=np.float64); other = np.array(out[a:b, 1 - c], dtype=np.float64)
                    r = dropouts.crossfill(tgt, other, m0 - a, m1 - a)
                    if r is not None and r[1] >= 2.0 and conceal.holes(r[0], 480, len(r[0]) - 480, floor) == 0:
                        out[m0 - 480:m1 + 480, c] = r[0].astype(np.float32)
                        handling, fit = "filled-from-other-microphone", round(r[1], 1)
                if handling == "concealed":
                    out[m0:m1, c] = conceal.fill(out[:, c], m0, m1, floor, quiet, seed=1000 * c + k).astype(np.float32)
            for d in ds:
                entry = {"channel": c, "t0": d["t0"], "duration_ms": d["duration_ms"], "span_t0": round(m0 / SR, 3), "span_t1": round(m1 / SR, 3), "handling": handling}
                if handling != "interpolated":
                    entry["estimated"] = True
                if fit is not None:
                    entry["fit_db"] = fit
                result["dropouts"].append(entry)
    result["dropouts"].sort(key=lambda e: (e["t0"], e["channel"]))
    out.flush()

    # 5. Sidon, with the speaker adaptation when the damage is the periodic kind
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

    # 6. the check on what is written: no stretch around a gap (nor any other run of exact zeros) may stay far below the room tone. What does is
    # concealed again; only what still fails after that is left for a listen.
    progress("restore", 1.0, "修復した音声に音切れが残っていないか確かめています")
    check = {"spans": 0, "refilled": 0, "remaining": 0, "other_zero_runs": 0}
    entries = {(e["channel"], e["t0"]): e for e in result["dropouts"]}
    for c in range(channels):
        col = out[:, c]
        known = [(m0, m1) for m0, m1, _ in spans[c]]
        todo = [(m0, m1, ds) for m0, m1, ds in spans[c]]
        z = np.concatenate([[0], (np.asarray(col) == 0).astype(np.int8), [0]])
        dz = np.diff(z)
        for s0, s1 in zip(np.flatnonzero(dz == 1), np.flatnonzero(dz == -1)):
            if s1 - s0 >= conceal.BLK and not any(s0 < k1 and k0 < s1 for k0, k1 in known):
                floor, _ = conceal.room(col, int(s0), int(s1), known)
                if floor is None:
                    continue
                m0, m1 = conceal.muted_span(col, int(s0), int(s1), floor)
                todo.append((m0, m1, [{"channel": c, "t0": round(s0 / SR, 3), "duration_ms": round((s1 - s0) * 1000 / SR, 1), "new": True}]))
                check["other_zero_runs"] += 1
        for k, (m0, m1, ds) in enumerate(todo):
            check["spans"] += 1
            floor, quiet = conceal.room(col, m0, m1, known)
            # Sidon quietens low-level sound further: the stretch is measured again on what is written
            m0, m1 = conceal.muted_span(col, m0, m1, floor)
            if not conceal.holes(col, m0, m1, floor):
                continue
            out[m0:m1, c] = conceal.fill(col, m0, m1, floor, quiet, seed=7000 + 1000 * c + k).astype(np.float32)
            check["refilled"] += 1
            failed = conceal.holes(col, m0, m1, floor) > 0
            check["remaining"] += failed
            for d in ds:
                e = entries.get((c, d["t0"]))
                if e is None:
                    e = {"channel": c, "t0": d["t0"], "duration_ms": d["duration_ms"], "found_after_repair": True}
                    result["dropouts"].append(e)
                e.update(handling="concealed", estimated=True, span_t0=round(min(m0 / SR, e.get("span_t0", m0 / SR)), 3), span_t1=round(max(m1 / SR, e.get("span_t1", 0)), 3))
                if failed:
                    e.update(handling="could-not-fill", review=True)
    out.flush()
    result["check"] = check
    result["dropouts"].sort(key=lambda e: (e["t0"], e["channel"]))
    result["seconds"]["total"] = round(time.time() - t_start, 1)
    result["samples"] = int(n)
    result["output"] = out_path
    del out
    with open(os.path.join(work, "result.json"), "w", encoding="utf-8") as f:
        json.dump(result, f, ensure_ascii=False, indent=1)
    emit("result", **result)
    return result
