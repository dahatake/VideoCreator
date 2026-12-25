# Speech clearing: PRD and implementation plan for GPU and Windows ARM64

<!-- language-nav -->
[日本語](../../../work/202612241710-SpeechClearImplementation-GPU-ARM64.md) | [English](202612241710-SpeechClearImplementation-GPU-ARM64.md) | [한국어](../../ko/work/202612241710-SpeechClearImplementation-GPU-ARM64.md) | [简体中文](../../zh-CN/work/202612241710-SpeechClearImplementation-GPU-ARM64.md)
<!-- /language-nav -->

| Item | Content |
|---|---|
| Version | 0.2 (2026-12-24, Windows x64 CUDA measurements added to §10) |
| Target feature | Edit setting "Speech clearing" (`speech_clarity`. `SpeechClarity.Version` = 1) |
| Related code | [clarity.py](../../../audio-repair/vcrepair/clarity.py), [sidon.py](../../../audio-repair/vcrepair/sidon.py), [__main__.py](../../../audio-repair/vcrepair/__main__.py), [AudioRepair.cs](../../../src/VideoCreator.Core/Audio/AudioRepair.cs), [PipelineRunner.cs](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs) |
| Related requirements | PRD NFR-MNT-01 (Windows 11 x64/arm64), NFR-PERF-01 and 05, NFR-REL-02 and 04 |
| Structure | §1 Current state and confirmed facts → §2 Measurement definitions → §3 PRD-A (GPU) → §4 PRD-B (ARM64) → §5 Design → §6 Implementation plan → §7 Tests and verification → §8 Risks → §9 Document updates |

---

## 0. Conclusion

1. **GPU**: The current implementation already runs on CUDA, but it processes windows (4 seconds) one at a time, and builds the features and STFT on the CPU before sending them to the GPU. First we build a measurement mechanism and measure the current speed. Then we introduce GPU-side features and batch processing of windows **while keeping results identical to the CPU (equivalence in §2.3)**. fp16 is decided only after measuring the quality difference, and is off by default.
2. **ARM64**: On ARM64 machines without an NVIDIA GPU (such as Snapdragon X), we currently run x64 Python and PyTorch under emulation. PyTorch has native Windows ARM64 CPU builds (2.7.0–2.16.0), but **torchaudio has no Windows ARM64 build** (confirmed on both PyPI and download.pytorch.org). Our own code uses torchaudio in only 4 places, so we **replace them with `vcrepair/dsp.py`, which implements the same computations with PyTorch alone**, and add a native `env-arm64-cpu`. Emulated execution remains as a fallback for when preparation of the native build fails.
3. The ARM64 + NVIDIA combination (`env-arm64-cu134`) can already be selected, but has not been run on real hardware. We will obtain suitable hardware and pass the acceptance tests.
4. NPU (QNN) and DirectML are an optional stage (Phase 5) to be decided after 1–3 above are finished. This is because only the mask-estimation part has to be exported to ONNX, and quantization may degrade quality.

---

## 1. Current state and confirmed facts

### 1.1 How the runtime environment is chosen (`PythonAudioRepairer.SelectSetupRuntime`)

| PC | Environment name | Python | PyTorch / torchaudio | Source | Confirmed on real hardware |
|---|---|---|---|---|---|
| Windows x64, no CUDA | `env-x64-cpu` | x86_64 | 2.6.0 / 2.6.0 (cpu) | download.pytorch.org | Done (i7-13800H) |
| Windows x64, NVIDIA (CC 5–9, driver ≥ 12.4) | `env-x64-cu124` | x86_64 | 2.6.0 / 2.6.0 (cu124) | download.pytorch.org | **Unconfirmed** (can be confirmed with RTX 4060 Laptop, CC 8.9) |
| Windows x64, NVIDIA (CC 5–9, driver ≥ 11.8) | `env-x64-cu118` | x86_64 | 2.6.0 / 2.6.0 (cu118) | download.pytorch.org | Unconfirmed |
| Windows x64, NVIDIA (CC 10/12, driver ≥ 12.8) | `env-x64-cu128` | x86_64 | 2.7.1 / 2.7.1 (cu128) | download.pytorch.org | Unconfirmed |
| Windows ARM64, NVIDIA (CC 8.9 or later / 10.3 or later / 12.x, driver ≥ 13.4) | `env-arm64-cu134` | aarch64 | 2.14.0 / 2.11.0 (cu134) | pypi.nvidia.com/nvtorch_oot | **Unconfirmed** |
| Windows ARM64, no CUDA | `env-x64-cpu` (emulated) | **x86_64** | 2.6.0 / 2.6.0 (cpu) | download.pytorch.org | **Unconfirmed** |

- Environments are created with uv (Python 3.12). PyTorch wheels are checked against the SHA-256 published by the distributor. For ARM64, the bundled soxr wheel is used (`audio-repair/wheels/soxr-1.1.0-cp312-abi3-win_arm64.whl`).
- When preparation finishes, `ready-v{EnvVersion}.{SetupRevision}-{環境名}-{torch}.json` is written. Currently `EnvVersion` = 1 and `SetupRevision` = 3.
- `prepare` returns the PyTorch and torchaudio versions and tags, `device`, and whether CUDA is available. `ValidatePreparedWorker` checks that these match the selected environment.

### 1.2 Facts confirmed with the distributors (as of 2026-12-24)

