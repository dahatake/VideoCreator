"""Check waveform, quality, and decisions against a SpeechClarity reference run."""
import argparse
import json
from pathlib import Path

import numpy as np
import soundfile as sf
from pystoi import stoi
from scipy import signal

SR = 48000


def si_sdr(ref, x):
    ref, x = ref - np.mean(ref), x - np.mean(x)
    target = np.dot(x, ref) / np.dot(ref, ref) * ref
    error = np.linalg.norm(x - target)
    return float(20 * np.log10(max(np.linalg.norm(target), 1e-20) / max(error, 1e-20)))


def scores(ref, x):
    def spectrum(y):
        freq, _, spec = signal.stft(y, fs=SR, nperseg=1024, noverlap=512)
        return 20 * np.log10(np.maximum(np.abs(spec[(freq >= 4000) & (freq <= 12000)]), 1e-8))
    return np.array([si_sdr(ref, x), stoi(ref, x, SR), stoi(ref, x, SR, extended=True),
                     np.sqrt(np.mean((spectrum(x) - spectrum(ref)) ** 2))])


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("fixtures", type=Path)
    p.add_argument("baseline", type=Path)
    p.add_argument("candidate", type=Path)
    p.add_argument("--cases", nargs="+", default=["fan_hum", "babble", "reverb", "phone", "clean"])
    p.add_argument("--repeat", default="2")
    p.add_argument("--min-si-sdr", default=40., type=float)
    args = p.parse_args()
    ok = True
    print("case\tchannel\twaveform SI-SDR\tdSI-SDR\tdSTOI\tdESTOI\tdLSD\tdecisions\tpass")
    for case in args.cases:
        ref_dir, out_dir = (d / case / args.repeat for d in (args.baseline, args.candidate))
        reports = [json.loads((d / "result.json").read_text(encoding="utf-8")) for d in (ref_dir, out_dir)]
        clean, rate = sf.read(args.fixtures / case / "reference.wav", always_2d=True)
        if rate != SR:
            raise ValueError(f"{case}: expected 48 kHz")
        length, channels = clean.shape
        ref, out = [np.fromfile(d / "clear.f32", np.float32).reshape(length, channels) for d in (ref_dir, out_dir)]
        for ch in range(channels):
            wave = si_sdr(ref[:, ch].astype(np.float64), out[:, ch].astype(np.float64))
            delta = scores(clean[:, ch], out[:, ch]) - scores(clean[:, ch], ref[:, ch])
            a, b = [r["channels"][str(0 if r["same_channels"] else ch)] for r in reports]
            ga, gb = a["generative"], b["generative"]
            decisions = (ga["applied"] == gb["applied"] and ga.get("blocks_used", 0) == gb.get("blocks_used", 0)
                         and abs(a["presence_db"] - b["presence_db"]) <= 0.05 + 1e-9
                         and abs(a["deessed_ms"] - b["deessed_ms"]) <= 0.05 * a["deessed_ms"])
            passed = wave >= args.min_si_sdr and np.all(np.abs(delta) <= [0.1, 0.005, 0.005, 0.3]) and decisions
            ok &= passed
            print(f"{case}\t{ch}\t{wave:.3f}\t" + "\t".join(f"{d:+.5f}" for d in delta) + f"\t{decisions}\t{passed}")
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
