"""Run SpeechClarity in-process, preserving models across repetitions."""
import argparse
import hashlib
import json
from pathlib import Path
import sys

import soundfile as sf
import torch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from vcrepair import clarity


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("fixtures", type=Path)
    p.add_argument("output", type=Path)
    p.add_argument("--device", choices=["cpu", "cuda"], required=True)
    p.add_argument("--batch", type=int, choices=range(1, 33))
    p.add_argument("--precision", choices=["fp32"], default="fp32")
    p.add_argument("--cases", nargs="+", default=["fan_hum", "babble", "reverb", "phone", "clean"])
    p.add_argument("--repeat", type=int, default=2)
    p.add_argument("--legacy", action="store_true", help="Run per-window DSP on CPU even with CUDA inference")
    p.add_argument("--memory-fraction", type=float)
    p.add_argument("--no-sidon", action="store_true")
    args = p.parse_args()
    if args.repeat < 1:
        p.error("--repeat must be positive")
    if args.device == "cuda" and not torch.cuda.is_available():
        p.error("PyTorch cannot use CUDA")
    if args.memory_fraction is not None:
        if args.device != "cuda" or not 0 < args.memory_fraction <= 1:
            p.error("--memory-fraction requires CUDA and a fraction in (0, 1]")
        torch.cuda.set_per_process_memory_fraction(args.memory_fraction)
    models = {}
    for case in args.cases:
        base = args.output / case
        base.mkdir(parents=True, exist_ok=True)
        raw = base / "input.f32"
        with sf.SoundFile(args.fixtures / case / "input.wav") as f, raw.open("wb") as target:
            rate, channels = f.samplerate, f.channels
            if rate != clarity.SR or channels not in (1, 2):
                raise ValueError(f"{case}: expected 48 kHz mono/stereo WAV")
            for chunk in f.blocks(blocksize=clarity.SR, dtype="float32", always_2d=True):
                chunk.tofile(target)
        for i in range(1, args.repeat + 1):
            work = base / str(i)
            result = clarity.run({"input": str(raw), "work_dir": str(work), "channels": channels,
                                  "options": {"device": args.device, "batch": args.batch, "legacy": args.legacy,
                                              "generative": not args.no_sidon}},
                                 models=models, notify=lambda *_: None, publish=False)
            with Path(result["output"]).open("rb") as f:
                digest = hashlib.file_digest(f, "sha256").hexdigest()
            timing = result["timing"]
            metrics = {"sha256": digest, "rtf": result["rtf"], "denoise_rtf": sum(timing[s] for s in
                       ("features", "model", "istft_ola")) * rate / result["samples"],
                       "cold": timing["load"] > 0, "device": result["device"], "runtime": result["runtime"],
                       "timing": timing, "vram_peak_mb": result["vram_peak_mb"]}
            (work / "metrics.json").write_text(json.dumps(metrics, indent=2), encoding="utf-8")
            print(json.dumps({"case": case, "repeat": i, **metrics}), flush=True)


if __name__ == "__main__":
    main()
