# 语音清晰化：GPU 与 Windows ARM64 的 PRD 和实施计划

<!-- language-nav -->
[日本語](../../../work/202612241710-SpeechClearImplementation-GPU-ARM64.md) | [English](../../en/work/202612241710-SpeechClearImplementation-GPU-ARM64.md) | [한국어](../../ko/work/202612241710-SpeechClearImplementation-GPU-ARM64.md) | [简体中文](202612241710-SpeechClearImplementation-GPU-ARM64.md)
<!-- /language-nav -->

| 项目 | 内容 |
|---|---|
| 版本 | 0.2（2026-12-24，在 §10 中追加了 Windows x64 CUDA 的实测） |
| 对象功能 | 剪辑设置“语音清晰化”（`speech_clarity`。`SpeechClarity.Version` = 1） |
| 相关代码 | [clarity.py](../../../audio-repair/vcrepair/clarity.py)、[sidon.py](../../../audio-repair/vcrepair/sidon.py)、[__main__.py](../../../audio-repair/vcrepair/__main__.py)、[AudioRepair.cs](../../../src/VideoCreator.Core/Audio/AudioRepair.cs)、[PipelineRunner.cs](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs) |
| 相关需求 | PRD NFR-MNT-01（Windows 11 x64/arm64）、NFR-PERF-01・05、NFR-REL-02・04 |
| 结构 | §1 现状与已确认的事实 → §2 测量的定义 → §3 PRD-A（GPU）→ §4 PRD-B（ARM64）→ §5 设计 → §6 实施计划 → §7 测试・验证 → §8 风险 → §9 文档的更新 |

---

## 0. 结论

1. **GPU**：当前的实现也能在 CUDA 上运行，但它逐个处理窗口（4 秒），并且先在 CPU 上生成特征量・STFT 再发送到 GPU。首先搭建测量机制，测出当前的速度。在此基础上，**在保持与 CPU 结果相同（§2.3 的等价性）的前提下**，引入特征量的 GPU 化与窗口的批处理。fp16 要在测量质量差异后再决定，默认关闭。
2. **ARM64**：在没有 NVIDIA GPU 的 ARM64 机器（Snapdragon X 等）上，目前是以兼容方式运行 x64 的 Python 和 PyTorch。PyTorch 有 Windows ARM64 原生的 CPU 版（2.7.0〜2.16.0），但 **torchaudio 没有 Windows ARM64 版**（已在 PyPI 和 download.pytorch.org 两处确认）。我们自己的代码中只有 4 处使用 torchaudio，因此**替换为只用 PyTorch 编写同样计算的 `vcrepair/dsp.py`**，并新增原生的 `env-arm64-cpu`。兼容运行将作为原生版准备失败时的后备保留。
3. ARM64 与 NVIDIA 的组合（`env-arm64-cu134`）已经实现了选择处理，但尚未在真机上运行。将准备相应的设备并通过验收测试。
4. NPU（QNN）与 DirectML 作为在上述 1〜3 完成后再判断的可选阶段（Phase 5）。原因是需要只将推定掩码的部分导出为 ONNX，并且量化可能导致质量下降。

---

## 1. 现状与已确认的事实

### 1.1 运行环境的选择方式（`PythonAudioRepairer.SelectSetupRuntime`）

| PC | 环境名 | Python | PyTorch / torchaudio | 获取来源 | 真机确认 |
|---|---|---|---|---|---|
| Windows x64，无 CUDA | `env-x64-cpu` | x86_64 | 2.6.0 / 2.6.0（cpu） | download.pytorch.org | 已确认（i7-13800H） |
| Windows x64，NVIDIA（CC 5〜9，驱动 ≥ 12.4） | `env-x64-cu124` | x86_64 | 2.6.0 / 2.6.0（cu124） | download.pytorch.org | **未确认**（可用 RTX 4060 Laptop、CC 8.9 确认） |
| Windows x64，NVIDIA（CC 5〜9，驱动 ≥ 11.8） | `env-x64-cu118` | x86_64 | 2.6.0 / 2.6.0（cu118） | download.pytorch.org | 未确认 |
| Windows x64，NVIDIA（CC 10/12，驱动 ≥ 12.8） | `env-x64-cu128` | x86_64 | 2.7.1 / 2.7.1（cu128） | download.pytorch.org | 未确认 |
| Windows ARM64，NVIDIA（CC 8.9 以上 / 10.3 以上 / 12.x，驱动 ≥ 13.4） | `env-arm64-cu134` | aarch64 | 2.14.0 / 2.11.0（cu134） | pypi.nvidia.com/nvtorch_oot | **未确认** |
| Windows ARM64，无 CUDA | `env-x64-cpu`（兼容运行） | **x86_64** | 2.6.0 / 2.6.0（cpu） | download.pytorch.org | **未确认** |

- 环境用 uv 创建（Python 3.12）。PyTorch 的 wheel 会与发布方公开的 SHA-256 进行核对。ARM64 用的 soxr 使用随附的 wheel（`audio-repair/wheels/soxr-1.1.0-cp312-abi3-win_arm64.whl`）。
- 准备完成后会写入 `ready-v{EnvVersion}.{SetupRevision}-{环境名}-{torch}.json`。当前 `EnvVersion` = 1，`SetupRevision` = 3。
- `prepare` 返回 PyTorch 与 torchaudio 的版本・标签、`device`，以及 CUDA 是否可用。`ValidatePreparedWorker` 核对这些信息是否与所选环境一致。

### 1.2 在发布方确认的事实（截至 2026-12-24）

