# Speech clarity: Windows CPU and CUDA validation

Run these commands from the repository root using the audio-repair environment.
Keep audio and results outside source control. The local input manifest contains
three entries, `clean`, `fan`, and `babble`, each with `path` (relative to the
manifest) and `sha256` (the WAV file's SHA-256). Use mono files you are licensed
to use; no corpus or model weights are distributed here.

```powershell
python audio-repair\bench\make_set.py C:\bench\manifest.json C:\bench\fixtures
python audio-repair\bench\bench_clarity.py C:\bench\fixtures C:\bench\cpu --device cpu
python audio-repair\bench\bench_clarity.py C:\bench\fixtures C:\bench\legacy --device cuda --legacy
python audio-repair\bench\bench_clarity.py C:\bench\fixtures C:\bench\cuda --device cuda
python audio-repair\bench\equivalence.py C:\bench\fixtures C:\bench\cpu C:\bench\cuda
```

- Each repetition writes `clear.f32`, `result.json`, and `metrics.json`, the last
  with the output SHA-256, stage times, RTF, and allocated/reserved peak VRAM
  (MiB). Models are held between repetitions; a lazy Sidon load is reported too.
- To compare CUDA batch sizes, repeat with `--batch 1` into a separate directory
  and compare it to automatic batching with `equivalence.py --min-si-sdr 60`.
- `--legacy` selects per-window CPU DSP with CUDA inference. To compare against
  the original torchaudio implementation, run the CPU benchmark in a checkout
  of the prior revision using the same fixtures and runtime.
- Use `--cases long --no-sidon` for the one-hour throughput test. For a controlled
  memory-pressure run, use `--memory-fraction 0.1` with `--device cuda` and
  check the report for reduced batches or a complete CPU restart.
- The default is FP32 only. Compare the output hashes of the two repeats for
  determinism. With a cold cache, initial `load` includes model downloads;
  prime the cache before checking the load-time target.
- On ARM64, use `VideoCreator__AudioRepair__Device=cpu` when preparing the
  native CPU environment, and also set `VideoCreator__AudioRepair__Arm64Native=off`
  to prepare the x64 CPU reference under emulation. Run the same fixtures
  with each environment's Python. Keep the thread count identical when
  comparing CPU times (set `OMP_NUM_THREADS` and `MKL_NUM_THREADS`).

## Updating the Windows ARM64 lock

From the repository root, resolve the dependency closure with uv against the
hash-pinned CPython 3.12 ARM64 CPU torch wheel URL from the official PyTorch
CPU index. The bundled soxr wheel is available during resolution but omitted
from the output, as is torch: setup verifies both separately, and verifies
the vendor torchaudio wheel only for CUDA.

```powershell
$cpuWheel = 'torch @ https://download-r2.pytorch.org/whl/cpu/torch-2.15.0%2Bcpu-cp312-cp312-win_arm64.whl#sha256=fe17318e964a6eb4b1380fd6dcd5405264af3e54b10bce7abcce5fa701a3f049'
$cpuWheel | uv pip compile audio-repair\requirements.txt - --python-platform aarch64-pc-windows-msvc --python-version 3.12 --only-binary ':all:' --find-links audio-repair\wheels --no-emit-package torch --no-emit-package soxr --generate-hashes
'clearvoice==0.1.2' | uv pip compile - --python-platform aarch64-pc-windows-msvc --python-version 3.12 --only-binary ':all:' --no-deps --generate-hashes
```

Merge the two outputs, retaining SHA-256 hashes for ARM64-compatible wheels
only (check against the PyPI release metadata). ClearVoice is resolved separately
because its training requirements conflict with its inference environment. Verify
both managed ARM64 environments can install with `--require-hashes --no-deps --only-binary=:all:`
and can run `python -m vcrepair prepare` for their selected device.
