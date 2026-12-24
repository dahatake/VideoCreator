# Speech clarity: Windows x64 CUDA validation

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
- Use `--cases long --no-sidon` for the one-hour throughput test. For a controlled
  memory-pressure run, use `--memory-fraction 0.1` with `--device cuda` and
  check the report for reduced batches or a complete CPU restart.
- The default is FP32 only. Compare the output hashes of the two repeats for
  determinism. With a cold cache, initial `load` includes model downloads;
  prime the cache before checking the load-time target.