| Item | Result | How confirmed |
|---|---|---|
| PyTorch Windows ARM64 CPU build | cp312 win_arm64 exists for 2.7.0–2.16.0 (except 2.11) | Listing at `https://download.pytorch.org/whl/cpu/torch/` |
| PyTorch Windows ARM64 build (PyPI) | None (2.16.0 is win_amd64 only) | PyPI JSON API |
| torchaudio Windows ARM64 build | **Neither on PyPI nor on download.pytorch.org** | Same as above |
| numpy 2.5.5, scipy 1.18.1, soundfile 0.14.0 | win_arm64 builds exist (cp312) | PyPI JSON API |
| tokenizers, safetensors, hf-xet, pyyaml, regex, charset-normalizer, sentencepiece, psutil | win_arm64 builds exist | Same as above |
| transformers, huggingface_hub, einops, rotary-embedding-torch, torchinfo, yamlargparse, pystoi, protobuf | Pure Python (`none-any`) | Same as above |
| soxr | No win_arm64 build (already handled with our own bundled build) | Same as above |
| onnxruntime 1.32.0, onnxruntime-qnn 2.9.0 | win_arm64 builds exist (cp312) | Same as above |
| onnxruntime-directml 1.24.4 | No win_arm64 build | Same as above |
| Future of torchaudio | Maintenance only from 2.9. Most of `compliance.kaldi` and `functional` remain. I/O moves to TorchCodec | [pytorch/audio#3902](https://github.com/pytorch/audio/issues/3902) |
| What clearvoice 0.1.2 loads | `clearvoice/__init__.py` → `network_wrapper.py` (argparse, json, yamlargparse, torch.nn) → `models/mossformer2_se/*` (torch, einops, rotary_embedding_torch). This path **does not load torchaudio** (torchaudio is used by `utils/decode*.py` and `dataloader`, which the current implementation does not load) | Unpacked the wheel and checked the import statements |

**Places where our own code uses torchaudio** (4 in total)

| Location | Function | Purpose |
|---|---|---|
| `clarity.py` `Denoiser._segment` | `compliance.kaldi.fbank` | Input to MossFormer2 (60-dimensional mel). dither = 1.0 |
| Same as above | `functional.compute_deltas` ×2 | Δ and ΔΔ |
| `sidon.py` `Sidon.to_16k` | `functional.highpass_biquad` (50 Hz), `functional.resample` (→16 kHz) | Sidon preprocessing |
| `__main__.py` `prepare` | `functional.resample` | Preparation check |

### 1.3 Likely slow spots on the GPU (what the code tells us)

| # | Location | Content | Impact |
|---|---|---|---|
| G1 | `Denoiser.enhance` | Processes 4-second windows (shifted by 3 seconds) one at a time (batch 1) | About 1,200 model calls for 60 minutes of audio. GPU parallelism cannot be fully used |
| G2 | `Denoiser._segment` | Computes fbank, Δ, STFT and iSTFT on the CPU, sends the features to the GPU and brings the mask back to the CPU | Each window is computed on the CPU, with 2 round trips to the GPU |
| G3 | Same as above | Fixes the CPU random state with `torch.manual_seed(seed)` to generate the dither | If features are built on the GPU, the random numbers change and results diverge from the CPU (addressed in §5.1) |
| G4 | `Sidon.restore` | Processes every 96 seconds. Used only when bandwidth is below 7 kHz | For telephone-band recordings it may take most of the processing time |
| G5 | `finish`, `extend_band`, `stoi` | CPU processing with numpy and scipy (FIR has 4,095 taps, STOI per 10 seconds) | Their share of processing time is measured in Phase 0. Whether they become GPU targets is decided from that result |
| G6 | `clarify_channel` | Holds several float32 copies of a whole channel (x, d, y, low band, high band) | For 3 hours of audio, a single copy exceeds 2 GB, exceeding NFR-PERF-05 (4 GB). A separate issue from GPU and ARM64 (§8 R-9) |

### 1.4 What is still unknown

- U-1: Per-stage speed (RTF) and peak VRAM usage on the RTX 4060 Laptop (8 GB)
- U-2: How much the output differs between CPU and CUDA (whether it meets the criteria in §2.3)
- U-3: Speed on Snapdragon X under x64 emulation. Whether x64 PyTorch (MKL, oneDNN) runs AVX/AVX2 code paths under emulation
- U-4: Speed of native ARM64 PyTorch (CPU), and whether it produces the same results as x64
- U-5: Whether MossFormer2, Sidon's TorchScript, `compute_deltas` etc. run on `env-arm64-cu134` (torch 2.14 / torchaudio 2.11)
- U-6: Whether Sidon's TorchScript (`feature_extractor_cpu.pt`, `decoder_cpu.pt`) can be loaded by ARM64 PyTorch

---

## 2. Terms and measurement definitions

### 2.1 Speed

- **RTF** (real-time factor) = processing time ÷ audio length. Measured per channel. When the 2 channels have different content, we also record the value obtained by summing the time for both channels and dividing by the audio length (stereo RTF).
- **First run**: time including model loading. **Subsequent runs**: time when the same processing continues in the same process. Targets are judged on the subsequent-run values, and a separate upper limit is set for the first-run time.
- Stages: `load` (model loading), `features` (fbank, Δ, STFT), `model` (MossFormer2), `istft_ola` (iSTFT, overlap-add), `sidon`, `extend` (decision to extend the band), `finish` (HPF, EQ, de-esser), `io` (input/output)
- GPU time is measured with `torch.cuda.synchronize()` in between. For VRAM, `torch.cuda.max_memory_allocated()` and `max_memory_reserved()` are recorded.

### 2.2 Quality (synthetic evaluation set)

- Using 5 conditions created by adding noise etc. to clean speech (ventilation fan + hum 5 dB, babble of talking 5 dB, reverb RT60 0.6 s + noise 15 dB, telephone band + noise 20 dB, no noise), we measure SI-SDR, STOI, ESTOI, and log-spectral distance (LSD) in 4–12 kHz.
- The baseline is the result of the current CPU build (`env-x64-cpu`) (e.g. ventilation fan + hum: SI-SDR 15.4 dB, ESTOI 0.93; telephone band: LSD 6.9 dB).

### 2.3 Equivalence (same results in any environment)

Even if the environment or device differs, the same input must produce **output that can be considered the same**, judged by the following 3 checks.

| Check | Criterion | Reason |
|---|---|---|
| E-1 Waveform | SI-SDR against the baseline (`env-x64-cpu`) output is **40 dB or more** (per channel) | A difference of −40 dB or less is inaudible. Differences in floating-point evaluation order are allowed |
| E-2 Metrics | Differences from the baseline for each metric in §2.2 are within SI-SDR ±0.1 dB, STOI/ESTOI ±0.005, LSD ±0.3 dB | Confirms quality has not changed |
| E-3 Decisions | Whether to extend the band (`applied`, `blocks_used`), `presence_db` (±0.05 dB), and `deessed_ms` (±5%) are the same as the baseline | Confirms no decision flipped near a threshold |

- Output processed twice in the same environment must be **bit-identical** (determinism). On CUDA we set `torch.backends.cudnn.deterministic = True` and `benchmark = False`; if outputs still differ, we record the difference within the E-1 range and decide whether to accept it.
- Clearing results are saved and reused in folders such as `audio-clarity-v1`, and the device is not part of the cache key. As long as E-1–E-3 are met, there is no problem reusing results produced on the CPU on a PC with a GPU. Changes that do not meet them bump `SpeechClarity.Version`.

---

## 3. PRD-A: Speeding up with a GPU (NVIDIA CUDA)

### 3.1 Purpose

For a 60-minute recording of 2 people (left and right channels have different content) with clearing on, the CPU takes about 3–4 hours (RTF 1.5–1.9 × 2 channels). On PCs with an NVIDIA GPU, we bring this time closer to the overall generation target (NFR-PERF-01: p50 15 minutes) **while keeping audio quality the same as the CPU build**.

### 3.2 In scope and out of scope

- In scope: NVIDIA GPUs on Windows x64 (`env-x64-cu118`, `cu124`, `cu128`). The reference machine is the RTX 4060 Laptop (8 GB, CC 8.9). The minimum requirement is 4 GB VRAM.
- Out of scope: AMD and Intel GPUs (DirectML, ROCm), macOS MPS, Linux CUDA. These are handled in Phase 5 or a separate plan. NVENC for final export is also out of scope (to prioritize the determinism of NFR-REL-04).

### 3.3 User stories

- US-G1: On a PC with a GPU, turning clearing on does not greatly lengthen the generation wait.
- US-G2: Even if the GPU is used by other processing or VRAM is insufficient, clearing finishes without failing (it may be slower).
- US-G3: Before starting generation, I can see the approximate time clearing will take and whether it will be processed on the GPU or the CPU.

### 3.4 Functional requirements

| ID | Requirement | Priority |
|---|---|---|
| FR-CLG-01 | Compute features (fbank, Δ, ΔΔ), STFT, mask application and iSTFT on the same device as the model. Generate the dither random numbers on the CPU in the same order as now and then send them, so that results are equivalent to the CPU build (§5.1) | M |
| FR-CLG-02 | Pass windows to the model together (in batches). The batch size is determined from free VRAM and the "VRAM per window" measured in Phase 0 (upper limit 32, lower limit 1) | M |
| FR-CLG-03 | If it fails because VRAM is insufficient (`torch.cuda.OutOfMemoryError`), call `empty_cache()`, halve the batch and retry from the same window. If it fails even at 1, process that audio on the CPU from the beginning and show the reason in a warning | M |
| FR-CLG-04 | Also run Sidon (band extension) on the same GPU. If VRAM is insufficient, switch to the CPU just as in FR-CLG-03 | M |
| FR-CLG-05 | Half precision (fp16 / bf16 autocast) is **off by default**. Only if Phase 1 evaluation meets E-1–E-3 is it made available via `auto` of `AudioRepair:ClarityPrecision` (`fp32` / `auto`) | S |
| FR-CLG-06 | Record the processing device, GPU name, batch size, peak VRAM usage and per-stage time in the clearing result (`SpeechClarityReport`) and the log. If it switched to the CPU, also record the reason | M |
| FR-CLG-07 | Before starting generation in a project with clearing on, show the estimated time and device (e.g. "about 6 minutes on GPU", "about 2 hours on CPU"). The estimate is calculated from the material length, the number of channels to process, and the RTF last measured on that PC. On PCs not yet measured, use standard values for the same kind of device | S |
| FR-CLG-08 | While clearing is processed on the GPU, do not run other processing that uses the same GPU (such as DirectML face detection) at the same time. Keep the current order (finish clearing at the start of generation, then analyze) and confirm it with tests | M |

### 3.5 Non-functional requirements

| ID | Item | Target | How measured |
|---|---|---|---|
| NFR-CLG-01 | RTF of the denoising stages (`features`–`istft_ola`) (subsequent runs, RTX 4060 Laptop) | **0.05 or less** (3 minutes or less for 1 channel of 60-minute audio) | `bench_clarity.py`, 60-minute synthetic audio |
| NFR-CLG-02 | RTF of the whole clearing (without Sidon) | **0.10 or less** | Same as above |
| NFR-CLG-03 | RTF of the whole clearing (when Sidon is used for telephone band) | **0.30 or less** | Telephone-band condition |
| NFR-CLG-04 | First-run model loading | 30 seconds or less (SSD, models already downloaded) | `load` time |
| NFR-CLG-05 | Peak VRAM usage | Runs on a 4 GB GPU. On 8 GB, 70% or less of free capacity | `max_memory_reserved` |
| NFR-CLG-06 | Quality | Meets E-1–E-3 in §2.3 (equivalent to the CPU build) | `equivalence.py` |
| NFR-CLG-07 | Determinism | Output processed twice in the same environment is bit-identical (if not possible, record within the E-1 range) | Same as above |
| NFR-CLG-08 | CPU build speed | No slower than now (RTF degradation within 5%). If batching also speeds up the CPU, use it | `bench_clarity.py --device cpu` |

> The target numbers are provisional. They will be reviewed after measuring the current state in Phase 0, and finalized by bumping this document's version. If NFR-CLG-01 is already met, Phase 1 will consist only of FR-CLG-03, 06 and 07.

### 3.6 Acceptance tests

| ID | Given | When | Then |
|---|---|---|---|
| AT-CLG-01 | RTX 4060 Laptop, `env-x64-cu124`, the 5 evaluation-set conditions (60 seconds each) and 60-minute synthetic audio | Run `bench_clarity.py` on CPU and CUDA | NFR-CLG-01–05 are met, and E-1–E-3 are met for all 5 conditions |
| AT-CLG-02 | Same as above | Run twice on CUDA | Output SHA-256 matches (NFR-CLG-07) |
| AT-CLG-03 | VRAM is artificially limited (`torch.cuda.set_per_process_memory_fraction(0.1)`) | Run clearing | It completes with a smaller batch or completes after switching to the CPU. The reason for switching is recorded in the result, and the output meets E-1–E-3 |
| AT-CLG-04 | In the app, generate from 2-channel 10-minute material with clearing on | Start generation | The estimated time and device are shown before starting. The GPU name, batch size, VRAM and per-stage time are recorded in the log and `SpeechClarityReport` |
| AT-CLG-05 | A PC with `Device=cpu` specified | Generate from the same material | Processed on the CPU, and the result is the same as the CPU result of AT-CLG-01 |
| AT-CLG-06 | A clearing result produced on the GPU is in the cache | Set `Device=cpu` and generate from the same material | The cache is reused and clearing is not redone |

---

## 4. PRD-B: Running on Windows ARM64

### 4.1 Purpose

The PRD lists Windows 11 arm64 as a supported OS (NFR-MNT-01), but clearing has never been run on ARM64, and on ARM64 machines without an NVIDIA GPU, x64 PyTorch runs under emulation. We make clearing finish on ARM64 machines too **with the same audio quality as x64 and in practical time**, and confirm this on real hardware.

### 4.2 In scope and out of scope

- In scope 1: CPUs of the Snapdragon X series (X Elite / X Plus, Windows 11 24H2 or later).
- In scope 2: Windows ARM64 with an NVIDIA GPU (meeting the conditions of `env-arm64-cu134`).
- Out of scope (decided in Phase 5): Snapdragon NPU (QNN) and GPU (Adreno, DirectML). macOS (arm64) and Linux (aarch64).

### 4.3 User stories

- US-A1: On a Snapdragon PC, generating with clearing on gives results with the same audio quality as on an x64 PC.
- US-A2: Even if the ARM64 components cannot be downloaded or preparation fails, processing can continue under emulation.
- US-A3: Even on a PC that has already downloaded the emulation environment (about 3 GB), I can move to the native environment without effort. The space of environments no longer needed can be deleted after confirmation.

### 4.4 Functional requirements

| ID | Requirement | Priority |
|---|---|---|
| FR-CLA-01 | Replace the 4 places that use torchaudio with `vcrepair/dsp.py` written with PyTorch alone (kaldi-compatible fbank, `compute_deltas`, `highpass_biquad`, `resample`). **Use the same implementation in all environments**. Confirm with tests that it matches the output of torchaudio 2.6.0 within the tolerance (§5.1) | M |
| FR-CLA-02 | On Windows ARM64 without an NVIDIA GPU, choose the native `env-arm64-cpu` (Python is `cpython-3.12-windows-aarch64-none`, torch is the `+cpu` win_arm64 build, torchaudio is not installed). Display it as "For CPU (ARM64)" | M |
| FR-CLA-03 | If preparation of `env-arm64-cpu` fails (download failure, wheel not found, `prepare` check failed), show the reason in the log and progress, and prepare again with the current `env-x64-cpu` (emulated). If the setting `AudioRepair:Arm64Native` (`auto` / `off`, default `auto`) is `off`, use emulation from the start | M |
| FR-CLA-04 | Only for the ARM64 environment, install dependencies from a **version-pinned lock file** (`audio-repair/requirements-win-arm64.lock`, with SHA-256 for each wheel). The lock file is created on an x64 PC with `uv pip compile --python-platform aarch64-pc-windows-msvc --only-binary :all: --generate-hashes`. soxr uses the bundled wheel | M |
| FR-CLA-05 | In environments without torchaudio, `prepare` does not check torchaudio. Instead it checks `dsp.resample` and `dsp.fbank` (summary values of the output for a known input). `ValidatePreparedWorker` does not check the torchaudio version in environments where `AudioVersion` is null (using the current branch) | M |
| FR-CLA-06 | Confirm `env-arm64-cu134` (ARM64 + NVIDIA) on real hardware. MossFormer2, Sidon's CUDA TorchScript and `dsp.py` must run, and the PRD-A acceptance tests (AT-CLG-01–03) must be met | M |
| FR-CLA-07 | Show unused environment folders (e.g. `env-x64-cpu` after moving to native) with their size in the audio repair section of the settings screen, and allow them to be deleted after confirmation. Do not delete automatically | C |
| FR-CLA-08 | Apply FR-CLG-06 and 07 (recording and showing device and time) on ARM64 too. Under emulation, also show that it is "emulated" | M |

### 4.5 Non-functional requirements

| ID | Item | Target | How measured |
|---|---|---|---|
| NFR-CLA-01 | Quality | Both native ARM64 and emulation meet E-1–E-3 in §2.3 against the x64 baseline | `equivalence.py` |
| NFR-CLA-02 | Speed (Snapdragon X Elite, native CPU, without Sidon, subsequent runs) | RTF of the whole clearing **2.0 or less** (about the same as x64 i7-13800H) | `bench_clarity.py` |
| NFR-CLA-03 | Native vs. emulation | Native RTF is **0.7× or less** of emulation (30% or more faster). If not met, decide which one is the default based on the measurements and record it in this document | Same as above |
| NFR-CLA-04 | Determinism | Output processed twice in the same environment is bit-identical | Same as above |
| NFR-CLA-05 | Download size | `env-arm64-cpu` totals 1.5 GB or less (the CPU build of PyTorch is smaller than the CUDA build) | Size of the environment folder |
| NFR-CLA-06 | Supply-chain safety | All wheels are verified by SHA-256 (PyTorch against the distributor's published values, others against the lock file, soxr against the bundled fixed value) | Tests and preparation log |
| NFR-CLA-07 | Existing repair features | Audio repair that uses the same environment (gap filling, Sidon repair) also gives the same results on ARM64 as on x64 (E-1 met in the existing repair evaluation) | Repair evaluation |

### 4.6 Acceptance tests

| ID | Given | When | Then |
|---|---|---|---|
| AT-CLA-01 | x64 PC, torchaudio 2.6.0 | Run `test_dsp.py` | `dsp.fbank`, `compute_deltas`, `highpass_biquad` and `resample` match torchaudio within tolerance |
| AT-CLA-02 | Snapdragon X, no NVIDIA, no audio repair environment | Generate in the app with clearing on | `env-arm64-cpu` is prepared (progress shows "For CPU (ARM64)"). Clearing finishes, and E-1–E-3 and NFR-CLA-02 are met on the evaluation set |
| AT-CLA-03 | Same as above, with `env-x64-cpu` already prepared (`ready-v1.3-env-x64-cpu-2.6.0.json` exists) | Update the app to the new version and generate | `env-arm64-cpu` is newly prepared and used. `env-x64-cpu` is not deleted, and is shown on the settings screen as an "unused environment" |
| AT-CLA-04 | Same as above, ARM64 wheels cannot be downloaded (source is blocked) | Generate | The reason is shown, preparation is redone under emulation, and clearing finishes. Output meets E-1–E-3 |
| AT-CLA-05 | `AudioRepair:Arm64Native=off` | Generate | The emulation environment is used from the start |
| AT-CLA-06 | Snapdragon X | Run `bench_clarity.py` under both emulation and native | RTF and per-stage time of both are recorded, and NFR-CLA-03 is judged |
| AT-CLA-07 | ARM64 + NVIDIA (hardware meeting the conditions) | Run AT-CLG-01–03 | All pass |

---

## 5. Design

### 5.1 `vcrepair/dsp.py`: the same computations without torchaudio

The relevant parts of torchaudio (BSD-2-Clause) are rewritten with PyTorch alone. The original copyright notice and license text are kept at the top of the ported file.

| Function | Reference implementation | What must be preserved | Tolerance (vs. torchaudio 2.6.0) |
|---|---|---|---|
| `fbank(x, generator, device)` | `torchaudio.compliance.kaldi.fbank` | Frame extraction (`snip_edges=True`) → dither (`randn` generated in the shape frames × window length) → DC removal → pre-emphasis 0.97 → Hamming window → 2,048-point FFT (rounded up to a power of 2) → power → kaldi mel (low 20 Hz, high Nyquist) → `log(max(eps, ·))` | With dither = 0, max absolute error ≤ 1e-4. With dither = 1, also ≤ 1e-4 if the same random numbers are used |
| `deltas(x)` | `functional.compute_deltas` (`win_length=5`, `mode="replicate"`) | Coefficients are (−2…2)/10 | ≤ 1e-6 |
| `highpass_biquad(x, sr, f)` | `functional.highpass_biquad` (Q = 0.707) | Same coefficient formula, and the same behavior of `lfilter` clamping output to [−1, 1] | ≤ 1e-5 |
| `resample(x, 48000, 16000)` | `functional.resample` (`sinc_interp_hann`, `lowpass_filter_width=6`, `rolloff=0.99`) | Same window construction and edge handling (padding) | ≤ 1e-6 |

**Dither random numbers**: currently, right after `torch.manual_seed(seed)`, kaldi's fbank generates `torch.randn(496, 1920)` (frames × window length) on the CPU. `dsp.fbank` uses `torch.Generator("cpu").manual_seed(seed)` to **generate random numbers of the same shape and in the same order on the CPU first**, then sends them to the computing device. This gives the same random numbers on CPU, CUDA and ARM64 alike (G3), without changing the global random state. Since this creates 496 frames × 1,920 float32 values (about 3.8 MB) per window, the transfer time is also measured in Phase 0.

### 5.2 Batch processing of windows

```
enhance(x):
  starts = window_starts(n)               # 今と同じ
  for batch in chunks(starts, B):
      seg   = stack(x[s:s+WINDOW] for s in batch) * 32768      # (B, WINDOW)、device へ
      noise = stack(randn_cpu(seed=i) for i in batch)          # 今と同じ seed = 窓の番号
      feats = dsp.fbank(seg, noise) → deltas → cat              # (B, T, 180)
      mask  = model(feats)[-1]                                  # (B, F, T) を想定（Phase 0 で形を確認）
      spec  = stft(seg) ; y = istft(spec * mask)                # (B, WINDOW)
      out  += y * window_weight(starts, i)  （CPU で重ね合わせ）
```

(Comments in the code block: `今と同じ` = same as now; `device へ` = to the device; `今と同じ seed = 窓の番号` = same as now, seed = window index; `(B, F, T) を想定（Phase 0 で形を確認）` = (B, F, T) assumed (shape confirmed in Phase 0); `CPU で重ね合わせ` = overlap-add on the CPU.)

- First we verify whether MossFormer2's `TestNet` works correctly with batches larger than 1 (handling of padding and the batch dimension) by comparing the outputs of batch 1 and batch B (aiming for 60 dB or more on E-1).
- Only the last window starts at `n − WINDOW`, but its length is the same, so it can be put in the same batch. When `n ≤ WINDOW`, the current processing is kept.
- Batch size B is `min(32, floor(空き VRAM × 0.6 ÷ 1 窓あたりの VRAM))` (free VRAM × 0.6 ÷ VRAM per window). VRAM per window is measured in Phase 0 and made a constant.
- We measure whether making B larger than 1 also speeds up the CPU, and if so we use it on the CPU too (NFR-CLG-08).

### 5.3 Half precision (AMP)

- Apply `torch.autocast("cuda", dtype=torch.float16)` only to the model call, keeping features, STFT and mask application in fp32.
- Keep it as an `auto` option only if it meets E-1–E-3 on the evaluation set and improves speed by 1.3× or more (FR-CLG-05). Otherwise, the feature is not added.

### 5.4 Runtime environment selection (after the change)

| PC | Before | After |
|---|---|---|
| Windows ARM64, no NVIDIA | `env-x64-cpu` (emulated) | **`env-arm64-cpu`** (torch `+cpu` win_arm64, no torchaudio). On failure and when `Arm64Native=off`, `env-x64-cpu` |
| Others | No change | No change (torchaudio stays installed, but the code does not use it) |

- Add an "environment to use on failure" (`Fallback`) to `SetupRuntime`. When preparation fails, `EnsureReadyAsync` prepares again once with `Fallback` and records the result in `fallback-{環境名}.json`. From then on, `Fallback` is used until preparation of the native environment is retried (on app update, or when the user acts on the settings screen).
- The PyTorch version of `env-arm64-cpu` is chosen in Phase 2 from versions that have a win_arm64 cp312 build under `cpu` on download.pytorch.org. Candidates are 2.9.1 and the latest 2.16.0. We choose the newest version on which clearvoice 0.1.2, `rotary-embedding-torch==0.8.3` and Sidon's TorchScript run and which meets E-1–E-3 in evaluation.
- The source is `https://download.pytorch.org/whl/cpu/` (with SHA-256). `FetchTorchWheelAsync` currently picks nvtorch_oot when `WheelPlatform == "win_arm64"`, so it is changed so that `SetupRuntime` carries the source.
- `SetupRevision` stays at 3 and `EnvVersion` stays at 1. Since only a new environment name is added, the ready file name differs and existing environments are not affected. torchaudio is not removed from the current x64 environments (to avoid re-downloading 3 GB).

### 5.5 Information recorded in the clearing result

Add the following to `SpeechClarityReport` and the `clarity` result JSON (the current `Device` and `Seconds` are kept).

```json
{"runtime": {"env": "env-arm64-cpu", "torch": "2.9.1+cpu", "arch": "arm64", "emulated": false,
             "gpu": null, "batch": 8, "precision": "fp32", "fallback": null},
 "timing": {"load": 4.1, "features": 12.0, "model": 140.2, "istft_ola": 6.3, "sidon": 0, "extend": 0, "finish": 9.8},
 "vram_peak_mb": null, "rtf": 0.94}
```

- The estimated time (FR-CLG-07) is calculated by saving "the median RTF of the last 5 runs per environment name, device and with/without Sidon" in `{データフォルダー}/audio-repair/rtf.json` (`{データフォルダー}` = data folder). On PCs with nothing saved, the values measured in Phases 0 and 2 of §6 are used as standard values.

### 5.6 Phase 5 (optional): NPU and DirectML

- The target is only the mask-estimation part of MossFormer2 (input is the 180-dimensional features, output is the mask). STFT, features and overlap-add continue to use the current Python.
- Procedure: `torch.onnx.export` (opset 17, fixed batch dimension) → check E-1–E-3 with onnxruntime CPU → for QNN HTP (NPU), apply QDQ quantization (uint16 activations, uint8 weights) and then check E-1–E-3 and speed → also check with QNN GPU (fp16).
- To avoid starting without a deadline, the condition for starting is defined as follows: as a result of Phase 2, native CPU RTF exceeds 1.0, and Snapdragon users request more speed. Since onnxruntime-directml has no win_arm64 build, DirectML is judged separately, for x64 AMD and Intel GPUs.

---

## 6. Implementation plan

At the end of each Phase, confirm that the Phase's acceptance tests have passed before moving on.

### Phase 0: Measurement mechanism and understanding the current state (x64 development machine, RTX 4060 Laptop)

| # | Work | Deliverable |
|---|---|---|
| 0-1 | Add a script that builds the evaluation set. Clean speech and noise are not put in the repository but specified in a list with SHA-256 (`audio-repair/bench/manifest.json`). Choose Japanese speech and noise corpora with licenses that allow commercial use (candidates: JVS, DEMAND, MUSAN; check the licenses before adopting). The 60-minute audio is made by concatenating evaluation speech | `audio-repair/bench/make_set.py`, `manifest.json` |
| 0-2 | Benchmark: output per-stage time (§2.1), RTF, peak VRAM, and first-run and subsequent-run time as JSON. Allow `--device`, `--batch`, `--precision`, `--cases` and `--repeat` to be specified | `audio-repair/bench/bench_clarity.py` |
| 0-3 | Equivalence check: compare 2 output folders, judge E-1–E-3, and output a table | `audio-repair/bench/equivalence.py` |
| 0-4 | Add per-stage timing to `clarity.py` (`time.perf_counter`, with synchronization in between on CUDA). Put the results in `info["timing"]` | `clarity.py` |
| 0-5 | Prepare `env-x64-cpu` and `env-x64-cu124`, and measure with the 5 conditions and 60-minute audio. Record the current values (U-1, U-2) in §10 | Measurement results |
| 0-6 | Review the targets in §3.5 with the measured values, and bump this document's version | This document |

Completion criterion: the current RTF, VRAM and E-1–E-3 results for CPU and CUDA have been recorded.

### Phase 1: Speeding up with the GPU

| # | Work | Target files |
|---|---|---|
| 1-1 | Create `dsp.py` (§5.1). Compare it with torchaudio 2.6.0 in `test_dsp.py` (skipped in environments without torchaudio) | `vcrepair/dsp.py`, `tests/test_dsp.py` |
| 1-2 | Replace `Denoiser._segment` with `dsp`. Generate the dither random numbers on the CPU. Confirm that on the CPU the output is bit-identical to the current output, or 60 dB or more on E-1 | `clarity.py` |
| 1-3 | Compute features, STFT and iSTFT on the same device as the model (FR-CLG-01) | `clarity.py` |
| 1-4 | Batch processing (§5.2). First compare the outputs of batch 1 and B. Determine B from VRAM | `clarity.py`, `tests/test_clarity.py` |
| 1-5 | Retry on insufficient VRAM and switching to the CPU (FR-CLG-03, 04). Add the same handling to Sidon | `clarity.py`, `sidon.py` |
| 1-6 | Determinism settings (`cudnn.deterministic`) and AT-CLG-02 | `clarity.py` |
| 1-7 | Evaluate AMP (§5.3). Add `ClarityPrecision` only if the conditions are met | `clarity.py`, `AudioRepairOptions` |
| 1-8 | Add more information to the result (§5.5). Read it on the C# side and put it in the log and `SpeechClarityReport` | `clarity.py`, `AudioRepair.cs`, `Models.cs` |
| 1-9 | Show the estimated time (FR-CLG-07). On the generation start screen, show "device and estimated time" when clearing is on. Wording uses `trUi` keys in 4 languages | `PipelineRunner.cs`, `Api.cs`, `app.js`, UI translations |
| 1-10 | Run AT-CLG-01–06 and record the results in §10 | — |

### Phase 2: Native ARM64 CPU

| # | Work | Target files |
|---|---|---|
| 2-1 | Confirm on an x64 PC that dependencies can be resolved: `uv pip compile requirements.txt --python-platform aarch64-pc-windows-msvc --python-version 3.12 --only-binary :all:` (excluding soxr; torch refers to download.pytorch.org/whl/cpu). If resolved, turn it into a lock file with hashes (FR-CLA-04) | `audio-repair/requirements-win-arm64.lock` |
| 2-2 | Replace `to_16k` in `sidon.py` and the check in `__main__.py` with `dsp`. Add the branch in `prepare` for when torchaudio is absent (FR-CLA-05) | `sidon.py`, `__main__.py`, `tests/test_device.py` |
| 2-3 | Add `env-arm64-cpu` to `SelectSetupRuntime`, and give `SetupRuntime` a source and `Fallback`. Add the `Arm64Native` setting | `AudioRepair.cs`, `AudioRepairOptions` |
| 2-4 | In `EnsureReadyAsync`, add re-preparation with `Fallback` when preparation fails, and its record (`fallback-*.json`) (FR-CLA-03) | `AudioRepair.cs` |
| 2-5 | On ARM64, install from the lock file with `--require-hashes` instead of requirements | `AudioRepair.cs` |
| 2-6 | Measure both emulation and native on a real Snapdragon X (U-3, U-4, U-6). Check E-1–E-3 with the candidate PyTorch versions (2.9.1, 2.16.0) and decide the version | Measurement results |
| 2-7 | Depending on the measurements, tune the PyTorch thread count (`torch.set_num_threads`, based on the number of performance cores) and the CPU batch size | `clarity.py` |
| 2-8 | Run AT-CLA-01–06 and record the results in §10 | — |
| 2-9 | Show and delete unused environments (FR-CLA-07. Priority C. Do it if time permits) | `Api.cs`, `app.js` |

### Phase 3: ARM64 + NVIDIA (`env-arm64-cu134`)

| # | Work |
|---|---|
| 3-1 | Obtain hardware that meets the conditions (Windows ARM64 with NVIDIA CC 8.9 or later / 10.3 or later / 12.x, driver ≥ 13.4). If it cannot be obtained, leave this Phase in the document as "unconfirmed", and tell users that it can be used with `Device=cpu` |
| 3-2 | Preparation (U-5): confirm downloading torch 2.14.0 / torchaudio 2.11.0, passing `prepare`, and loading Sidon's CUDA TorchScript |
| 3-3 | Run AT-CLG-01–03 and AT-CLA-07. Confirm that the Phase 1 changes (`dsp`, batching, switching on insufficient VRAM) work as-is |

### Phase 4: Documentation and finishing

| # | Work |
|---|---|
| 4-1 | Add FR-CLG, FR-CLA, NFR and AT to the PRD and write the revision history (§9) |
| 4-2 | Update the implementation document (docs/IMPLEMENTATION.md) and the user-facing documents (technical reference, troubleshooting, settings), and reflect the same changes in en / ko / zh-CN of users-guide |
| 4-3 | Run `node scripts/verify-localized-docs.mjs` and `node ui/verify-localization.mjs` |

### Phase 5 (optional): NPU and DirectML

Start as a separate plan only if the start condition in §5.6 is met.

### Order of work and estimates

| Phase | Prerequisites | Estimate (1 person) |
|---|---|---|
| 0 | None | 2–3 days |
| 1 | 0 | 4–6 days |
| 2 | 1-1, 1-2 (`dsp.py`), a real Snapdragon X | 4–5 days |
| 3 | 1, ARM64 + NVIDIA hardware | 1–2 days (if hardware is available) |
| 4 | 1, 2 (only results of 3 are reflected) | 1–2 days |

Phase 1 from 1-3 onward and Phase 2's 2-1 and 2-3–2-5 are independent of each other and can proceed in parallel.

---

## 7. Tests and verification

### 7.1 Automated tests

| Type | Test | Content |
|---|---|---|
| Python | `tests/test_dsp.py` (new) | Compare the 4 functions in §5.1 with torchaudio (skipped if torchaudio is absent). The same seed gives the same random numbers |
| Python | `tests/test_clarity.py` | Outputs of batch 1 and batch B are the same. On insufficient VRAM (a mock raising `OutOfMemoryError`), the batch is reduced and then it switches to the CPU. `info["timing"]` exists |
| Python | `tests/test_device.py` | Result of `prepare` in an environment without torchaudio |
| C# | `AudioHealthTests` (`SelectSetupRuntime`) | ARM64 without NVIDIA → `env-arm64-cpu`. `Arm64Native=off` → `env-x64-cpu`. ARM64 + NVIDIA → `env-arm64-cu134`. x64 is the same as now |
| C# | Same as above (`ValidatePreparedWorker`) | torchaudio is not checked in environments where `AudioVersion` is null |
| C# | Same as above (re-preparation) | When the first preparation fails, it prepares again with `Fallback` and a record is left (Python and download processing are mocked) |

Commands to run:

```powershell
# Python（audio-repair の環境で）
python -m pytest audio-repair/tests -q
# C#（関係するテストだけ。アプリが起動中で DLL がロックされている場合は --artifacts-path をリポジトリ内に指定する）
dotnet test --project tests/VideoCreator.Tests --filter-class "*AudioHealthTests"
```

(Comments in the code block: the Python command is run in the audio-repair environment; the C# command runs only the related tests, and if the app is running and the DLL is locked, specify `--artifacts-path` inside the repository.)

### 7.2 Verification on real hardware

| Hardware | What to do |
|---|---|
| x64 + RTX 4060 Laptop (development machine) | Phase 0 and 1 measurements, AT-CLG-01–06 |
| Snapdragon X Elite / Plus (Windows 11 24H2 or later) | Phase 2 measurements, AT-CLA-01–06 |
| Windows ARM64 + NVIDIA | Phase 3, AT-CLA-07 |

### 7.3 What third parties can verify

- **Reference implementation**: the correctness of `dsp.py` is judged by comparing with the output of torchaudio 2.6.0 (the official implementation).
- **Objective metrics**: SI-SDR, STOI and ESTOI are calculated with published definitions and implementations (pystoi). Anyone with the input/output WAV files and scripts gets the same equivalence results (E-1–E-3).
- **Output identity**: output SHA-256 values are recorded in §10 so that anyone can confirm determinism in the same environment.
- **Distributed artifacts**: PyTorch wheels are verified against the distributor's SHA-256, and others against the lock file hashes.
- **Audible differences**: if an environment fails E-1 (SI-SDR 40 dB), judge with an ABX test (compare the same segment with the baseline and try 20 times whether they can be told apart).

---

## 8. Risks and countermeasures

| ID | Risk | Impact | Countermeasure |
|---|---|---|---|
| R-1 | `dsp.fbank` does not completely match torchaudio (FFT implementation differences etc.) | Equivalence criteria not met | Judge with the tolerance (≤ 1e-4). If not met, identify and fix the stage where the difference appears. As a last resort, keep using torchaudio on x64 and use `dsp` only on ARM64 (E-1–E-3 are mandatory) |
| R-2 | MossFormer2 does not handle the batch dimension correctly | Batching changes results | Compare at the start of 1-4. If it cannot handle it, reduce G1 by another method, such as overlapping window processing with CUDA streams |
| R-3 | Native ARM64 PyTorch (CPU) is slower than or about the same as emulation | Little benefit in building the native environment | Measure both in Phase 2-6 and decide the default (NFR-CLA-03). `dsp.py` is also used on x64, so it is not wasted |
| R-4 | clearvoice 0.1.2 and `rotary-embedding-torch==0.8.3` do not work with newer PyTorch | Does not run on `env-arm64-cpu` and `env-arm64-cu134` | Narrow down versions in Phase 2-6. If needed, vendor the 7 MossFormer2_SE files (Apache-2.0) into `vcrepair/third_party/` and manage version pinning ourselves |
| R-5 | Newer versions of dependencies drop their win_arm64 builds | Preparation fails | Pin versions and hashes with the lock file (FR-CLA-04). On failure, continue under emulation (FR-CLA-03) |
| R-6 | Sidon's TorchScript cannot be loaded by ARM64 PyTorch | High frequencies cannot be restored for telephone-band recordings | Stop only band extension and show a warning (clearing itself continues). Confirm ARM64 operation with Sidon's distributor |
| R-7 | VRAM is insufficient because of GPU drivers or other apps | Failure or delay | Retry and switching to the CPU per FR-CLG-03 |
| R-8 | fp16 changes audio quality | Quality degradation | Off by default. Made available only if E-1–E-3 are met |
| R-9 | For long recordings (3 hours), several copies of a whole channel are held in memory (G6) | Exceeds NFR-PERF-05 (4 GB) | Out of scope for this plan. Measure peak memory for 3-hour audio in Phase 0, and if it exceeds the limit, handle it in a separate plan (processing channels in segments) |
| R-10 | ARM64 + NVIDIA hardware cannot be obtained | Phase 3 cannot be confirmed | State "unconfirmed" explicitly and tell users that it can be used with `Device=cpu` |

---

## 9. Document updates

| Document | What changes |
|---|---|
| docs/PRD.md | Add FR-CLG-01–08 and FR-CLA-01–08 to §7, NFR-CLG and NFR-CLA to §11, AT-CLG and AT-CLA to §14, and write the revision history |
| docs/IMPLEMENTATION.md | Runtime environment table (`env-arm64-cpu`, `Fallback`), `dsp.py`, batch processing, handling of insufficient VRAM, the measurement mechanism and results |
| users-guide/technical-reference.md | Preparation section (native ARM64 and emulation), the scope confirmed for clearing (GPU and ARM64 speed) |
| users-guide/troubleshooting.md | Time estimates (GPU, ARM64). Explanation for when preparation fails on ARM64 |
| Settings documentation | `AudioRepair:Arm64Native`, (if adopted) `AudioRepair:ClarityPrecision` |
| users-guide/en, ko, zh-CN | Reflect the same changes in the 3 user-facing documents above |

---

## 10. Measurement records (filled in during Phases 0–3)

| Environment | Hardware | Conditions | RTF (denoising) | RTF (overall) | Peak VRAM | E-1 (minimum SI-SDR) | E-2, E-3 | Output SHA-256 (2 runs) |
|---|---|---|---|---|---|---|---|---|
| env-x64-cpu | i7-13800H | 5 conditions / 60 min | | 1.5–1.9 (existing value) | — | Baseline | Baseline | |
| env-x64-cu124 | RTX 4060 Laptop | Same as above | | | | | | |
| env-x64-cpu (emulated) | Snapdragon X | Same as above | | | — | | | |
| env-arm64-cpu | Snapdragon X | Same as above | | | — | | | |
| env-arm64-cu134 | ARM64 + NVIDIA | Same as above | | | | | | |

### Windows x64 CUDA measurements

RTX 4060 Laptop (8 GiB), Core i7-13800H, PyTorch / torchaudio 2.6.0+cu124,
FP32. Audio was created locally from Windows Japanese synthesized speech. Audio and models are not included in the repository.
For reproduction steps, see [Benchmark](../../../audio-repair/bench/README.md).

| Condition (mono) | Denoising RTF | Overall RTF | PyTorch reserved peak | Verdict |
|---|---:|---:|---:|---|
| Ventilation fan + hum 60 s, previous CUDA, 2nd run | 0.0697 | 0.0903 | 258 MiB | Comparison baseline |
| Ventilation fan + hum 60 s, optimized CUDA, 2nd run | 0.0268 | 0.0353 | 1,084 MiB | Overall about 2.56× faster. SI-SDR 127.28 dB against the CPU baseline. Batch 1 vs. 19 is 130.56 dB |
| Ventilation fan + hum 60 min, optimized CUDA, 2nd run | 0.0376 | 0.0783 | 1,662 MiB | Within the NFR-CLG-01 and 02 targets |
| Ventilation fan + hum 60 s, CUDA memory limit 10% | 0.0827 (first run) | 0.1459 (first run) | 818 MiB | Reduced from 19 → 9 and completed on the GPU. SI-SDR 127.47 dB against the CPU baseline, E-2 and E-3 passed |
| Telephone band 60 s, CUDA + Sidon, 2nd run (before adding cache release before Sidon starts) | 0.0340 | 0.4840 | 11,124 MiB | Sidon adopted in 6 segments. Outside the NFR-CLG-03 and 05 targets |
| Telephone band 60 s, CUDA + Sidon, 2nd run (Sidon run with cuDNN deterministic settings kept) | 0.0249 | 0.3901 | 11,202 MiB | Outside the NFR-CLG-03 and 05 targets |
| Telephone band 60 s, CUDA + Sidon, first run (current implementation) | 0.0251 | 0.2029 | 4,782 MiB | Includes 4.4 s of loading. Within the NFR-CLG-03 and 04 targets |
| Telephone band 60 s, CUDA + Sidon, 2nd run (current implementation) | 0.0251 | 0.1288 | 4,794 MiB | About 3.0× faster than the old implementation. Within the NFR-CLG-03 and 05 targets |

- The cause of the slow telephone band was Sidon's decoder. Setting `cudnn.deterministic=True` globally for denoising
  made Sidon's decoder about 9× slower (1.9 s → 10.5 s per 60 s), and reserved memory also exceeded 8 GiB and spilled into shared memory.
  Only on the optimized CUDA path, cuDNN is returned to the default algorithm selection (`benchmark=False`, no TF32, FP32) while Sidon runs.
  TorchScript graph optimization was also disabled. With optimization enabled, the graph changed from the 2nd call and the output changed too,
  so in the old implementation the output SHA-256 differed between the 1st and 2nd run in the same process. In the current implementation, the 1st run, the 2nd run and separate processes all match.
  Sidon's output alone is SI-SDR 96.48 dB against the CPU build, the same as the old implementation (96.48 dB). Against the old implementation's output, it is 137.28 dB.
- Models are first loaded only from the local Hugging Face cache, and only files missing from the cache are downloaded from the network.
  Previously the hub was queried for each model.

- For all 5 conditions of the 60-second evaluation set and the 60-minute material, the 2 CUDA outputs were bit-identical.
  The 60-minute SHA-256 is `ec2f7139286a82efdbc1ae06c0911c7b5c5e024129c407dec360912247df981d`.
  The telephone-band SHA-256 (the recreated evaluation set below) was, in all 6 runs (1st and 2nd run in each of 3 processes),
  `400542e833395d903fb8957572cf0ed7891bb7e28f0ed348d243995c556ef5bc`.
- First-run loading (`load`) with models already downloaded took 4.4–5.3 s in 5 separate processes for the telephone band including Sidon.
  Even right after copying from a state where models were not cached, it took about 2.7 s (excluding `import`), within the NFR-CLG-04 target.
  However, only the very first run right after the change took 93.1 s. It did not reproduce with the network-free setting (`HF_HUB_OFFLINE=1`) or
  in a state without file cache, and the cause has not been identified. The 80.3 s in the old measurement may have been the same phenomenon.
- The telephone-band reserved peak of 4,794 MiB is 67% of the 7,109 MiB free on the 8 GiB GPU at measurement time, within the 8 GB condition of NFR-CLG-05.
  Sidon's allocated peak is 4,696 MiB, so on a 4 GB GPU it is expected to switch to the CPU partway through Sidon (unverified).
- The GPU batch is determined by measuring memory with 1 window on the first run. The CPU processing path and the cache version number were kept.
  AMP was not added, to avoid changes that differ in audio quality or amount of computation. ARM64-specific implementation and verification have not been started.

The evaluation set was recreated from Windows Japanese synthesized speech (different speech from the previous evaluation set).

| 60-second evaluation set | SI-SDR against CPU output (E-1, 40 dB or more) | E-2, E-3 |
|---|---:|---|
| Ventilation fan + hum | 128.100 dB | Pass |
| Other people talking | 115.581 dB | Pass |
| Reverb | 132.793 dB | Pass |
| Telephone band | 57.451 dB | Pass |
| Clean | 133.775 dB | Pass |

- The telephone band uses Sidon's high band in all 6 segments, so the difference between the CPU and CUDA versions of Sidon remains, and SI-SDR is lower than for other conditions.
  The old implementation (running Sidon with cuDNN deterministic settings kept) also gave 57.451 dB on the same evaluation set, so there is no degradation from this change.
- The overall RTF without Sidon for ventilation fan + hum was 0.0363 on the 2nd run, equivalent to the previous 0.0353.

- AT-CLG-04: With 10-minute material whose left and right channels differ, confirmed the CUDA, about 6 minutes estimate before generation started.
  Clearing completed in about 200 seconds, and the GPU name, batch 32, reserved peak 1,662 MiB and per-stage times were recorded in the result and log.
  The reserved peak is a measurement by PyTorch's allocator, and is distinguished from actual dedicated VRAM usage.
- AT-CLG-06: When the same project was restarted with `Device=cpu`, the estimate was cache reuse, 0 seconds.
  Regeneration completed with 3 candidates, the clearing worker was not restarted, and the modification times of processed files and the saved CUDA report were preserved.