| 项目 | 结果 | 确认方法 |
|---|---|---|
| PyTorch 的 Windows ARM64 CPU 版 | 2.7.0〜2.16.0（2.11 除外）中有 cp312 的 win_arm64 | `https://download.pytorch.org/whl/cpu/torch/` 的列表 |
| PyTorch 的 Windows ARM64 版（PyPI） | 无（2.16.0 只有 win_amd64） | PyPI JSON API |
| torchaudio 的 Windows ARM64 版 | **PyPI 和 download.pytorch.org 上都没有** | 同上 |
| numpy 2.5.5・scipy 1.18.1・soundfile 0.14.0 | 有 win_arm64 版（cp312） | PyPI JSON API |
| tokenizers・safetensors・hf-xet・pyyaml・regex・charset-normalizer・sentencepiece・psutil | 有 win_arm64 版 | 同上 |
| transformers・huggingface_hub・einops・rotary-embedding-torch・torchinfo・yamlargparse・pystoi・protobuf | 纯 Python（`none-any`） | 同上 |
| soxr | 无 win_arm64 版（已通过随附的自行构建版应对） | 同上 |
| onnxruntime 1.32.0・onnxruntime-qnn 2.9.0 | 有 win_arm64 版（cp312） | 同上 |
| onnxruntime-directml 1.24.4 | 无 win_arm64 版 | 同上 |
| torchaudio 的今后 | 从 2.9 起仅做维护。`compliance.kaldi`・`functional` 的大部分会保留。I/O 迁移到 TorchCodec | [pytorch/audio#3902](https://github.com/pytorch/audio/issues/3902) |
| clearvoice 0.1.2 加载的内容 | `clearvoice/__init__.py` → `network_wrapper.py`（argparse・json・yamlargparse・torch.nn）→ `models/mossformer2_se/*`（torch・einops・rotary_embedding_torch）。这条路径**不加载 torchaudio**（使用 torchaudio 的是 `utils/decode*.py`・`dataloader`，当前实现不会加载它们） | 解压 wheel 并检查 import 语句 |

**我们自己的代码中使用 torchaudio 的位置**（共 4 处）

| 位置 | 函数 | 用途 |
|---|---|---|
| `clarity.py` `Denoiser._segment` | `compliance.kaldi.fbank` | MossFormer2 的输入（60 维梅尔）。dither = 1.0 |
| 同上 | `functional.compute_deltas` ×2 | Δ・ΔΔ |
| `sidon.py` `Sidon.to_16k` | `functional.highpass_biquad`（50 Hz）、`functional.resample`（→16 kHz） | Sidon 的前处理 |
| `__main__.py` `prepare` | `functional.resample` | 准备时的确认 |

### 1.3 在 GPU 上可能变慢的地方（可从代码看出的内容）

| # | 位置 | 内容 | 影响 |
|---|---|---|---|
| G1 | `Denoiser.enhance` | 逐个处理 4 秒的窗口（每次移动 3 秒）（批大小 1） | 60 分钟的音频约调用模型 1,200 次。无法充分利用 GPU 的并行性 |
| G2 | `Denoiser._segment` | 在 CPU 上计算 fbank・Δ・STFT・iSTFT，将特征量发送到 GPU，再把掩码返回 CPU | 每个窗口都在 CPU 上计算，并与 GPU 往返传输 2 次 |
| G3 | 同上 | 用 `torch.manual_seed(seed)` 固定 CPU 的随机数来生成 dither | 若在 GPU 上生成特征量，随机数会改变，结果与 CPU 不一致（在 §5.1 中处理） |
| G4 | `Sidon.restore` | 每 96 秒处理一次。仅在带宽低于 7 kHz 时使用 | 对于电话带宽的录音，可能占据处理时间的大部分 |
| G5 | `finish`・`extend_band`・`stoi` | 用 numpy・scipy 在 CPU 上处理（FIR 为 4,095 抽头，STOI 每 10 秒一次） | 处理时间占比在 Phase 0 中测量。是否作为 GPU 化的对象根据该结果决定 |
| G6 | `clarify_channel` | 以 float32 持有多条整个声道的数据（x・d・y・低频・高频） | 3 小时的音频每条超过 2 GB，超出 NFR-PERF-05（4 GB）。这是与 GPU・ARM64 无关的另一个课题（§8 R-9） |

### 1.4 尚不清楚的事项

- U-1：RTX 4060 Laptop（8 GB）上各阶段的速度（RTF）与 VRAM 的最大使用量
- U-2：CPU 与 CUDA 的输出相差多少（是否满足 §2.3 的标准）
- U-3：在 Snapdragon X 上以 x64 兼容运行时的速度。兼容运行时 x64 的 PyTorch（MKL・oneDNN）是否走 AVX/AVX2 路径
- U-4：原生 ARM64 的 PyTorch（CPU）的速度，以及结果是否与 x64 相同
- U-5：在 `env-arm64-cu134`（torch 2.14 / torchaudio 2.11）中，MossFormer2・Sidon 的 TorchScript・`compute_deltas` 等能否运行
- U-6：Sidon 的 TorchScript（`feature_extractor_cpu.pt`・`decoder_cpu.pt`）能否在 ARM64 的 PyTorch 中加载

---

## 2. 术语与测量的定义

### 2.1 速度

- **RTF**（实时比）＝ 处理时间 ÷ 音频长度。按每个声道测量。当 2 个声道内容不同时，还要记录把 2 个声道的时间合计后再除以音频长度的值（立体声 RTF）。
- **首次**：包含模型加载在内的时间。**第 2 次及以后**：在同一进程中继续进行相同处理时的时间。目标按第 2 次及以后的值判定，首次的时间另行设定上限。
- 阶段：`load`（模型的加载）、`features`（fbank・Δ・STFT）、`model`（MossFormer2）、`istft_ola`（iSTFT・重叠相加）、`sidon`、`extend`（是否补充带宽的判定）、`finish`（HPF・EQ・齿音消除）、`io`（输入输出）
- GPU 的时间要插入 `torch.cuda.synchronize()` 后测量。VRAM 记录 `torch.cuda.max_memory_allocated()` 与 `max_memory_reserved()`。

### 2.2 质量（合成评估集）

- 在干净的语音中加入噪声等，制作 5 种条件（排风扇＋嗡声 5 dB、人声嘈杂 5 dB、混响 RT60 0.6 秒＋噪声 15 dB、电话带宽＋噪声 20 dB、无噪声），测量 SI-SDR、STOI、ESTOI 以及 4〜12 kHz 的对数谱距离（LSD）。
- 基准值是当前 CPU 版（`env-x64-cpu`）的结果（例如：排风扇＋嗡声下 SI-SDR 15.4 dB・ESTOI 0.93，电话带宽下 LSD 6.9 dB）。

### 2.3 等价性（在任何环境中都得到相同的结果）

即使环境或设备不同，对同一输入也应输出**可视为相同的输出**，通过以下 3 项进行判定。

| 判定 | 标准 | 理由 |
|---|---|---|
| E-1 波形 | 相对于基准（`env-x64-cpu`）输出的 SI-SDR **在 40 dB 以上**（按声道） | 差异在 −40 dB 以下时听不出来。允许浮点运算顺序的差异 |
| E-2 指标 | §2.2 的各指标与基准之差在 SI-SDR ±0.1 dB、STOI・ESTOI ±0.005、LSD ±0.3 dB 以内 | 确认质量没有变化 |
| E-3 判定 | 是否补充带宽（`applied`・`blocks_used`）、`presence_db`（±0.05 dB）、`deessed_ms`（±5%）与基准相同 | 确认在阈值附近判定没有翻转 |

- 要求在同一环境中处理 2 次的输出**按位相同**（确定性）。在 CUDA 中设置 `torch.backends.cudnn.deterministic = True`・`benchmark = False`，若仍不相同，则在 E-1 的范围内记录差异，并决定是否接受。
- 清晰化的结果保存在 `audio-clarity-v1` 等文件夹中以便复用，设备不包含在缓存键中。只要满足 E-1〜E-3，在 GPU 的 PC 上复用 CPU 生成的结果也没有问题。若进行不满足这些条件的变更，则提升 `SpeechClarity.Version`。

---

## 3. PRD-A：用 GPU（NVIDIA CUDA）加速

### 3.1 目的

对 60 分钟・2 人（左右声道内容不同）的录音开启清晰化后，在 CPU 上约需 3〜4 小时（RTF 1.5〜1.9 × 2 个声道）。在有 NVIDIA GPU 的 PC 上，**在保持与 CPU 版相同音质的前提下**，让这段时间接近生成整体的目标（NFR-PERF-01：p50 15 分钟）。

### 3.2 对象与非对象

- 对象：Windows x64 的 NVIDIA GPU（`env-x64-cu118`・`cu124`・`cu128`）。基准机为 RTX 4060 Laptop（8 GB，CC 8.9）。最低条件为 VRAM 4 GB。
- 非对象：AMD・Intel 的 GPU（DirectML・ROCm）、macOS 的 MPS、Linux 的 CUDA。这些在 Phase 5 或其他计划中处理。最终导出的 NVENC 也不在对象范围内（为了优先保证 NFR-REL-04 的确定性）。

### 3.3 用户故事

- US-G1：在有 GPU 的 PC 上，即使开启清晰化，生成的等待时间也不会大幅延长。
- US-G2：即使 GPU 正被其他处理使用或 VRAM 不足，清晰化也不会失败而能完成（变慢也可以）。
- US-G3：在开始生成之前，可以知道清晰化大约需要多长时间，以及是用 GPU 还是 CPU 处理。

### 3.4 功能需求

| ID | 需求 | 优先级 |
|---|---|---|
| FR-CLG-01 | 在与模型相同的设备上计算特征量（fbank・Δ・ΔΔ）、STFT、掩码的应用和 iSTFT。dither 的随机数在 CPU 上按与现在相同的顺序生成后再发送，使结果与 CPU 版等价（§5.1） | M |
| FR-CLG-02 | 将窗口汇总（按批）传给模型。批大小根据 VRAM 的空闲容量和 Phase 0 测得的“每个窗口的 VRAM”决定（上限 32，下限 1） | M |
| FR-CLG-03 | 因 VRAM 不足而失败时（`torch.cuda.OutOfMemoryError`），在 `empty_cache()` 之后将批大小减半，从同一窗口重新开始。若批大小为 1 也失败，则用 CPU 从头处理该音频，并在警告中给出原因 | M |
| FR-CLG-04 | Sidon（带宽补充）也在同一 GPU 上运行。若 VRAM 不足，与 FR-CLG-03 一样切换到 CPU | M |
| FR-CLG-05 | 半精度（fp16 / bf16 的 autocast）**默认关闭**。仅在 Phase 1 的评估中满足 E-1〜E-3 时，才允许通过 `AudioRepair:ClarityPrecision`（`fp32` / `auto`）的 `auto` 使用 | S |
| FR-CLG-06 | 将处理所用的设备、GPU 名称、批大小、VRAM 的最大使用量、各阶段的时间记录到清晰化的结果（`SpeechClarityReport`）和日志中。切换到 CPU 时，也记录其原因 | M |
| FR-CLG-07 | 在开启了清晰化的项目中开始生成之前，显示参考时间和设备（例如：“GPU 约 6 分钟”“CPU 约 2 小时”）。参考时间根据素材长度、处理的声道数以及该 PC 上次测得的 RTF 计算。在尚未测量过的 PC 上，使用同类设备的标准值 | S |
| FR-CLG-08 | 在用 GPU 处理清晰化期间，不与使用同一 GPU 的其他处理（DirectML 的人脸检测等）同时运行。保持当前的顺序（在生成开始时先完成清晰化再进行分析），并通过测试确认 | M |

### 3.5 非功能需求

| ID | 项目 | 目标 | 测量方式 |
|---|---|---|---|
| NFR-CLG-01 | 去除噪声阶段（`features`〜`istft_ola`）的 RTF（第 2 次及以后，RTX 4060 Laptop） | **0.05 以下**（60 分钟音频 1 个声道在 3 分钟以内） | `bench_clarity.py`，60 分钟的合成音频 |
| NFR-CLG-02 | 清晰化整体的 RTF（无 Sidon） | **0.10 以下** | 同上 |
| NFR-CLG-03 | 清晰化整体的 RTF（电话带宽下使用 Sidon 时） | **0.30 以下** | 电话带宽的条件 |
| NFR-CLG-04 | 首次的模型加载 | 30 秒以内（SSD，模型已获取） | `load` 的时间 |
| NFR-CLG-05 | VRAM 的最大使用量 | 能在 4 GB 的 GPU 上运行。在 8 GB 上不超过空闲容量的 70% | `max_memory_reserved` |
| NFR-CLG-06 | 质量 | 满足 §2.3 的 E-1〜E-3（与 CPU 版等价） | `equivalence.py` |
| NFR-CLG-07 | 确定性 | 在同一环境中处理 2 次的输出按位相同（无法做到时在 E-1 的范围内记录） | 同上 |
| NFR-CLG-08 | CPU 版的速度 | 不比现在慢（RTF 的恶化在 5% 以内）。如果 CPU 通过批处理也能变快，就采用它 | `bench_clarity.py --device cpu` |

> 目标数值是暂定值。在 Phase 0 测得现状后进行复审，提升本文档的版本并确定下来。如果现状已经满足 NFR-CLG-01，则 Phase 1 只做 FR-CLG-03・06・07。

### 3.6 验收测试

| ID | Given | When | Then |
|---|---|---|---|
| AT-CLG-01 | RTX 4060 Laptop、`env-x64-cu124`、评估集 5 种条件（各 60 秒）以及 60 分钟的合成音频 | 用 CPU 和 CUDA 运行 `bench_clarity.py` | 满足 NFR-CLG-01〜05，并且 5 种条件全部满足 E-1〜E-3 |
| AT-CLG-02 | 同上 | 用 CUDA 运行 2 次 | 输出的 SHA-256 一致（NFR-CLG-07） |
| AT-CLG-03 | 人为限制 VRAM（`torch.cuda.set_per_process_memory_fraction(0.1)`） | 执行清晰化 | 减小批大小后完成，或切换到 CPU 后完成。结果中留有切换的原因，输出满足 E-1〜E-3 |
| AT-CLG-04 | 在应用中，用 2 个声道 10 分钟的素材开启清晰化进行生成 | 开始生成 | 开始前显示参考时间和设备。日志和 `SpeechClarityReport` 中留有 GPU 名称・批大小・VRAM・各阶段的时间 |
| AT-CLG-05 | 指定了 `Device=cpu` 的 PC | 用同一素材生成 | 用 CPU 处理，结果与 AT-CLG-01 中 CPU 的结果相同 |
| AT-CLG-06 | 缓存中有用 GPU 生成的清晰化结果 | 改为 `Device=cpu` 并用同一素材生成 | 复用缓存，不重新进行清晰化 |

---

## 4. PRD-B：在 Windows ARM64 上运行

### 4.1 目的

PRD 将 Windows 11 arm64 列为支持的 OS（NFR-MNT-01），但清晰化从未在 ARM64 上运行过，在没有 NVIDIA GPU 的 ARM64 机器上会以兼容方式运行 x64 的 PyTorch。目标是让 ARM64 机器也能**以与 x64 相同的音质、在实用的时间内**完成清晰化，并在真机上确认这一点。

### 4.2 对象与非对象

- 对象 1：Snapdragon X 系列（X Elite / X Plus。Windows 11 24H2 及以后）的 CPU。
- 对象 2：Windows ARM64 与 NVIDIA GPU（满足 `env-arm64-cu134` 条件的设备）。
- 非对象（在 Phase 5 中判断）：Snapdragon 的 NPU（QNN）与 GPU（Adreno、DirectML）。macOS（arm64）与 Linux（aarch64）。

### 4.3 用户故事

- US-A1：在 Snapdragon 的 PC 上开启清晰化进行生成时，得到与 x64 PC 相同音质的结果。
- US-A2：即使无法获取 ARM64 用的组件，或准备失败，也能以兼容运行继续处理。
- US-A3：即使是已经获取了兼容运行用环境（约 3 GB）的 PC，也能无需费事地迁移到原生环境。不再需要的环境所占的容量，可以在确认后删除。

### 4.4 功能需求

| ID | 需求 | 优先级 |
|---|---|---|
| FR-CLA-01 | 将使用 torchaudio 的 4 处替换为只用 PyTorch 编写的 `vcrepair/dsp.py`（kaldi 兼容的 fbank、`compute_deltas`、`highpass_biquad`、`resample`）。**所有环境都使用同一实现**。通过测试确认与 torchaudio 2.6.0 的输出相比在容许误差（§5.1）范围内一致 | M |
| FR-CLA-02 | 在没有 NVIDIA GPU 的 Windows ARM64 上，选择原生的 `env-arm64-cpu`（Python 为 `cpython-3.12-windows-aarch64-none`，torch 为 `+cpu` 的 win_arm64 版，不安装 torchaudio）。显示为“CPU 用（ARM64）” | M |
| FR-CLA-03 | `env-arm64-cpu` 准备失败时（获取失败、找不到 wheel、`prepare` 的确认不合格），在日志和进度中给出原因，并以当前的 `env-x64-cpu`（兼容运行）重新准备。若设置 `AudioRepair:Arm64Native`（`auto` / `off`。默认为 `auto`）为 `off`，则从一开始就使用兼容运行 | M |
| FR-CLA-04 | 依赖包仅在 ARM64 环境中，从**固定了版本的锁文件**（`audio-repair/requirements-win-arm64.lock`。附带各 wheel 的 SHA-256）安装。锁文件在 x64 的 PC 上用 `uv pip compile --python-platform aarch64-pc-windows-msvc --only-binary :all: --generate-hashes` 生成。soxr 使用随附的 wheel | M |
| FR-CLA-05 | 在没有 torchaudio 的环境中，`prepare` 不检查 torchaudio，而是改为确认 `dsp.resample` 和 `dsp.fbank`（针对已知输入的输出摘要值）。`ValidatePreparedWorker` 在 `AudioVersion` 为 null 的环境中不核对 torchaudio 的版本（使用现有的分支） | M |
| FR-CLA-06 | 在真机上确认 `env-arm64-cu134`（ARM64＋NVIDIA）。要求 MossFormer2、Sidon 的 CUDA 版 TorchScript、`dsp.py` 能运行，并满足 PRD-A 的验收测试（AT-CLG-01〜03） | M |
| FR-CLA-07 | 将未使用的环境文件夹（例如：迁移到原生后的 `env-x64-cpu`）连同容量显示在设置界面的音频修复栏中，并允许在确认后删除。不自动删除 | C |
| FR-CLA-08 | 在 ARM64 上也执行 FR-CLG-06・07（设备与时间的记录・显示）。兼容运行时也要标明是“兼容运行” | M |

### 4.5 非功能需求

| ID | 项目 | 目标 | 测量方式 |
|---|---|---|---|
| NFR-CLA-01 | 质量 | 无论原生 ARM64 还是兼容运行，都与 x64 的基准满足 §2.3 的 E-1〜E-3 | `equivalence.py` |
| NFR-CLA-02 | 速度（Snapdragon X Elite，原生 CPU，无 Sidon，第 2 次及以后） | 清晰化整体的 RTF **2.0 以下**（与 x64 的 i7-13800H 相当） | `bench_clarity.py` |
| NFR-CLA-03 | 原生与兼容运行的比较 | 原生的 RTF 为兼容运行的 **0.7 倍以下**（快 30% 以上）。不满足时，根据测量结果决定默认采用哪一种，并记录在本文档中 | 同上 |
| NFR-CLA-04 | 确定性 | 在同一环境中处理 2 次的输出按位相同 | 同上 |
| NFR-CLA-05 | 获取的容量 | `env-arm64-cpu` 合计 1.5 GB 以下（CPU 版的 PyTorch 比 CUDA 版小） | 环境文件夹的大小 |
| NFR-CLA-06 | 供应来源的安全性 | 所有 wheel 都用 SHA-256 核对（PyTorch 用发布方的公开值，其他用锁文件，soxr 用随附的固定值） | 测试与准备日志 |
| NFR-CLA-07 | 已有的修复功能 | 使用同一环境的音频修复（缺失补全・Sidon 的修复）在 ARM64 上也得到与 x64 相同的结果（在已有修复的评估中满足 E-1） | 修复的评估 |

### 4.6 验收测试

| ID | Given | When | Then |
|---|---|---|---|
| AT-CLA-01 | x64 的 PC，torchaudio 2.6.0 | 运行 `test_dsp.py` | `dsp.fbank`・`compute_deltas`・`highpass_biquad`・`resample` 与 torchaudio 在容许误差内一致 |
| AT-CLA-02 | Snapdragon X，无 NVIDIA，没有音频修复的环境 | 在应用中开启清晰化进行生成 | 准备 `env-arm64-cpu`（进度中显示“CPU 用（ARM64）”）。清晰化完成，在评估集上满足 E-1〜E-3・NFR-CLA-02 |
| AT-CLA-03 | 同上，已准备 `env-x64-cpu`（存在 `ready-v1.3-env-x64-cpu-2.6.0.json`） | 将应用更新到新版本后生成 | 新准备并使用 `env-arm64-cpu`。不删除 `env-x64-cpu`，并在设置界面中显示为“未使用的环境” |
| AT-CLA-04 | 同上，无法获取 ARM64 的 wheel（屏蔽获取来源） | 生成 | 显示原因并以兼容运行重新准备，清晰化完成。输出满足 E-1〜E-3 |
| AT-CLA-05 | `AudioRepair:Arm64Native=off` | 生成 | 从一开始就使用兼容运行的环境 |
| AT-CLA-06 | Snapdragon X | 以兼容运行和原生两种方式运行 `bench_clarity.py` | 记录两者的 RTF 和各阶段的时间，并判定 NFR-CLA-03 |
| AT-CLA-07 | ARM64＋NVIDIA（满足条件的设备） | 执行 AT-CLG-01〜03 | 全部合格 |

---

## 5. 设计

### 5.1 `vcrepair/dsp.py`：不使用 torchaudio 进行同样的计算

只用 PyTorch 重写 torchaudio（BSD-2-Clause）的相应部分。在移植文件的开头保留原有的版权声明和许可证文本。

| 函数 | 参照的实现 | 需要遵守的内容 | 容许误差（与 torchaudio 2.6.0 比较） |
|---|---|---|---|
| `fbank(x, generator, device)` | `torchaudio.compliance.kaldi.fbank` | 帧的切分（`snip_edges=True`）→ dither（以帧×窗长的形状生成 `randn`）→ 去除直流 → 预加重 0.97 → 汉明窗 → 2,048 点 FFT（向上取整到 2 的幂）→ 功率 → kaldi 的梅尔（低频 20 Hz，高频为奈奎斯特频率）→ `log(max(eps, ·))` | dither = 0 时最大绝对误差 ≤ 1e-4。dither = 1 时若使用相同的随机数也 ≤ 1e-4 |
| `deltas(x)` | `functional.compute_deltas`（`win_length=5`、`mode="replicate"`） | 系数为 (−2…2)/10 | ≤ 1e-6 |
| `highpass_biquad(x, sr, f)` | `functional.highpass_biquad`（Q = 0.707） | 系数的公式，以及 `lfilter` 将输出限制在 [−1, 1] 的行为保持相同 | ≤ 1e-5 |
| `resample(x, 48000, 16000)` | `functional.resample`（`sinc_interp_hann`、`lowpass_filter_width=6`、`rolloff=0.99`） | 窗的生成方式与边缘的处理（填充）保持相同 | ≤ 1e-6 |

**dither 的随机数**：目前在 `torch.manual_seed(seed)` 之后，kaldi 的 fbank 立即在 CPU 上生成 `torch.randn(496, 1920)`（帧数 × 窗长）。`dsp.fbank` 用 `torch.Generator("cpu").manual_seed(seed)` **在 CPU 上生成相同形状・相同顺序的随机数后**，再发送到进行计算的设备。这样无论 CPU・CUDA・ARM64，随机数都相同（G3），也不会改变全局的随机数状态。每个窗口要生成 496 帧 × 1,920 的 float32（约 3.8 MB），因此发送所需的时间也要在 Phase 0 中测量。

### 5.2 窗口的批处理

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

（上述伪代码中的注释含义：`今と同じ` = 与现在相同；`device へ` = 发送到 device；`今と同じ seed = 窓の番号` = 与现在相同，seed = 窗口编号；`を想定（Phase 0 で形を確認）` = 预期形状（在 Phase 0 中确认形状）；`CPU で重ね合わせ` = 在 CPU 上重叠相加。）

- 首先比较批大小 1 与批大小 B 的输出，确认 MossFormer2 的 `TestNet` 在批大小大于 1 时能否正确运行（填充和批维度的处理）（以 E-1 在 60 dB 以上为参考）。
- 只有最后一个窗口的起始位置为 `n − WINDOW`，但长度相同，因此可以放进同一批。`n ≤ WINDOW` 时保持当前处理不变。
- 批大小 B 取 `min(32, floor(空き VRAM × 0.6 ÷ 1 窓あたりの VRAM))`（即 min(32, floor(空闲 VRAM × 0.6 ÷ 每个窗口的 VRAM))）。每个窗口的 VRAM 在 Phase 0 中测量，并定为常量。
- 测量在 CPU 上将 B 设为大于 1 时是否会变快，若变快则 CPU 也采用（NFR-CLG-08）。

### 5.3 半精度（AMP）

- 仅对模型的调用部分应用 `torch.autocast("cuda", dtype=torch.float16)`，特征量・STFT・掩码的应用仍保持 fp32。
- 仅当在评估集上满足 E-1〜E-3 且速度提升达到 1.3 倍以上时，才作为 `auto` 的选项保留（FR-CLG-05）。不满足时不加入该功能。

### 5.4 运行环境的选择（变更后）

| PC | 变更前 | 变更后 |
|---|---|---|
| Windows ARM64，无 NVIDIA | `env-x64-cpu`（兼容运行） | **`env-arm64-cpu`**（torch `+cpu` win_arm64，无 torchaudio）。失败时以及 `Arm64Native=off` 时为 `env-x64-cpu` |
| 其他 | 无变更 | 无变更（torchaudio 仍保留安装，但代码中不使用） |

- 在 `SetupRuntime` 中加入“失败时使用的环境”（`Fallback`）。`EnsureReadyAsync` 在准备失败时，只用 `Fallback` 重新准备一次，并将结果记录到 `fallback-{环境名}.json`。从下次起，在重新进行原生环境的准备之前（应用更新时，或用户在设置界面中操作时），都使用 `Fallback`。
- `env-arm64-cpu` 的 PyTorch 版本，从 download.pytorch.org 的 `cpu` 中有 win_arm64 cp312 版的版本里选择，在 Phase 2 中决定。候选为 2.9.1 和最新的 2.16.0。在 clearvoice 0.1.2・`rotary-embedding-torch==0.8.3`・Sidon 的 TorchScript 能运行、评估中满足 E-1〜E-3 的版本里，选择最新的一个。
- 获取来源为 `https://download.pytorch.org/whl/cpu/`（附 SHA-256）。`FetchTorchWheelAsync` 目前在 `WheelPlatform == "win_arm64"` 时选择 nvtorch_oot，因此改为让 `SetupRuntime` 持有获取来源。
- `SetupRevision` 保持 3，`EnvVersion` 也保持 1。由于只是新增环境名，ready 文件名不同，不影响已有环境。不从当前的 x64 环境中移除 torchaudio（为了避免重新获取 3 GB）。

### 5.5 在清晰化结果中保留的信息

在 `SpeechClarityReport` 和 `clarity` 结果的 JSON 中加入以下内容（保留现有的 `Device`・`Seconds`）。

```json
{"runtime": {"env": "env-arm64-cpu", "torch": "2.9.1+cpu", "arch": "arm64", "emulated": false,
             "gpu": null, "batch": 8, "precision": "fp32", "fallback": null},
 "timing": {"load": 4.1, "features": 12.0, "model": 140.2, "istft_ola": 6.3, "sidon": 0, "extend": 0, "finish": 9.8},
 "vram_peak_mb": null, "rtf": 0.94}
```

- 参考时间（FR-CLG-07）的计算方式是：在 `{数据文件夹}/audio-repair/rtf.json` 中保存“按环境名・设备・有无 Sidon 分别统计的最近 5 次 RTF 的中位数”。在没有保存记录的 PC 上，使用 §6 的 Phase 0・2 中测得的值作为标准值。

### 5.6 Phase 5（可选）：NPU・DirectML

- 对象只限 MossFormer2 推定掩码的部分（输入为 180 维的特征量，输出为掩码）。STFT・特征量・重叠相加仍沿用当前的 Python。
- 步骤：`torch.onnx.export`（opset 17，批维度固定）→ 用 onnxruntime 的 CPU 确认是否满足 E-1〜E-3 → 对 QNN 的 HTP（NPU）先进行 QDQ 量化（uint16 的激活・uint8 的权重），再确认 E-1〜E-3 和速度 → 在 QNN 的 GPU（fp16）上也进行确认。
- 为避免在没有期限的情况下开始，将着手条件规定如下：Phase 2 的结果表明原生 CPU 的 RTF 超过 1.0，并且有来自 Snapdragon 用户的提速需求。由于 onnxruntime-directml 没有 win_arm64 版，DirectML 将作为面向 x64 的 AMD・Intel GPU 的事项另行判断。

---

## 6. 实施计划

在每个 Phase 结束时，确认已通过该 Phase 的验收测试后，再进入下一个 Phase。

### Phase 0：测量机制与现状把握（x64 开发机，RTX 4060 Laptop）

| # | 工作 | 成果物 |
|---|---|---|
| 0-1 | 添加制作评估集的脚本。干净的语音和噪声不放入仓库，而是通过附带 SHA-256 的清单（`audio-repair/bench/manifest.json`）指定。日语语音和噪声的语料库选用允许商业使用的许可证（候选：JVS、DEMAND、MUSAN。采用前确认许可证）。60 分钟的音频通过拼接评估用语音来制作 | `audio-repair/bench/make_set.py`、`manifest.json` |
| 0-2 | 基准测试：以 JSON 输出各阶段的时间（§2.1）、RTF、VRAM 的最大值、首次与第 2 次及以后的时间。支持指定 `--device`、`--batch`、`--precision`、`--cases`、`--repeat` | `audio-repair/bench/bench_clarity.py` |
| 0-3 | 等价性判定：比较 2 个输出文件夹，判定 E-1〜E-3 并输出表格 | `audio-repair/bench/equivalence.py` |
| 0-4 | 在 `clarity.py` 中加入测量各阶段时间的机制（`time.perf_counter`，CUDA 下插入同步）。结果放入 `info["timing"]` | `clarity.py` |
| 0-5 | 准备 `env-x64-cpu` 和 `env-x64-cu124`，用 5 种条件和 60 分钟的音频进行测量。将现状的值（U-1・U-2）记录到 §10 | 测量结果 |
| 0-6 | 用测得的值复审 §3.5 的目标，提升本文档的版本 | 本文档 |

完成条件：已记录 CPU 与 CUDA 的现状 RTF・VRAM・E-1〜E-3 的结果。

### Phase 1：用 GPU 加速

| # | 工作 | 对象文件 |
|---|---|---|
| 1-1 | 创建 `dsp.py`（§5.1）。用 `test_dsp.py` 与 torchaudio 2.6.0 进行比较（没有 torchaudio 的环境中跳过） | `vcrepair/dsp.py`、`tests/test_dsp.py` |
| 1-2 | 将 `Denoiser._segment` 替换为 `dsp`。dither 的随机数在 CPU 上生成。确认在 CPU 上与当前输出按位相同，或 E-1 在 60 dB 以上 | `clarity.py` |
| 1-3 | 在与模型相同的设备上计算特征量・STFT・iSTFT（FR-CLG-01） | `clarity.py` |
| 1-4 | 批处理（§5.2）。首先比较批大小 1 与 B 的输出。根据 VRAM 决定 B | `clarity.py`、`tests/test_clarity.py` |
| 1-5 | VRAM 不足时的重试与切换到 CPU（FR-CLG-03・04）。Sidon 也加入同样的处理 | `clarity.py`、`sidon.py` |
| 1-6 | 确定性的设置（`cudnn.deterministic`）与 AT-CLG-02 | `clarity.py` |
| 1-7 | 评估 AMP（§5.3）。仅在满足条件时添加 `ClarityPrecision` | `clarity.py`、`AudioRepairOptions` |
| 1-8 | 增加结果的信息（§5.5）。在 C# 侧读取并写入日志和 `SpeechClarityReport` | `clarity.py`、`AudioRepair.cs`、`Models.cs` |
| 1-9 | 显示参考时间（FR-CLG-07）。在生成的开始界面中，当清晰化开启时显示“设备・参考时间”。文案用 `trUi` 的键做成 4 种语言 | `PipelineRunner.cs`、`Api.cs`、`app.js`、UI 的翻译 |
| 1-10 | 执行 AT-CLG-01〜06，并将结果记录到 §10 | — |

### Phase 2：ARM64 的原生 CPU

| # | 工作 | 对象文件 |
|---|---|---|
| 2-1 | 在 x64 的 PC 上确认依赖关系能否解析：`uv pip compile requirements.txt --python-platform aarch64-pc-windows-msvc --python-version 3.12 --only-binary :all:`（除 soxr 外，torch 参照 download.pytorch.org/whl/cpu）。能够解析后，生成附带哈希的锁文件（FR-CLA-04） | `audio-repair/requirements-win-arm64.lock` |
| 2-2 | 将 `sidon.py` 的 `to_16k` 和 `__main__.py` 中的确认替换为 `dsp`。在 `prepare` 中添加没有 torchaudio 时的分支（FR-CLA-05） | `sidon.py`、`__main__.py`、`tests/test_device.py` |
| 2-3 | 在 `SelectSetupRuntime` 中加入 `env-arm64-cpu`，让 `SetupRuntime` 持有获取来源和 `Fallback`。添加 `Arm64Native` 的设置 | `AudioRepair.cs`、`AudioRepairOptions` |
| 2-4 | 在 `EnsureReadyAsync` 中实现准备失败时用 `Fallback` 重新准备的处理，以及其记录（`fallback-*.json`）（FR-CLA-03） | `AudioRepair.cs` |
| 2-5 | 在 ARM64 上，用 `--require-hashes` 从锁文件安装，以代替 requirements | `AudioRepair.cs` |
| 2-6 | 在 Snapdragon X 真机上测量兼容运行和原生两种方式（U-3・U-4・U-6）。用 PyTorch 的候选版本（2.9.1・2.16.0）确认 E-1〜E-3 并决定版本 | 测量结果 |
| 2-7 | 根据测量结果，调整 PyTorch 的线程数（`torch.set_num_threads`。以性能核心数为基准）和 CPU 的批大小 | `clarity.py` |
| 2-8 | 执行 AT-CLA-01〜06，并将结果记录到 §10 | — |
| 2-9 | 未使用环境的显示与删除（FR-CLA-07。优先级 C。有时间时进行） | `Api.cs`、`app.js` |

### Phase 3：ARM64＋NVIDIA（`env-arm64-cu134`）

| # | 工作 |
|---|---|
| 3-1 | 准备满足条件的设备（Windows ARM64 上 NVIDIA 的 CC 8.9 以上 / 10.3 以上 / 12.x，驱动 ≥ 13.4）。无法准备时，在文档中将该 Phase 记为“未确认”，并告知用户可以通过 `Device=cpu` 使用 |
| 3-2 | 准备（U-5）：确认 torch 2.14.0 / torchaudio 2.11.0 的获取、`prepare` 的合格，以及 Sidon 的 CUDA 版 TorchScript 的加载 |
| 3-3 | 执行 AT-CLG-01〜03 和 AT-CLA-07。确认 Phase 1 的变更（`dsp`・批处理・VRAM 不足时的切换）能原样运行 |

### Phase 4：文档与收尾

| # | 工作 |
|---|---|
| 4-1 | 在 PRD 中追加 FR-CLG・FR-CLA・NFR・AT，并撰写修订历史（§9） |
| 4-2 | 更新实现资料（docs/IMPLEMENTATION.md）和面向用户的资料（技术资料・疑难解答・设置），并将相同的变更反映到 users-guide 的 en / ko / zh-CN |
| 4-3 | 运行 `node scripts/verify-localized-docs.mjs` 和 `node ui/verify-localization.mjs` |

### Phase 5（可选）：NPU・DirectML

仅在满足 §5.6 的着手条件时，作为另一个计划开始。

### 工作顺序与估算

| Phase | 前提 | 估算（1 人） |
|---|---|---|
| 0 | 无 | 2〜3 天 |
| 1 | 0 | 4〜6 天 |
| 2 | 1-1・1-2（`dsp.py`）、Snapdragon X 真机 | 4〜5 天 |
| 3 | 1、ARM64＋NVIDIA 设备 | 1〜2 天（如果有设备） |
| 4 | 1・2（3 只反映结果） | 1〜2 天 |

Phase 1 的 1-3 及以后，与 Phase 2 的 2-1・2-3〜2-5 互不相关，因此可以并行推进。

---

## 7. 测试与验证

### 7.1 自动测试

| 种类 | 测试 | 内容 |
|---|---|---|
| Python | `tests/test_dsp.py`（新建） | 将 §5.1 的 4 个函数与 torchaudio 进行比较（没有 torchaudio 时跳过）。同一 seed 产生相同的随机数 |
| Python | `tests/test_clarity.py` | 批大小 1 与批大小 B 的输出相同。在 VRAM 不足（抛出 `OutOfMemoryError` 的模拟）时，先减小批大小再切换到 CPU。存在 `info["timing"]` |
| Python | `tests/test_device.py` | 没有 torchaudio 的环境中 `prepare` 的结果 |
| C# | `AudioHealthTests`（`SelectSetupRuntime`） | ARM64 无 NVIDIA → `env-arm64-cpu`。`Arm64Native=off` → `env-x64-cpu`。ARM64＋NVIDIA → `env-arm64-cu134`。x64 与现在相同 |
| C# | 同上（`ValidatePreparedWorker`） | 在 `AudioVersion` 为 null 的环境中不核对 torchaudio |
| C# | 同上（准备的重试） | 第 1 次准备失败时用 `Fallback` 重新准备，并留下记录（Python 和获取处理使用模拟） |

要运行的命令：

```powershell
# Python（audio-repair の環境で）
python -m pytest audio-repair/tests -q
# C#（関係するテストだけ。アプリが起動中で DLL がロックされている場合は --artifacts-path をリポジトリ内に指定する）
dotnet test --project tests/VideoCreator.Tests --filter-class "*AudioHealthTests"
```

（上述命令中的注释含义：第 1 条为“Python（在 audio-repair 的环境中）”；第 2 条为“C#（只运行相关测试。若应用正在运行而 DLL 被锁定，则将 --artifacts-path 指定到仓库内）”。）

### 7.2 真机验证

| 设备 | 要做的事 |
|---|---|
| x64 ＋ RTX 4060 Laptop（开发机） | Phase 0・1 的测量，AT-CLG-01〜06 |
| Snapdragon X Elite / Plus（Windows 11 24H2 及以后） | Phase 2 的测量，AT-CLA-01〜06 |
| Windows ARM64 ＋ NVIDIA | Phase 3，AT-CLA-07 |

### 7.3 第三方可以确认的内容

- **基准实现**：`dsp.py` 的正确性通过与 torchaudio 2.6.0（官方实现）的输出比较来判定。
- **客观指标**：SI-SDR・STOI・ESTOI 用公开的定义和实现（pystoi）计算。等价性（E-1〜E-3）只要有输入输出的 WAV 和脚本，任何人都能得到相同的结果。
- **输出的同一性**：将输出的 SHA-256 记录在 §10，使任何人都能确认同一环境下的确定性。
- **分发物**：PyTorch 的 wheel 用发布方的 SHA-256 核对，其他用锁文件的哈希核对。
- **听感上的差异**：如果出现不满足 E-1（SI-SDR 40 dB）的环境，则通过 ABX 测试（将同一区间与基准比较，尝试 20 次能否分辨）来判断。

---

## 8. 风险与对策

| ID | 风险 | 影响 | 对策 |
|---|---|---|---|
| R-1 | `dsp.fbank` 与 torchaudio 不完全一致（FFT 的实现差异等） | 不满足等价性的标准 | 按容许误差（≤ 1e-4）判定。不满足时，找出产生差异的阶段并修正。作为最后手段，x64 继续使用 torchaudio，仅在 ARM64 上使用 `dsp`（E-1〜E-3 为必需） |
| R-2 | MossFormer2 不能正确处理批维度 | 批处理导致结果改变 | 在 1-4 的一开始进行比较。若无法处理，则通过 CUDA 流重叠处理窗口等其他方法减少 G1 |
| R-3 | ARM64 原生 PyTorch（CPU）比兼容运行慢，或程度相当 | 构建原生环境的好处很小 | 在 Phase 2-6 中测量两者，并决定默认值（NFR-CLA-03）。`dsp.py` 在 x64 上也会使用，因此不会浪费 |
| R-4 | clearvoice 0.1.2・`rotary-embedding-torch==0.8.3` 在新版 PyTorch 上无法运行 | 在 `env-arm64-cpu`・`env-arm64-cu134` 中无法运行 | 在 Phase 2-6 中缩小版本范围。必要时将 MossFormer2_SE 的 7 个文件（Apache-2.0）纳入 `vcrepair/third_party/`，自行管理版本固定 |
| R-5 | 依赖包的新版本不再提供 win_arm64 版 | 准备失败 | 用锁文件固定版本和哈希（FR-CLA-04）。失败时以兼容运行继续（FR-CLA-03） |
| R-6 | Sidon 的 TorchScript 无法在 ARM64 的 PyTorch 中加载 | 无法为电话带宽的录音补充高音 | 只停止带宽补充并给出警告（清晰化本身继续）。向 Sidon 的发布方确认在 ARM64 上的运行情况 |
| R-7 | 由于 GPU 驱动或其他应用导致 VRAM 不足 | 失败或延迟 | FR-CLG-03 的重试与切换到 CPU |
| R-8 | fp16 导致音质改变 | 质量下降 | 默认关闭。仅在满足 E-1〜E-3 时才允许使用 |
| R-9 | 对于长录音（3 小时），在内存中持有多条整个声道的数据（G6） | 超出 NFR-PERF-05（4 GB） | 不在本计划范围内。在 Phase 0 中测量 3 小时音频的峰值内存，若超出则另立计划（将声道分成区间处理） |
| R-10 | 无法准备 ARM64＋NVIDIA 设备 | 无法确认 Phase 3 | 明确记为“未确认”，并告知可以通过 `Device=cpu` 使用 |

---

## 9. 文档的更新

| 文档 | 要修改的内容 |
|---|---|
| docs/PRD.md | 在 §7 中追加 FR-CLG-01〜08・FR-CLA-01〜08，在 §11 中追加 NFR-CLG・NFR-CLA，在 §14 中追加 AT-CLG・AT-CLA，并撰写修订历史 |
| docs/IMPLEMENTATION.md | 运行环境的表格（`env-arm64-cpu`・`Fallback`）、`dsp.py`、批处理、VRAM 不足时的处理、测量机制与结果 |
| users-guide/technical-reference.md | 准备一栏（ARM64 的原生与兼容运行）、清晰化已确认的范围（GPU・ARM64 的速度） |
| users-guide/troubleshooting.md | 时间的参考（GPU・ARM64）。ARM64 上准备失败时的说明 |
| 设置的资料 | `AudioRepair:Arm64Native`、（若采用）`AudioRepair:ClarityPrecision` |
| users-guide/en・ko・zh-CN | 将相同的变更反映到上述 3 份面向用户的文档中 |

---

## 10. 测量记录（在 Phase 0〜3 中填写）

| 环境 | 设备 | 条件 | RTF（去噪） | RTF（整体） | VRAM 最大 | E-1（最小 SI-SDR） | E-2・E-3 | 输出的 SHA-256（2 次） |
|---|---|---|---|---|---|---|---|---|
| env-x64-cpu | i7-13800H | 5 种条件 / 60 分钟 | | 1.5〜1.9（已有值） | — | 基准 | 基准 | |
| env-x64-cu124 | RTX 4060 Laptop | 同上 | | | | | | |
| env-x64-cpu（兼容运行） | Snapdragon X | 同上 | | | — | | | |
| env-arm64-cpu | Snapdragon X | 同上 | | | — | | | |
| env-arm64-cu134 | ARM64＋NVIDIA | 同上 | | | | | | |

### Windows x64 CUDA 的实测

RTX 4060 Laptop（8 GiB）、Core i7-13800H、PyTorch / torchaudio 2.6.0+cu124、
FP32。音频是用 Windows 的日语合成语音在本地制作的。音频・模型不包含在仓库中。
重现步骤请参阅[基准测试](../../../audio-repair/bench/README.md)。

| 条件（单声道） | 去噪 RTF | 整体 RTF | PyTorch 的预留峰值 | 判定 |
|---|---:|---:|---:|---|
| 排风扇＋嗡声 60 秒，原有 CUDA，第 2 次 | 0.0697 | 0.0903 | 258 MiB | 比较基准 |
| 排风扇＋嗡声 60 秒，优化后 CUDA，第 2 次 | 0.0268 | 0.0353 | 1,084 MiB | 整体约快 2.56 倍。相对于 CPU 基准的 SI-SDR 为 127.28 dB。批大小 1 对 19 为 130.56 dB |
| 排风扇＋嗡声 60 分钟，优化后 CUDA，第 2 次 | 0.0376 | 0.0783 | 1,662 MiB | 在 NFR-CLG-01・02 的目标之内 |
| 排风扇＋嗡声 60 秒，CUDA 内存上限 10% | 0.0827（首次） | 0.1459（首次） | 818 MiB | 从 19 缩小到 9 并在 GPU 上完成。相对于 CPU 基准的 SI-SDR 为 127.47 dB，E-2・E-3 合格 |
| 电话带宽 60 秒，CUDA＋Sidon，第 2 次（在添加 Sidon 开始前释放缓存之前） | 0.0340 | 0.4840 | 11,124 MiB | 在 6 个区间采用 Sidon。在 NFR-CLG-03・05 的目标之外 |
| 电话带宽 60 秒，CUDA＋Sidon，第 2 次（以 cuDNN 确定性设置直接运行 Sidon） | 0.0249 | 0.3901 | 11,202 MiB | 在 NFR-CLG-03・05 的目标之外 |
| 电话带宽 60 秒，CUDA＋Sidon，首次（现行实现） | 0.0251 | 0.2029 | 4,782 MiB | 包含 4.4 秒的加载。在 NFR-CLG-03・04 的目标之内 |
| 电话带宽 60 秒，CUDA＋Sidon，第 2 次（现行实现） | 0.0251 | 0.1288 | 4,794 MiB | 比旧实现约快 3.0 倍。在 NFR-CLG-03・05 的目标之内 |

- 电话带宽之所以慢，原因在于 Sidon 的解码器。为了去噪而在全局设置 `cudnn.deterministic=True` 后，
  Sidon 的解码器慢了约 9 倍（每 60 秒从 1.9 秒 → 10.5 秒），预留内存也超过 8 GiB，溢出到了共享内存。
  只在优化后的 CUDA 路径中，在 Sidon 运行期间将 cuDNN 恢复为默认的算法选择（`benchmark=False`，无 TF32，FP32）。
  同时停用了 TorchScript 的图优化。启用优化时，从第 2 次调用起图会被替换，输出也随之改变，
  旧实现在同一进程的第 1 次与第 2 次之间输出的 SHA-256 不同。现行实现在第 1 次・第 2 次・不同进程之间全部一致。
  Sidon 单独的输出相对于 CPU 版的 SI-SDR 为 96.48 dB，与旧实现（96.48 dB）相同。相对于旧实现的输出为 137.28 dB。
- 模型首先只从 Hugging Face 的本地缓存加载，仅对缓存中没有的文件从网络获取。
  以前每个模型都会向 Hub 查询。

- 60 秒评估集的 5 种条件和 60 分钟的素材，CUDA 的 2 次输出均按位一致。
  60 分钟的 SHA-256 为 `ec2f7139286a82efdbc1ae06c0911c7b5c5e024129c407dec360912247df981d`。
  电话带宽的 SHA-256（下方重新制作的评估集），在 3 个进程中各处理第 1 次・第 2 次、共计 6 次全部为
  `400542e833395d903fb8957572cf0ed7891bb7e28f0ed348d243995c556ef5bc`。
- 模型已获取时的首次加载（`load`），在包含 Sidon 的电话带宽下，5 个不同进程为 4.4〜5.3 秒。
  即使在从未缓存模型的状态复制之后，也约为 2.7 秒（不含 `import`），在 NFR-CLG-04 的目标之内。
  不过变更后的第一次运行耗时 93.1 秒。在不使用网络的设置（`HF_HUB_OFFLINE=1`）或
  没有文件缓存的状态下无法重现，原因尚未查明。旧测量中的 80.3 秒也可能是同样的现象。
- 电话带宽的预留峰值 4,794 MiB，是 8 GiB GPU 在测量时空闲容量 7,109 MiB 的 67%，处于 NFR-CLG-05 中 8 GB 条件的范围内。
  Sidon 的分配峰值为 4,696 MiB，因此在 4 GB 的 GPU 上预计会在 Sidon 处理途中切换到 CPU（未验证）。
- GPU 的批大小在首次的 1 个窗口中测量内存后决定。CPU 的处理路径和缓存的版本号保持不变。
  为避免音质・计算量不同的变更，没有加入 AMP。ARM64 特有的实现・验证尚未着手。

评估集是用 Windows 的日语合成语音重新制作的（与之前的评估集是不同的语音）。

| 60 秒的评估集 | 相对于 CPU 输出的 SI-SDR（E-1，40 dB 以上） | E-2・E-3 |
|---|---:|---|
| 排风扇＋嗡声 | 128.100 dB | 合格 |
| 他人的说话声 | 115.581 dB | 合格 |
| 混响 | 132.793 dB | 合格 |
| 电话带宽 | 57.451 dB | 合格 |
| 干净 | 133.775 dB | 合格 |

- 电话带宽在全部 6 个区间都使用 Sidon 的高频，因此 CPU 版与 CUDA 版 Sidon 的差异仍然存在，SI-SDR 低于其他条件。
  旧实现（以 cuDNN 确定性设置直接运行 Sidon）在同一评估集上也是 57.451 dB，本次变更没有造成下降。
- 排风扇＋嗡声在无 Sidon 时的整体 RTF 第 2 次为 0.0363，与上次的 0.0353 相当。

- AT-CLG-04：用左右内容不同的 10 分钟素材，在生成开始前确认显示为 CUDA・约 6 分钟的估算。
  清晰化约 200 秒完成，并在结果和日志中记录了 GPU 名称、批大小 32、预留峰值 1,662 MiB 以及各阶段的时间。
  预留峰值是 PyTorch 分配器的测量值，与专用 VRAM 的实际使用量相区别。
- AT-CLG-06：将同一项目以 `Device=cpu` 重新启动后，估算显示为复用缓存・0 秒。
  重新生成在 3 个候选上完成，清晰化工作进程没有重启，已处理文件的更新时间和已保存的 CUDA 报告均保持不变。
