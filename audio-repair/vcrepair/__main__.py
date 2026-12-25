import json
import sys
from importlib.metadata import PackageNotFoundError, version


def main(argv):
    cmd = argv[1] if len(argv) > 1 else ""
    if cmd == "run":
        from .pipeline import run
        with open(argv[2], encoding="utf-8") as f:
            run(json.load(f))
        return 0
    if cmd == "clarity":
        from .clarity import run as clarify
        with open(argv[2], encoding="utf-8") as f:
            clarify(json.load(f))
        return 0
    if cmd in ("check", "prepare"):
        import torch
        info = {"version": __import__("vcrepair").VERSION, "torch": torch.__version__, "cuda": bool(torch.cuda.is_available())}
        if info["cuda"]:
            info["gpu"] = torch.cuda.get_device_name(0)
        if cmd == "prepare":
            device = argv[2] if len(argv) > 2 else ("cuda" if info["cuda"] else "cpu")
            if device not in ("cpu", "cuda"):
                raise ValueError(f"Unknown audio repair device: {device}")
            if device == "cuda":
                if not info["cuda"]:
                    raise RuntimeError("CUDA was selected for audio repair, but PyTorch cannot use it")
                torch.ones(1, device="cuda").item()
            from . import dsp
            dsp.check(device)
            info["dsp"] = "ready"
            try:
                info["torchaudio"] = version("torchaudio")
            except PackageNotFoundError:
                pass
            import numpy as np
            import soxr
            if len(soxr.resample(np.zeros(4800, dtype=np.float32), 48000, 48000 * 1.00001, quality="VHQ")) != 4800:
                raise RuntimeError("Audio timing resampling failed its setup check")
            info["soxr"] = soxr.__version__
            info["timing"] = "ready"
            from .sidon import Sidon
            Sidon(device=device)
            info["device"] = device
            info["models"] = "ready"
            # The clarity is optional: the repair stays usable on a runtime where its model does not load.
            try:
                from .clarity import Denoiser
                Denoiser(device=device)
                info["clarity"] = "ready"
            except Exception as e:  # noqa: BLE001
                info["clarity"] = f"{type(e).__name__}: {e}"[:300]
        print("VC " + json.dumps({"kind": "check", **info}), flush=True)
        return 0
    print("usage: python -m vcrepair run <job.json> | clarity <job.json> | check | prepare", file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
