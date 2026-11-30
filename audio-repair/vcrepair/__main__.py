import json
import sys


def main(argv):
    cmd = argv[1] if len(argv) > 1 else ""
    if cmd == "run":
        from .pipeline import run
        with open(argv[2], encoding="utf-8") as f:
            run(json.load(f))
        return 0
    if cmd in ("check", "prepare"):
        import torch
        info = {"version": __import__("vcrepair").VERSION, "torch": torch.__version__, "cuda": bool(torch.cuda.is_available())}
        if info["cuda"]:
            info["gpu"] = torch.cuda.get_device_name(0)
        if cmd == "prepare":
            from .sidon import Sidon
            Sidon(device="cuda" if info["cuda"] else "cpu")
            info["models"] = "ready"
        print("VC " + json.dumps({"kind": "check", **info}), flush=True)
        return 0
    print("usage: python -m vcrepair run <job.json> | check | prepare", file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
