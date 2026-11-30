"""Audio helpers: float32 raw files, the progress protocol the app reads, and ffmpeg decoding that matches the app's detector."""
import json
import subprocess
import sys

import numpy as np

SR = 48000


def emit(kind, **kw):
    """One JSON line per event on stdout; the app shows `message`/`progress` and keeps the `result`."""
    sys.stdout.write("VC " + json.dumps({"kind": kind, **kw}, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def progress(stage, pct, message):
    emit("progress", stage=stage, progress=round(float(pct), 4), message=message)


def decode(ffmpeg, src, channels, out_path):
    """Same decode as the C# detector (AudioHealth.DecodeArgs), so sample positions agree."""
    subprocess.run([ffmpeg, "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-i", src, "-map", "0:a:0", "-vn",
                    "-ac", str(channels), "-ar", str(SR), "-f", "f32le", "-c:a", "pcm_f32le", out_path], check=True)


def open_f32(path, channels, mode="r"):
    a = np.memmap(path, dtype=np.float32, mode=mode)
    return a.reshape(-1, channels)


def db(v):
    return 20 * np.log10(max(float(v), 1e-9))
