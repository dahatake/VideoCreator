"""Build local SpeechClarity fixtures from licensed, hash-pinned mono WAV inputs."""
import argparse
import hashlib
import json
import math
from pathlib import Path

import numpy as np
import soundfile as sf
from scipy import signal

SR = 48000


def source(manifest, key, seconds):
    entry = json.loads(manifest.read_text(encoding="utf-8"))[key]
    path = manifest.parent / entry["path"]
    with path.open("rb") as f:
        if hashlib.file_digest(f, "sha256").hexdigest() != entry["sha256"].lower():
            raise ValueError(f"{key}: SHA-256 does not match {path}")
    x, rate = sf.read(path, dtype="float32")
    if x.ndim != 1 or len(x) == 0:
        raise ValueError(f"{key}: expected a nonempty mono WAV")
    if rate != SR:
        gcd = math.gcd(rate, SR)
        x = signal.resample_poly(x, SR // gcd, rate // gcd)
    return np.resize(x, seconds * SR)


def mix(clean, noise, snr):
    power = np.linalg.norm(noise)
    if power == 0:
        raise ValueError("Noise input is silent")
    return clean + noise * (np.linalg.norm(clean) / power * 10 ** (-snr / 20))


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("manifest", type=Path)
    p.add_argument("output", type=Path)
    p.add_argument("--seconds", type=int, default=60)
    p.add_argument("--long-minutes", type=int, default=60, help="0 disables the long fixture")
    args = p.parse_args()
    if args.seconds <= 0 or args.long_minutes < 0:
        p.error("duration must be positive (or zero to omit the long fixture)")
    clean = source(args.manifest, "clean", args.seconds)
    if np.max(np.abs(clean)) == 0:
        p.error("clean input is silent")
    fan = source(args.manifest, "fan", args.seconds)
    babble = source(args.manifest, "babble", args.seconds)
    rng = np.random.default_rng(42)
    t = np.arange(len(clean)) / SR
    noise = rng.standard_normal(len(clean)).astype(np.float32)
    ir_t = np.arange(int(0.6 * SR)) / SR
    ir = rng.standard_normal(len(ir_t)) * 0.02 * 10 ** (-3 * ir_t / 0.6)
    ir[0] = 1
    reverb = signal.fftconvolve(clean, ir)[:len(clean)]
    phone = signal.sosfilt(signal.butter(8, [300, 3400], "bandpass", fs=SR, output="sos"), mix(clean, noise, 20))
    cases = {"fan_hum": mix(clean, fan + 0.1 * np.sin(2 * np.pi * 50 * t), 5), "babble": mix(clean, babble, 5),
             "reverb": mix(reverb, noise, 15), "phone": phone, "clean": clean}
    for name, x in cases.items():
        case = args.output / name
        case.mkdir(parents=True, exist_ok=True)
        gain = 0.9 / max(np.max(np.abs(x)), np.max(np.abs(clean)))
        sf.write(case / "input.wav", x * gain, SR, subtype="FLOAT")
        sf.write(case / "reference.wav", clean * gain, SR, subtype="FLOAT")
    if args.long_minutes:
        path = args.output / "long"
        path.mkdir(parents=True, exist_ok=True)
        x = cases["fan_hum"]
        x = x * (0.9 / np.max(np.abs(x)))
        with sf.SoundFile(path / "input.wav", "w", SR, 1, subtype="FLOAT") as f:
            for offset in range(0, args.long_minutes * 60 * SR, len(x)):
                f.write(x[:args.long_minutes * 60 * SR - offset])


if __name__ == "__main__":
    main()
