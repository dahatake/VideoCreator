# 음성 클리어화: GPU와 Windows ARM64의 PRD와 구현 계획

<!-- language-nav -->
[日本語](../../../work/202612241710-SpeechClearImplementation-GPU-ARM64.md) | [English](../../en/work/202612241710-SpeechClearImplementation-GPU-ARM64.md) | [한국어](202612241710-SpeechClearImplementation-GPU-ARM64.md) | [简体中文](../../zh-CN/work/202612241710-SpeechClearImplementation-GPU-ARM64.md)
<!-- /language-nav -->

| 항목 | 내용 |
|---|---|
| 버전 | 0.2(2026-12-24, Windows x64 CUDA 실측을 §10에 추가) |
| 대상 기능 | 편집 설정 "음성 클리어화"(`speech_clarity`. `SpeechClarity.Version` = 1) |
| 관련 코드 | [clarity.py](../../../audio-repair/vcrepair/clarity.py), [sidon.py](../../../audio-repair/vcrepair/sidon.py), [__main__.py](../../../audio-repair/vcrepair/__main__.py), [AudioRepair.cs](../../../src/VideoCreator.Core/Audio/AudioRepair.cs), [PipelineRunner.cs](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs) |
| 관련 요구 사항 | PRD NFR-MNT-01(Windows 11 x64/arm64), NFR-PERF-01·05, NFR-REL-02·04 |
| 구성 | §1 현황과 확인된 사실 → §2 측정의 정의 → §3 PRD-A(GPU) → §4 PRD-B(ARM64) → §5 설계 → §6 구현 계획 → §7 테스트·검증 → §8 위험 → §9 문서 갱신 |

---

## 0. 결론

1. **GPU**: 현재 구현으로도 CUDA에서 동작하지만, 창(4초)을 하나씩 처리하고 특징량·STFT를 CPU에서 만든 뒤 GPU로 보내고 있습니다. 먼저 계측 구조를 만들어 현재 속도를 측정합니다. 그런 다음 특징량의 GPU화와 창의 배치 처리를 **CPU와 같은 결과가 나오는 것(§2.3의 등가성)을 지키면서** 도입합니다. fp16은 품질 차이를 측정한 후에 결정하며, 기본값은 꺼짐으로 합니다.
2. **ARM64**: NVIDIA GPU가 없는 ARM64 기기(Snapdragon X 등)에서는 현재 x64의 Python과 PyTorch를 호환 실행하고 있습니다. PyTorch에는 Windows ARM64 네이티브 CPU 버전(2.7.0~2.16.0)이 있지만, **torchaudio에는 Windows ARM64 버전이 없습니다**(PyPI와 download.pytorch.org 양쪽에서 확인). torchaudio를 사용하는 곳은 우리 코드의 4곳뿐이므로, **같은 계산을 PyTorch만으로 작성한 `vcrepair/dsp.py`로 교체**하고 네이티브 `env-arm64-cpu`를 추가합니다. 호환 실행은 네이티브 버전 준비에 실패했을 때의 예비로 남겨 둡니다.
3. ARM64와 NVIDIA의 조합(`env-arm64-cu134`)은 선택 처리는 되어 있지만 실제 기기에서 실행해 보지 않았습니다. 해당 기자재를 준비하여 인수 테스트를 통과시킵니다.
4. NPU(QNN)와 DirectML은 위 1~3이 끝난 후에 판단하는 선택적 단계(Phase 5)로 합니다. 마스크를 추정하는 부분만 ONNX로 내보내야 하며, 양자화로 품질이 떨어질 우려가 있기 때문입니다.

---

## 1. 현황과 확인된 사실

### 1.1 실행 환경 선택 방법(`PythonAudioRepairer.SelectSetupRuntime`)

| PC | 환경 이름 | Python | PyTorch / torchaudio | 취득처 | 실제 기기 확인 |
|---|---|---|---|---|---|
| Windows x64, CUDA 없음 | `env-x64-cpu` | x86_64 | 2.6.0 / 2.6.0(cpu) | download.pytorch.org | 완료(i7-13800H) |
| Windows x64, NVIDIA(CC 5~9, 드라이버 ≥ 12.4) | `env-x64-cu124` | x86_64 | 2.6.0 / 2.6.0(cu124) | download.pytorch.org | **미확인**(RTX 4060 Laptop, CC 8.9로 확인 가능) |
| Windows x64, NVIDIA(CC 5~9, 드라이버 ≥ 11.8) | `env-x64-cu118` | x86_64 | 2.6.0 / 2.6.0(cu118) | download.pytorch.org | 미확인 |
| Windows x64, NVIDIA(CC 10/12, 드라이버 ≥ 12.8) | `env-x64-cu128` | x86_64 | 2.7.1 / 2.7.1(cu128) | download.pytorch.org | 미확인 |
| Windows ARM64, NVIDIA(CC 8.9 이상 / 10.3 이상 / 12.x, 드라이버 ≥ 13.4) | `env-arm64-cu134` | aarch64 | 2.14.0 / 2.11.0(cu134) | pypi.nvidia.com/nvtorch_oot | **미확인** |
| Windows ARM64, CUDA 없음 | `env-x64-cpu`(호환 실행) | **x86_64** | 2.6.0 / 2.6.0(cpu) | download.pytorch.org | **미확인** |

- 환경은 uv로 만듭니다(Python 3.12). PyTorch의 wheel은 배포처가 공개한 SHA-256과 대조합니다. ARM64용 soxr는 동봉된 wheel을 사용합니다(`audio-repair/wheels/soxr-1.1.0-cp312-abi3-win_arm64.whl`).
- 준비가 끝나면 `ready-v{EnvVersion}.{SetupRevision}-{환경 이름}-{torch}.json`을 기록합니다. 현재 `EnvVersion` = 1, `SetupRevision` = 3입니다.
- `prepare`는 PyTorch와 torchaudio의 버전·태그, `device`, CUDA 사용 가능 여부를 반환합니다. `ValidatePreparedWorker`는 그것이 선택한 환경과 일치하는지 대조합니다.

### 1.2 배포처에서 확인한 사실(2026-12-24 시점)

| 항목 | 결과 | 확인 방법 |
|---|---|---|
| PyTorch의 Windows ARM64 CPU 버전 | cp312의 win_arm64가 2.7.0~2.16.0(2.11 제외)에 있음 | `https://download.pytorch.org/whl/cpu/torch/`의 목록 |
| PyTorch의 Windows ARM64 버전(PyPI) | 없음(2.16.0은 win_amd64만) | PyPI JSON API |
| torchaudio의 Windows ARM64 버전 | **PyPI에도 download.pytorch.org에도 없음** | 위와 같음 |
| numpy 2.5.5·scipy 1.18.1·soundfile 0.14.0 | win_arm64 버전 있음(cp312) | PyPI JSON API |
| tokenizers·safetensors·hf-xet·pyyaml·regex·charset-normalizer·sentencepiece·psutil | win_arm64 버전 있음 | 위와 같음 |
| transformers·huggingface_hub·einops·rotary-embedding-torch·torchinfo·yamlargparse·pystoi·protobuf | 순수 Python(`none-any`) | 위와 같음 |
| soxr | win_arm64 버전 없음(동봉된 자체 빌드로 대응 완료) | 위와 같음 |
| onnxruntime 1.32.0·onnxruntime-qnn 2.9.0 | win_arm64 버전 있음(cp312) | 위와 같음 |
| onnxruntime-directml 1.24.4 | win_arm64 버전 없음 | 위와 같음 |
| torchaudio의 향후 | 2.9부터 유지보수만. `compliance.kaldi`·`functional`의 대부분은 남음. I/O는 TorchCodec으로 이동 | [pytorch/audio#3902](https://github.com/pytorch/audio/issues/3902) |
| clearvoice 0.1.2가 읽어 들이는 것 | `clearvoice/__init__.py` → `network_wrapper.py`(argparse·json·yamlargparse·torch.nn) → `models/mossformer2_se/*`(torch·einops·rotary_embedding_torch). 이 경로는 **torchaudio를 읽어 들이지 않음**(torchaudio를 사용하는 것은 `utils/decode*.py`·`dataloader`이며, 현재 구현에서는 읽어 들이지 않음) | wheel을 풀어서 import 문을 확인 |

**우리 코드에서 torchaudio를 사용하는 곳**(모두 4곳)

| 위치 | 함수 | 용도 |
|---|---|---|
| `clarity.py` `Denoiser._segment` | `compliance.kaldi.fbank` | MossFormer2의 입력(60차원 멜). dither = 1.0 |
| 위와 같음 | `functional.compute_deltas` ×2 | Δ·ΔΔ |
| `sidon.py` `Sidon.to_16k` | `functional.highpass_biquad`(50 Hz), `functional.resample`(→16 kHz) | Sidon의 전처리 |
| `__main__.py` `prepare` | `functional.resample` | 준비 확인 |

### 1.3 GPU에서 느려질 것 같은 곳(코드에서 알 수 있는 것)

| # | 위치 | 내용 | 영향 |
|---|---|---|---|
| G1 | `Denoiser.enhance` | 4초 창(3초씩 이동)을 하나씩 처리하고 있음(배치 1) | 60분 음성에서 약 1,200회 모델을 호출함. GPU의 병렬성을 다 쓰지 못함 |
| G2 | `Denoiser._segment` | fbank·Δ·STFT·iSTFT를 CPU에서 계산하고, 특징량을 GPU로 보내 마스크를 CPU로 되돌리고 있음 | 창마다 CPU에서 계산하고 GPU와 2번 주고받음 |
| G3 | 위와 같음 | `torch.manual_seed(seed)`로 CPU의 난수를 고정하여 dither를 만들고 있음 | 특징량을 GPU에서 만들면 난수가 바뀌어 CPU와 결과가 어긋남(§5.1에서 대처) |
| G4 | `Sidon.restore` | 96초마다 처리함. 대역이 7 kHz 미만일 때만 사용 | 전화 대역 녹음에서는 처리 시간의 대부분을 차지할 우려가 있음 |
| G5 | `finish`·`extend_band`·`stoi` | numpy·scipy로 CPU 처리(FIR은 4,095탭, STOI는 10초마다) | 처리 시간의 비율은 Phase 0에서 측정함. GPU화 대상으로 할지는 그 결과로 결정함 |
| G6 | `clarify_channel` | 1채널 전체를 float32로 여러 개 가지고 있음(x·d·y·저역·고역) | 3시간 음성에서는 1개가 2 GB를 넘어 NFR-PERF-05(4 GB)를 초과함. GPU·ARM64와는 별개의 과제(§8 R-9) |

### 1.4 아직 알지 못하는 것

- U-1: RTX 4060 Laptop(8 GB)에서의 단계별 속도(RTF)와 VRAM 최대 사용량
- U-2: CPU와 CUDA에서 출력이 얼마나 다른지(§2.3의 기준을 충족하는지)
- U-3: Snapdragon X에서 x64 호환 실행했을 때의 속도. 호환 실행에서 x64의 PyTorch(MKL·oneDNN)가 AVX/AVX2 경로로 동작하는지
- U-4: 네이티브 ARM64 PyTorch(CPU)의 속도와, x64와 같은 결과가 나오는지
- U-5: `env-arm64-cu134`(torch 2.14 / torchaudio 2.11)에서 MossFormer2·Sidon의 TorchScript·`compute_deltas` 등이 동작하는지
- U-6: Sidon의 TorchScript(`feature_extractor_cpu.pt`·`decoder_cpu.pt`)를 ARM64 PyTorch에서 읽어 들일 수 있는지

---

## 2. 용어와 측정의 정의

### 2.1 속도

- **RTF**(실시간 비율) = 처리 시간 ÷ 음성 길이. 1채널당으로 측정합니다. 2채널의 내용이 다른 경우에는 2채널분의 시간을 합계한 뒤 음성 길이로 나눈 값(스테레오 RTF)도 기록합니다.
- **최초**: 모델 로드를 포함한 시간. **2회차 이후**: 같은 프로세스에서 같은 처리를 계속했을 때의 시간. 목표는 2회차 이후의 값으로 판정하고, 최초 시간은 별도로 상한을 정합니다.
- 단계: `load`(모델 로드), `features`(fbank·Δ·STFT), `model`(MossFormer2), `istft_ola`(iSTFT·중첩 합산), `sidon`, `extend`(대역 보완 판정), `finish`(HPF·EQ·디에서), `io`(입출력)
- GPU 시간은 `torch.cuda.synchronize()`를 끼워서 측정합니다. VRAM은 `torch.cuda.max_memory_allocated()`와 `max_memory_reserved()`를 기록합니다.

### 2.2 품질(합성 평가 세트)

- 깨끗한 음성에 잡음 등을 더해 만든 5가지 조건(환풍기+험 5 dB, 말소리 웅성거림 5 dB, 잔향 RT60 0.6초+잡음 15 dB, 전화 대역+잡음 20 dB, 잡음 없음)에서 SI-SDR, STOI, ESTOI, 4~12 kHz의 로그 스펙트럼 거리(LSD)를 측정합니다.
- 기준값은 현재 CPU 버전(`env-x64-cpu`)의 결과입니다(예: 환풍기+험에서 SI-SDR 15.4 dB·ESTOI 0.93, 전화 대역에서 LSD 6.9 dB).

### 2.3 등가성(어느 환경에서도 같은 결과가 나오는 것)

환경이나 디바이스가 달라도 같은 입력에서 **같다고 간주할 수 있는 출력**이 나오는지를 다음 3가지로 판정합니다.

| 판정 | 기준 | 이유 |
|---|---|---|
| E-1 파형 | 기준(`env-x64-cpu`) 출력에 대한 SI-SDR이 **40 dB 이상**(채널별) | 차이가 −40 dB 이하이면 들어서는 알 수 없음. 부동소수점 계산 순서의 차이는 허용함 |
| E-2 지표 | §2.2의 각 지표와 기준의 차이가 SI-SDR ±0.1 dB, STOI·ESTOI ±0.005, LSD ±0.3 dB 이내 | 품질이 바뀌지 않았음을 확인함 |
| E-3 판정 | 대역을 보완할지 여부(`applied`·`blocks_used`), `presence_db`(±0.05 dB), `deessed_ms`(±5%)가 기준과 같음 | 임계값 근처에서 판정이 반전되지 않았음을 확인함 |

- 같은 환경에서 2번 처리한 출력은 **비트 단위로 같을 것**을 요구합니다(결정성). CUDA에서는 `torch.backends.cudnn.deterministic = True`·`benchmark = False`로 하고, 그래도 같아지지 않는 경우에는 차이를 E-1 범위로 기록하여 받아들일지를 결정합니다.
- 클리어화 결과는 `audio-clarity-v1` 등의 폴더에 저장하여 재사용하며, 디바이스는 캐시 키에 포함하지 않습니다. E-1~E-3을 충족하는 한, CPU에서 만든 결과를 GPU PC에서 재사용해도 문제없습니다. 충족하지 않는 변경을 하는 경우에는 `SpeechClarity.Version`을 올립니다.

---

## 3. PRD-A: GPU(NVIDIA CUDA)로 빠르게 하기

### 3.1 목적

60분·2명(좌우 채널의 내용이 다름)의 녹음에서 클리어화를 켜면, CPU에서는 약 3~4시간이 걸립니다(RTF 1.5~1.9 × 2채널). NVIDIA GPU가 있는 PC에서는 **음질을 CPU 버전과 같게 유지하면서** 이 시간을 생성 전체의 목표(NFR-PERF-01: p50 15분)에 가깝게 합니다.

### 3.2 대상과 대상 외

- 대상: Windows x64의 NVIDIA GPU(`env-x64-cu118`·`cu124`·`cu128`). 기준 기기는 RTX 4060 Laptop(8 GB, CC 8.9). 최저 조건은 VRAM 4 GB입니다.
- 대상 외: AMD·Intel GPU(DirectML·ROCm), macOS의 MPS, Linux의 CUDA. 이것들은 Phase 5 또는 별도 계획에서 다룹니다. 최종 내보내기의 NVENC도 대상 외입니다(NFR-REL-04의 결정성을 우선하기 위해).

### 3.3 사용자 스토리

- US-G1: GPU가 있는 PC에서 클리어화를 켜도 생성 대기 시간이 크게 늘어나지 않는다.
- US-G2: GPU가 다른 처리에 사용되고 있거나 VRAM이 부족해도 클리어화가 실패하지 않고 끝난다(느려져도 된다).
- US-G3: 생성을 시작하기 전에 클리어화에 걸리는 대략적인 시간과, GPU와 CPU 중 어느 쪽으로 처리하는지 알 수 있다.

### 3.4 기능 요구 사항

| ID | 요구 사항 | 우선순위 |
|---|---|---|
| FR-CLG-01 | 특징량(fbank·Δ·ΔΔ), STFT, 마스크 적용, iSTFT를 모델과 같은 디바이스에서 계산한다. dither 난수는 CPU에서 현재와 같은 순서로 만든 뒤 보내어, CPU 버전과 등가인 결과로 한다(§5.1) | M |
| FR-CLG-02 | 창을 묶어서(배치로) 모델에 전달한다. 배치 크기는 VRAM 여유 용량과, Phase 0에서 측정한 "1창당 VRAM"으로 결정한다(상한 32, 하한 1) | M |
| FR-CLG-03 | VRAM 부족으로 실패한 경우(`torch.cuda.OutOfMemoryError`)는 `empty_cache()` 후 배치를 절반으로 줄여 같은 창부터 다시 한다. 1로도 실패하면 그 음성을 CPU에서 처음부터 처리하고, 경고에 이유를 표시한다 | M |
| FR-CLG-04 | Sidon(대역 보완)도 같은 GPU에서 실행한다. VRAM이 부족하면 FR-CLG-03과 마찬가지로 CPU로 전환한다 | M |
| FR-CLG-05 | 반정밀도(fp16 / bf16의 autocast)는 **기본값을 꺼짐**으로 한다. Phase 1의 평가에서 E-1~E-3을 충족한 경우에만 `AudioRepair:ClarityPrecision`(`fp32` / `auto`)의 `auto`로 사용할 수 있게 한다 | S |
| FR-CLG-06 | 처리한 디바이스, GPU 이름, 배치 크기, VRAM 최대 사용량, 단계별 시간을 클리어화 결과(`SpeechClarityReport`)와 로그에 남긴다. CPU로 전환한 경우에는 그 이유도 남긴다 | M |
| FR-CLG-07 | 클리어화를 켠 프로젝트에서 생성을 시작하기 전에 대략적인 시간과 디바이스(예: "GPU로 약 6분", "CPU로 약 2시간")를 보여 준다. 대략적인 시간은 소재 길이, 처리할 채널 수, 그 PC에서 지난번 측정한 RTF로 계산한다. 아직 측정하지 않은 PC에서는 같은 종류 디바이스의 표준값을 사용한다 | S |
| FR-CLG-08 | 클리어화를 GPU로 처리하는 동안에는 같은 GPU를 사용하는 다른 처리(DirectML 얼굴 검출 등)와 동시에 실행하지 않는다. 현재의 순서(생성 처음에 클리어화를 마친 후 분석한다)를 유지하고, 테스트로 확인한다 | M |

### 3.5 비기능 요구 사항

| ID | 항목 | 목표 | 측정 방법 |
|---|---|---|---|
| NFR-CLG-01 | 잡음을 제거하는 단(`features`~`istft_ola`)의 RTF(2회차 이후, RTX 4060 Laptop) | **0.05 이하**(60분 음성 1채널에서 3분 이하) | `bench_clarity.py`, 60분 합성 음성 |
| NFR-CLG-02 | 클리어화 전체의 RTF(Sidon 없음) | **0.10 이하** | 위와 같음 |
| NFR-CLG-03 | 클리어화 전체의 RTF(전화 대역에서 Sidon을 사용하는 경우) | **0.30 이하** | 전화 대역 조건 |
| NFR-CLG-04 | 최초 모델 로드 | 30초 이하(SSD, 모델 취득 완료) | `load`의 시간 |
| NFR-CLG-05 | VRAM 최대 사용량 | 4 GB GPU에서 동작함. 8 GB에서는 여유 용량의 70% 이하 | `max_memory_reserved` |
| NFR-CLG-06 | 품질 | §2.3의 E-1~E-3을 충족함(CPU 버전과 등가) | `equivalence.py` |
| NFR-CLG-07 | 결정성 | 같은 환경에서 2번 처리한 출력이 비트 단위로 같음(불가능한 경우에는 E-1 범위로 기록) | 위와 같음 |
| NFR-CLG-08 | CPU 버전의 속도 | 지금보다 느려지지 않음(RTF 악화 5% 이내). CPU에서도 배치화로 빨라진다면 그것을 사용함 | `bench_clarity.py --device cpu` |

> 목표 수치는 잠정값입니다. Phase 0에서 현황을 측정한 후 재검토하고, 이 문서의 버전을 올려 확정합니다. 현재 상태에서 NFR-CLG-01을 충족한다면 Phase 1은 FR-CLG-03·06·07만으로 합니다.

### 3.6 인수 테스트

| ID | Given | When | Then |
|---|---|---|---|
| AT-CLG-01 | RTX 4060 Laptop, `env-x64-cu124`, 평가 세트 5가지 조건(각 60초)과 60분 합성 음성 | `bench_clarity.py`를 CPU와 CUDA로 실행한다 | NFR-CLG-01~05를 충족하고, 5가지 조건 모두에서 E-1~E-3을 충족한다 |
| AT-CLG-02 | 위와 같음 | CUDA로 2번 실행한다 | 출력의 SHA-256이 일치한다(NFR-CLG-07) |
| AT-CLG-03 | VRAM을 인위적으로 제한한다(`torch.cuda.set_per_process_memory_fraction(0.1)`) | 클리어화를 실행한다 | 배치를 줄여서 완료하거나, CPU로 전환하여 완료한다. 결과에 전환 이유가 남고, 출력은 E-1~E-3을 충족한다 |
| AT-CLG-04 | 앱에서 2채널 10분 소재로 클리어화를 켜고 생성한다 | 생성을 시작한다 | 시작 전에 대략적인 시간과 디바이스가 표시된다. 로그와 `SpeechClarityReport`에 GPU 이름·배치 크기·VRAM·단계별 시간이 남는다 |
| AT-CLG-05 | `Device=cpu`를 지정한 PC | 같은 소재로 생성한다 | CPU로 처리하며, 결과는 AT-CLG-01의 CPU 결과와 같다 |
| AT-CLG-06 | GPU로 만든 클리어화 결과가 캐시에 있다 | `Device=cpu`로 하여 같은 소재로 생성한다 | 캐시를 재사용하고, 클리어화를 다시 하지 않는다 |

---

## 4. PRD-B: Windows ARM64에서 동작시키기

### 4.1 목적

PRD는 Windows 11 arm64를 지원 OS로 하고 있지만(NFR-MNT-01), 클리어화는 ARM64에서 실행해 본 적이 없으며, NVIDIA GPU가 없는 ARM64 기기에서는 x64의 PyTorch를 호환 실행합니다. ARM64 기기에서도 **x64와 같은 음질로, 실용적인 시간 안에** 클리어화가 끝나도록 하고, 그것을 실제 기기에서 확인합니다.

### 4.2 대상과 대상 외

- 대상 1: Snapdragon X 시리즈(X Elite / X Plus. Windows 11 24H2 이후)의 CPU.
- 대상 2: Windows ARM64와 NVIDIA GPU(`env-arm64-cu134`의 조건을 충족하는 것).
- 대상 외(Phase 5에서 판단): Snapdragon의 NPU(QNN)와 GPU(Adreno, DirectML). macOS(arm64)와 Linux(aarch64).

### 4.3 사용자 스토리

- US-A1: Snapdragon PC에서 클리어화를 켜고 생성하면, x64 PC와 같은 음질의 결과가 나온다.
- US-A2: ARM64용 부품을 취득할 수 없거나 준비에 실패해도, 호환 실행으로 처리를 계속할 수 있다.
- US-A3: 이미 호환 실행용 환경(약 3 GB)을 취득한 PC에서도 번거로움 없이 네이티브 환경으로 옮길 수 있다. 불필요해진 환경의 용량은 확인한 후에 지울 수 있다.

### 4.4 기능 요구 사항

| ID | 요구 사항 | 우선순위 |
|---|---|---|
| FR-CLA-01 | torchaudio를 사용하는 4곳을, PyTorch만으로 작성한 `vcrepair/dsp.py`(kaldi 호환 fbank, `compute_deltas`, `highpass_biquad`, `resample`)로 교체한다. **모든 환경에서 같은 구현을 사용한다**. torchaudio 2.6.0의 출력과 비교하여 허용 오차(§5.1) 범위에서 일치하는 것을 테스트로 확인한다 | M |
| FR-CLA-02 | NVIDIA GPU가 없는 Windows ARM64에서는 네이티브 `env-arm64-cpu`(Python은 `cpython-3.12-windows-aarch64-none`, torch는 `+cpu`의 win_arm64 버전, torchaudio는 넣지 않음)를 선택한다. 표시는 "CPU용(ARM64)"으로 한다 | M |
| FR-CLA-03 | `env-arm64-cpu`의 준비에 실패한 경우(취득 실패, wheel을 찾을 수 없음, `prepare` 확인 불합격)는 이유를 로그와 진행 상황에 표시하고, 현재의 `env-x64-cpu`(호환 실행)로 다시 준비한다. 설정 `AudioRepair:Arm64Native`(`auto` / `off`. 기본값은 `auto`)가 `off`이면 처음부터 호환 실행으로 한다 | M |
| FR-CLA-04 | 의존 패키지는 ARM64 환경에 한해 **버전을 고정한 잠금 파일**(`audio-repair/requirements-win-arm64.lock`. 각 wheel의 SHA-256 포함)에서 설치한다. 잠금 파일은 x64 PC에서 `uv pip compile --python-platform aarch64-pc-windows-msvc --only-binary :all: --generate-hashes`로 만든다. soxr는 동봉된 wheel을 사용한다 | M |
| FR-CLA-05 | `prepare`는 torchaudio가 없는 환경에서는 torchaudio를 확인하지 않는다. 대신 `dsp.resample`과 `dsp.fbank`의 확인(알려진 입력에 대한 출력의 요약값)을 한다. `ValidatePreparedWorker`는 `AudioVersion`이 null인 환경에서는 torchaudio의 버전을 대조하지 않는다(현재의 분기를 사용) | M |
| FR-CLA-06 | `env-arm64-cu134`(ARM64+NVIDIA)를 실제 기기에서 확인한다. MossFormer2, Sidon의 CUDA 버전 TorchScript, `dsp.py`가 동작하고, PRD-A의 인수 테스트(AT-CLG-01~03)를 충족할 것 | M |
| FR-CLA-07 | 사용하지 않는 환경의 폴더(예: 네이티브로 옮긴 후의 `env-x64-cpu`)를 설정 화면의 음성 수복 항목에 용량과 함께 표시하고, 확인한 후에 지울 수 있게 한다. 자동으로는 지우지 않는다 | C |
| FR-CLA-08 | FR-CLG-06·07(디바이스와 시간의 기록·표시)을 ARM64에서도 수행한다. 호환 실행인 경우에는 "호환 실행"이라는 것도 보여 준다 | M |

### 4.5 비기능 요구 사항

| ID | 항목 | 목표 | 측정 방법 |
|---|---|---|---|
| NFR-CLA-01 | 품질 | 네이티브 ARM64·호환 실행 어느 쪽이든 x64 기준과 §2.3의 E-1~E-3을 충족함 | `equivalence.py` |
| NFR-CLA-02 | 속도(Snapdragon X Elite, 네이티브 CPU, Sidon 없음, 2회차 이후) | 클리어화 전체의 RTF **2.0 이하**(x64의 i7-13800H와 같은 정도) | `bench_clarity.py` |
| NFR-CLA-03 | 네이티브와 호환 실행의 비교 | 네이티브의 RTF가 호환 실행의 **0.7배 이하**(30% 이상 빠름). 충족하지 않는 경우에는 기본값을 어느 쪽으로 할지 측정 결과로 결정하고 이 문서에 기록함 | 위와 같음 |
| NFR-CLA-04 | 결정성 | 같은 환경에서 2번 처리한 출력이 비트 단위로 같음 | 위와 같음 |
| NFR-CLA-05 | 취득하는 용량 | `env-arm64-cpu`는 합계 1.5 GB 이하(CPU 버전 PyTorch는 CUDA 버전보다 작음) | 환경 폴더의 크기 |
| NFR-CLA-06 | 공급처의 안전성 | 모든 wheel을 SHA-256으로 대조함(PyTorch는 배포처의 공개값, 그 외는 잠금 파일, soxr는 동봉된 고정값) | 테스트와 준비 로그 |
| NFR-CLA-07 | 기존 수복 기능 | 같은 환경을 사용하는 음성 수복(누락 보완·Sidon 수복)도 ARM64에서 x64와 같은 결과가 나옴(기존 수복 평가에서 E-1을 충족함) | 수복 평가 |

### 4.6 인수 테스트

| ID | Given | When | Then |
|---|---|---|---|
| AT-CLA-01 | x64 PC, torchaudio 2.6.0 | `test_dsp.py`를 실행한다 | `dsp.fbank`·`compute_deltas`·`highpass_biquad`·`resample`이 torchaudio와 허용 오차 내에서 일치한다 |
| AT-CLA-02 | Snapdragon X, NVIDIA 없음, 음성 수복 환경 없음 | 앱에서 클리어화를 켜고 생성한다 | `env-arm64-cpu`를 준비한다(진행 상황에 "CPU용(ARM64)"이 표시됨). 클리어화가 끝나고, 평가 세트에서 E-1~E-3·NFR-CLA-02를 충족한다 |
| AT-CLA-03 | 위와 같음, `env-x64-cpu` 준비 완료(`ready-v1.3-env-x64-cpu-2.6.0.json`이 있음) | 앱을 새 버전으로 업데이트하고 생성한다 | `env-arm64-cpu`를 새로 준비하여 사용한다. `env-x64-cpu`는 지우지 않고, 설정 화면에 "사용하지 않는 환경"으로 표시된다 |
| AT-CLA-04 | 위와 같음, ARM64 wheel을 취득할 수 없음(취득처를 차단함) | 생성한다 | 이유를 표시하고 호환 실행으로 다시 준비하여 클리어화가 끝난다. 출력은 E-1~E-3을 충족한다 |
| AT-CLA-05 | `AudioRepair:Arm64Native=off` | 생성한다 | 처음부터 호환 실행 환경을 사용한다 |
| AT-CLA-06 | Snapdragon X | 호환 실행과 네이티브 양쪽에서 `bench_clarity.py`를 실행한다 | 양쪽의 RTF와 단계별 시간을 기록하고, NFR-CLA-03을 판정한다 |
| AT-CLA-07 | ARM64+NVIDIA(조건을 충족하는 기자재) | AT-CLG-01~03을 실행한다 | 모두 합격한다 |

---

## 5. 설계

### 5.1 `vcrepair/dsp.py`: torchaudio를 사용하지 않고 같은 계산을 하기

torchaudio(BSD-2-Clause)의 해당 부분을 PyTorch만으로 다시 작성합니다. 이식한 파일 첫머리에 원래의 저작권 표시와 라이선스 문구를 남깁니다.

| 함수 | 기반으로 하는 구현 | 지켜야 할 것 | 허용 오차(torchaudio 2.6.0과의 비교) |
|---|---|---|---|
| `fbank(x, generator, device)` | `torchaudio.compliance.kaldi.fbank` | 프레임 잘라내기(`snip_edges=True`) → dither(`randn`을 프레임×창 길이 형태로 만듦) → 직류 제거 → 프리엠퍼시스 0.97 → 해밍 창 → 2,048점 FFT(2의 거듭제곱으로 올림) → 파워 → kaldi의 멜(저역 20 Hz, 고역은 나이퀴스트) → `log(max(eps, ·))` | dither = 0에서 최대 절대 오차 ≤ 1e-4. dither = 1에서도 같은 난수를 사용하면 ≤ 1e-4 |
| `deltas(x)` | `functional.compute_deltas`(`win_length=5`, `mode="replicate"`) | 계수는 (−2…2)/10 | ≤ 1e-6 |
| `highpass_biquad(x, sr, f)` | `functional.highpass_biquad`(Q = 0.707) | 계수의 식과, `lfilter`를 출력 [−1, 1]로 제한하는 동작을 같게 한다 | ≤ 1e-5 |
| `resample(x, 48000, 16000)` | `functional.resample`(`sinc_interp_hann`, `lowpass_filter_width=6`, `rolloff=0.99`) | 창을 만드는 방법과 끝부분 처리(패딩)를 같게 한다 | ≤ 1e-6 |

**dither 난수**: 현재는 `torch.manual_seed(seed)` 직후에 kaldi의 fbank가 CPU에서 `torch.randn(496, 1920)`(프레임 수 × 창 길이)을 만들고 있습니다. `dsp.fbank`는 `torch.Generator("cpu").manual_seed(seed)`로 **같은 형태·같은 순서의 난수를 CPU에서 만든 뒤** 계산할 디바이스로 보냅니다. 이렇게 하면 CPU·CUDA·ARM64 어느 쪽에서도 같은 난수가 되고(G3), 전역 난수 상태도 바꾸지 않아도 됩니다. 1창당 496프레임 × 1,920의 float32(약 3.8 MB)를 만들게 되므로, 보내는 시간도 Phase 0에서 측정합니다.

### 5.2 창의 배치 처리

```
enhance(x):
  starts = window_starts(n)               # 현재와 같음
  for batch in chunks(starts, B):
      seg   = stack(x[s:s+WINDOW] for s in batch) * 32768      # (B, WINDOW), 디바이스로
      noise = stack(randn_cpu(seed=i) for i in batch)          # 현재와 같음 seed = 창 번호
      feats = dsp.fbank(seg, noise) → deltas → cat              # (B, T, 180)
      mask  = model(feats)[-1]                                  # (B, F, T)로 가정(Phase 0에서 형태를 확인)
      spec  = stft(seg) ; y = istft(spec * mask)                # (B, WINDOW)
      out  += y * window_weight(starts, i)  (CPU에서 중첩 합산)
```


- MossFormer2의 `TestNet`이 1보다 큰 배치에서 올바르게 동작하는지(패딩이나 배치 차원의 처리)를, 먼저 배치 1과 배치 B의 출력을 비교하여 확인합니다(E-1에서 60 dB 이상을 기준으로 합니다).
- 마지막 창만은 시작 위치가 `n − WINDOW`가 되지만, 길이는 같으므로 같은 배치에 넣을 수 있습니다. `n ≤ WINDOW`인 경우에는 현재 처리 그대로 둡니다.
- 배치 크기 B는 `min(32, floor(여유 VRAM × 0.6 ÷ 1창당 VRAM))`으로 합니다. 1창당 VRAM은 Phase 0에서 측정하여 상수로 합니다.
- CPU에서도 B를 1보다 크게 하면 빨라지는지 측정하고, 빨라진다면 CPU에서도 사용합니다(NFR-CLG-08).

### 5.3 반정밀도(AMP)

- `torch.autocast("cuda", dtype=torch.float16)`를 모델 호출 부분에만 적용하고, 특징량·STFT·마스크 적용은 fp32 그대로 둡니다.
- 평가 세트에서 E-1~E-3을 충족하고 속도 개선이 1.3배 이상인 경우에만 `auto` 선택지로 남깁니다(FR-CLG-05). 충족하지 않으면 기능을 넣지 않습니다.

### 5.4 실행 환경 선택(변경 후)

| PC | 변경 전 | 변경 후 |
|---|---|---|
| Windows ARM64, NVIDIA 없음 | `env-x64-cpu`(호환 실행) | **`env-arm64-cpu`**(torch `+cpu` win_arm64, torchaudio 없음). 실패한 경우와 `Arm64Native=off`인 경우는 `env-x64-cpu` |
| 그 외 | 변경 없음 | 변경 없음(torchaudio는 설치된 채로 두지만 코드에서는 사용하지 않음) |

- `SetupRuntime`에 "실패했을 때 사용할 환경"(`Fallback`)을 추가합니다. `EnsureReadyAsync`는 준비에 실패하면 한 번만 `Fallback`으로 다시 준비하고, 그 결과를 `fallback-{환경 이름}.json`에 기록합니다. 다음부터는 네이티브 환경의 준비를 다시 할 때까지(앱 업데이트 시, 또는 사용자가 설정 화면에서 조작했을 때) `Fallback`을 사용합니다.
- `env-arm64-cpu`의 PyTorch 버전은 download.pytorch.org의 `cpu`에서 win_arm64의 cp312 버전이 있는 버전 중에서 고르며, Phase 2에서 결정합니다. 후보는 2.9.1과 최신 2.16.0입니다. clearvoice 0.1.2·`rotary-embedding-torch==0.8.3`·Sidon의 TorchScript가 동작하고, 평가에서 E-1~E-3을 충족하는 버전 중 가장 새로운 것을 고릅니다.
- 취득처는 `https://download.pytorch.org/whl/cpu/`(SHA-256 포함)입니다. `FetchTorchWheelAsync`는 현재 `WheelPlatform == "win_arm64"`에서 nvtorch_oot를 선택하고 있으므로, 취득처를 `SetupRuntime`이 갖도록 변경합니다.
- `SetupRevision`은 3 그대로, `EnvVersion`도 1 그대로 둡니다. 새 환경 이름을 추가할 뿐이므로 ready 파일 이름이 달라서 기존 환경에는 영향이 없습니다. 현재 x64 환경에서 torchaudio를 빼지는 않습니다(3 GB를 다시 취득하는 것을 피하기 위해).

### 5.5 클리어화 결과에 남기는 정보

`SpeechClarityReport`와 `clarity` 결과 JSON에 다음을 추가합니다(현재의 `Device`·`Seconds`는 남깁니다).

```json
{"runtime": {"env": "env-arm64-cpu", "torch": "2.9.1+cpu", "arch": "arm64", "emulated": false,
             "gpu": null, "batch": 8, "precision": "fp32", "fallback": null},
 "timing": {"load": 4.1, "features": 12.0, "model": 140.2, "istft_ola": 6.3, "sidon": 0, "extend": 0, "finish": 9.8},
 "vram_peak_mb": null, "rtf": 0.94}
```

- 대략적인 시간(FR-CLG-07)은 `{데이터 폴더}/audio-repair/rtf.json`에 "환경 이름·디바이스·Sidon 유무별 최근 5회 RTF의 중앙값"을 저장하여 계산합니다. 저장된 것이 없는 PC에서는 §6의 Phase 0·2에서 측정한 값을 표준값으로 사용합니다.

### 5.6 Phase 5(선택): NPU·DirectML

- 대상은 MossFormer2의 마스크를 추정하는 부분뿐입니다(입력은 180차원 특징량, 출력은 마스크). STFT·특징량·중첩 합산은 현재의 Python 그대로 사용합니다.
- 절차: `torch.onnx.export`(opset 17, 배치 차원은 고정) → onnxruntime의 CPU에서 E-1~E-3을 충족하는지 확인 → QNN의 HTP(NPU)는 QDQ 양자화(uint16 활성화·uint8 가중치)를 한 뒤 E-1~E-3과 속도를 확인 → QNN의 GPU(fp16)에서도 확인.
- 기한을 정하지 않고 시작하지 않도록, 착수 조건을 다음과 같이 정합니다: Phase 2의 결과 네이티브 CPU의 RTF가 1.0을 넘고, 또한 Snapdragon 사용자로부터 속도에 대한 요청이 있는 경우. DirectML은 onnxruntime-directml에 win_arm64 버전이 없으므로, x64의 AMD·Intel GPU용으로 별도로 판단합니다.

---

## 6. 구현 계획

각 Phase가 끝날 때, 그 Phase의 인수 테스트에 합격한 것을 확인한 후 다음으로 진행합니다.

### Phase 0: 계측 구조와 현황 파악(x64 개발기, RTX 4060 Laptop)

| # | 작업 | 산출물 |
|---|---|---|
| 0-1 | 평가 세트를 만드는 스크립트를 추가한다. 깨끗한 음성과 잡음은 리포지토리에 넣지 않고 SHA-256 포함 목록(`audio-repair/bench/manifest.json`)으로 지정한다. 일본어 음성과 잡음 코퍼스는 상업적 이용이 가능한 라이선스의 것을 고른다(후보: JVS, DEMAND, MUSAN. 채택하기 전에 라이선스를 확인한다). 60분 음성은 평가용 음성을 이어 붙여 만든다 | `audio-repair/bench/make_set.py`, `manifest.json` |
| 0-2 | 벤치마크: 단계별 시간(§2.1), RTF, VRAM 최댓값, 최초와 2회차 이후의 시간을 JSON으로 출력한다. `--device`, `--batch`, `--precision`, `--cases`, `--repeat`를 지정할 수 있게 한다 | `audio-repair/bench/bench_clarity.py` |
| 0-3 | 등가성 판정: 2개의 출력 폴더를 비교하여 E-1~E-3을 판정하고 표를 출력한다 | `audio-repair/bench/equivalence.py` |
| 0-4 | `clarity.py`에 단계별 시간을 측정하는 구조를 넣는다(`time.perf_counter`, CUDA에서는 동기화를 끼움). 결과는 `info["timing"]`에 넣는다 | `clarity.py` |
| 0-5 | `env-x64-cpu`와 `env-x64-cu124`를 준비하고, 5가지 조건과 60분 음성으로 측정한다. 현황 값(U-1·U-2)을 §10에 기록한다 | 계측 결과 |
| 0-6 | 측정한 값으로 §3.5의 목표를 재검토하고 이 문서의 버전을 올린다 | 이 문서 |

완료 조건: CPU와 CUDA의 현재 RTF·VRAM·E-1~E-3 결과가 기록되어 있을 것.

### Phase 1: GPU로 빠르게 하기

| # | 작업 | 대상 파일 |
|---|---|---|
| 1-1 | `dsp.py`를 만든다(§5.1). `test_dsp.py`에서 torchaudio 2.6.0과 비교한다(torchaudio가 없는 환경에서는 건너뛴다) | `vcrepair/dsp.py`, `tests/test_dsp.py` |
| 1-2 | `Denoiser._segment`를 `dsp`로 교체한다. dither 난수는 CPU에서 만든다. CPU에서 현재 출력과 비트 단위로 같은지, 또는 E-1에서 60 dB 이상인지 확인한다 | `clarity.py` |
| 1-3 | 특징량·STFT·iSTFT를 모델과 같은 디바이스에서 계산한다(FR-CLG-01) | `clarity.py` |
| 1-4 | 배치 처리(§5.2). 먼저 배치 1과 B의 출력을 비교한다. B를 VRAM으로부터 결정한다 | `clarity.py`, `tests/test_clarity.py` |
| 1-5 | VRAM 부족 시 재시도와 CPU로의 전환(FR-CLG-03·04). Sidon에도 같은 처리를 넣는다 | `clarity.py`, `sidon.py` |
| 1-6 | 결정성 설정(`cudnn.deterministic`)과 AT-CLG-02 | `clarity.py` |
| 1-7 | AMP를 평가한다(§5.3). 조건을 충족한 경우에만 `ClarityPrecision`을 추가한다 | `clarity.py`, `AudioRepairOptions` |
| 1-8 | 결과 정보를 늘린다(§5.5). C# 쪽에서 읽어 들여 로그와 `SpeechClarityReport`에 넣는다 | `clarity.py`, `AudioRepair.cs`, `Models.cs` |
| 1-9 | 대략적인 시간을 표시한다(FR-CLG-07). 생성 시작 화면에서 클리어화가 켜져 있을 때 "디바이스·대략적인 시간"을 보여 준다. 문구는 `trUi`의 키로 4개 언어로 한다 | `PipelineRunner.cs`, `Api.cs`, `app.js`, UI 번역 |
| 1-10 | AT-CLG-01~06을 실행하고, 결과를 §10에 기록한다 | — |

### Phase 2: ARM64 네이티브 CPU

| # | 작업 | 대상 파일 |
|---|---|---|
| 2-1 | 의존 관계를 해결할 수 있는지 x64 PC에서 확인한다: `uv pip compile requirements.txt --python-platform aarch64-pc-windows-msvc --python-version 3.12 --only-binary :all:`(soxr 제외, torch는 download.pytorch.org/whl/cpu를 참조). 해결할 수 있으면 해시 포함 잠금 파일로 만든다(FR-CLA-04) | `audio-repair/requirements-win-arm64.lock` |
| 2-2 | `sidon.py`의 `to_16k`와 `__main__.py`의 확인을 `dsp`로 교체한다. `prepare`에서 torchaudio가 없는 경우의 분기를 만든다(FR-CLA-05) | `sidon.py`, `__main__.py`, `tests/test_device.py` |
| 2-3 | `SelectSetupRuntime`에 `env-arm64-cpu`를 추가하고, `SetupRuntime`이 취득처와 `Fallback`을 갖게 한다. `Arm64Native` 설정을 추가한다 | `AudioRepair.cs`, `AudioRepairOptions` |
| 2-4 | `EnsureReadyAsync`에서 준비에 실패했을 때 `Fallback`으로 다시 준비하는 처리와 그 기록(`fallback-*.json`)을 만든다(FR-CLA-03) | `AudioRepair.cs` |
| 2-5 | ARM64에서는 requirements 대신 잠금 파일에서 `--require-hashes`로 설치한다 | `AudioRepair.cs` |
| 2-6 | Snapdragon X 실제 기기에서 호환 실행과 네이티브 양쪽을 측정한다(U-3·U-4·U-6). PyTorch 버전 후보(2.9.1·2.16.0)로 E-1~E-3을 확인하고 버전을 결정한다 | 계측 결과 |
| 2-7 | 측정 결과에 따라 PyTorch의 스레드 수(`torch.set_num_threads`. 성능 코어 수를 기준으로 함)와 CPU의 배치 크기를 조정한다 | `clarity.py` |
| 2-8 | AT-CLA-01~06을 실행하고, 결과를 §10에 기록한다 | — |
| 2-9 | 사용하지 않는 환경의 표시와 삭제(FR-CLA-07. 우선순위 C. 시간이 있으면 수행) | `Api.cs`, `app.js` |

### Phase 3: ARM64+NVIDIA(`env-arm64-cu134`)

| # | 작업 |
|---|---|
| 3-1 | 조건을 충족하는 기자재를 준비한다(Windows ARM64에서 NVIDIA의 CC 8.9 이상 / 10.3 이상 / 12.x, 드라이버 ≥ 13.4). 준비할 수 없는 경우에는 이 Phase를 "미확인"으로 문서에 남기고, 사용자에게는 `Device=cpu`로 사용할 수 있음을 안내한다 |
| 3-2 | 준비(U-5): torch 2.14.0 / torchaudio 2.11.0의 취득, `prepare` 합격, Sidon의 CUDA 버전 TorchScript 로드를 확인한다 |
| 3-3 | AT-CLG-01~03과 AT-CLA-07을 실행한다. Phase 1의 변경(`dsp`·배치·VRAM 부족 시 전환)이 그대로 동작하는 것을 확인한다 |

### Phase 4: 문서와 마무리

| # | 작업 |
|---|---|
| 4-1 | PRD에 FR-CLG·FR-CLA·NFR·AT를 추가하고, 개정 이력을 쓴다(§9) |
| 4-2 | 구현 자료(docs/IMPLEMENTATION.md)와 사용자용 자료(기술 자료·문제 해결·설정)를 갱신하고, users-guide의 en / ko / zh-CN에 같은 변경을 반영한다 |
| 4-3 | `node scripts/verify-localized-docs.mjs`와 `node ui/verify-localization.mjs`를 실행한다 |

### Phase 5(선택): NPU·DirectML

§5.6의 착수 조건을 충족한 경우에만 별도 계획으로 시작합니다.

### 작업 순서와 견적

| Phase | 전제 | 견적(1명) |
|---|---|---|
| 0 | 없음 | 2~3일 |
| 1 | 0 | 4~6일 |
| 2 | 1-1·1-2(`dsp.py`), Snapdragon X 실제 기기 | 4~5일 |
| 3 | 1, ARM64+NVIDIA 기자재 | 1~2일(기자재가 있으면) |
| 4 | 1·2(3은 결과만 반영) | 1~2일 |

Phase 1의 1-3 이후와 Phase 2의 2-1·2-3~2-5는 서로 관계가 없으므로 병행하여 진행할 수 있습니다.

---

## 7. 테스트와 검증

### 7.1 자동 테스트

| 종류 | 테스트 | 내용 |
|---|---|---|
| Python | `tests/test_dsp.py`(신규) | §5.1의 4개 함수를 torchaudio와 비교한다(torchaudio가 없으면 건너뜀). 같은 seed로 같은 난수가 나올 것 |
| Python | `tests/test_clarity.py` | 배치 1과 배치 B의 출력이 같음. VRAM 부족(`OutOfMemoryError`를 일으키는 모의 객체)에서 배치를 줄인 뒤 CPU로 전환할 것. `info["timing"]`이 있을 것 |
| Python | `tests/test_device.py` | torchaudio가 없는 환경에서의 `prepare` 결과 |
| C# | `AudioHealthTests`(`SelectSetupRuntime`) | ARM64에서 NVIDIA 없음 → `env-arm64-cpu`. `Arm64Native=off` → `env-x64-cpu`. ARM64+NVIDIA → `env-arm64-cu134`. x64는 현재와 같음 |
| C# | 위와 같음(`ValidatePreparedWorker`) | `AudioVersion`이 null인 환경에서 torchaudio를 대조하지 않을 것 |
| C# | 위와 같음(준비 재시도) | 1회차 준비가 실패했을 때 `Fallback`으로 다시 준비하고, 기록이 남을 것(Python과 취득 처리는 모의 객체로 함) |

실행할 명령:

```powershell
# Python(audio-repair 환경에서)
python -m pytest audio-repair/tests -q
# C#(관련 테스트만. 앱이 실행 중이어서 DLL이 잠겨 있는 경우에는 --artifacts-path를 리포지토리 안으로 지정한다)
dotnet test --project tests/VideoCreator.Tests --filter-class "*AudioHealthTests"
```


### 7.2 실제 기기 검증

| 기자재 | 수행할 것 |
|---|---|
| x64 + RTX 4060 Laptop(개발기) | Phase 0·1의 계측, AT-CLG-01~06 |
| Snapdragon X Elite / Plus(Windows 11 24H2 이후) | Phase 2의 계측, AT-CLA-01~06 |
| Windows ARM64 + NVIDIA | Phase 3, AT-CLA-07 |

### 7.3 제3자가 확인할 수 있는 것

- **기준 구현**: `dsp.py`의 정확성은 torchaudio 2.6.0(공식 구현)의 출력과 비교하여 판정합니다.
- **객관 지표**: SI-SDR·STOI·ESTOI는 공개된 정의와 구현(pystoi)으로 계산합니다. 등가성(E-1~E-3)은 입출력 WAV와 스크립트가 있으면 누구나 같은 결과를 얻을 수 있습니다.
- **출력의 동일성**: 출력의 SHA-256을 §10에 기록하여, 같은 환경에서의 결정성을 누구나 확인할 수 있도록 합니다.
- **배포물**: PyTorch의 wheel은 배포처의 SHA-256, 그 외는 잠금 파일의 해시로 대조합니다.
- **들어서 알 수 있는 차이**: E-1(SI-SDR 40 dB)을 충족하지 않는 환경이 나온 경우에는 ABX 테스트(같은 구간을 기준과 비교하여 구별할 수 있는지를 20회 시도)로 판단합니다.

---

## 8. 위험과 대책

| ID | 위험 | 영향 | 대책 |
|---|---|---|---|
| R-1 | `dsp.fbank`가 torchaudio와 완전히는 일치하지 않음(FFT 구현 차이 등) | 등가성 기준을 충족하지 못함 | 허용 오차(≤ 1e-4)로 판정한다. 충족하지 못하는 경우에는 차이가 나는 단을 특정하여 고친다. 최후의 수단으로 x64에서는 torchaudio를 계속 사용하고 ARM64에서만 `dsp`를 사용한다(E-1~E-3은 필수) |
| R-2 | MossFormer2가 배치 차원을 올바르게 처리하지 못함 | 배치 처리로 결과가 바뀜 | 1-4의 처음에 비교한다. 처리하지 못하는 경우에는 CUDA 스트림으로 창을 겹쳐서 처리하는 등 다른 방법으로 G1을 줄인다 |
| R-3 | ARM64 네이티브 PyTorch(CPU)가 호환 실행보다 느리거나 같은 정도 | 네이티브 환경을 만드는 이점이 작음 | Phase 2-6에서 양쪽을 측정하여 기본값을 결정한다(NFR-CLA-03). `dsp.py`는 x64에서도 사용하므로 낭비가 되지 않는다 |
| R-4 | clearvoice 0.1.2·`rotary-embedding-torch==0.8.3`가 새 PyTorch에서 동작하지 않음 | `env-arm64-cpu`·`env-arm64-cu134`에서 동작하지 않음 | Phase 2-6에서 버전을 좁힌다. 필요하면 MossFormer2_SE의 7개 파일(Apache-2.0)을 `vcrepair/third_party/`에 가져와 버전 고정을 직접 관리한다 |
| R-5 | 의존 패키지의 새 버전에서 win_arm64 버전이 없어짐 | 준비에 실패함 | 잠금 파일로 버전과 해시를 고정한다(FR-CLA-04). 실패 시에는 호환 실행으로 계속한다(FR-CLA-03) |
| R-6 | Sidon의 TorchScript를 ARM64 PyTorch에서 읽어 들일 수 없음 | 전화 대역 녹음에서 고음을 보완할 수 없음 | 대역 보완만 멈추고 경고를 낸다(클리어화 자체는 계속한다). Sidon 배포처에 ARM64에서의 동작을 확인한다 |
| R-7 | GPU 드라이버나 다른 앱 때문에 VRAM이 부족함 | 실패나 지연 | FR-CLG-03의 재시도와 CPU로의 전환 |
| R-8 | fp16에서 음질이 바뀜 | 품질 저하 | 기본값은 꺼짐. E-1~E-3을 충족하는 경우에만 사용할 수 있게 한다 |
| R-9 | 긴 녹음(3시간)에서 1채널 전체를 여러 개 메모리에 가짐(G6) | NFR-PERF-05(4 GB)를 초과함 | 이 계획의 대상 외. Phase 0에서 3시간 음성의 피크 메모리를 측정하고, 초과하는 경우에는 별도 계획(채널을 구간으로 나누어 처리)으로 한다 |
| R-10 | ARM64+NVIDIA 기자재를 준비할 수 없음 | Phase 3을 확인할 수 없음 | "미확인"으로 명기하고, `Device=cpu`로 사용할 수 있음을 안내한다 |

---

## 9. 문서 갱신

| 문서 | 변경할 것 |
|---|---|
| docs/PRD.md | §7에 FR-CLG-01~08·FR-CLA-01~08, §11에 NFR-CLG·NFR-CLA, §14에 AT-CLG·AT-CLA를 추가하고, 개정 이력을 쓴다 |
| docs/IMPLEMENTATION.md | 실행 환경 표(`env-arm64-cpu`·`Fallback`), `dsp.py`, 배치 처리, VRAM 부족 시 처리, 계측 구조와 결과 |
| users-guide/technical-reference.md | 준비 항목(ARM64 네이티브와 호환 실행), 클리어화에서 확인한 범위(GPU·ARM64의 속도) |
| users-guide/troubleshooting.md | 시간의 기준(GPU·ARM64). ARM64에서 준비에 실패했을 때의 설명 |
| 설정 자료 | `AudioRepair:Arm64Native`, (채택한 경우) `AudioRepair:ClarityPrecision` |
| users-guide/en·ko·zh-CN | 위의 사용자용 문서 3개에 같은 변경을 반영한다 |

---

## 10. 계측 기록(Phase 0~3에서 기입)

| 환경 | 기자재 | 조건 | RTF(잡음 제거) | RTF(전체) | VRAM 최대 | E-1(최소 SI-SDR) | E-2·E-3 | 출력의 SHA-256(2회) |
|---|---|---|---|---|---|---|---|---|
| env-x64-cpu | i7-13800H | 5가지 조건 / 60분 | | 1.5~1.9(기존 값) | — | 기준 | 기준 | |
| env-x64-cu124 | RTX 4060 Laptop | 위와 같음 | | | | | | |
| env-x64-cpu(호환 실행) | Snapdragon X | 위와 같음 | | | — | | | |
| env-arm64-cpu | Snapdragon X | 위와 같음 | | | — | | | |
| env-arm64-cu134 | ARM64+NVIDIA | 위와 같음 | | | | | | |

### Windows x64 CUDA 실측

RTX 4060 Laptop(8 GiB), Core i7-13800H, PyTorch / torchaudio 2.6.0+cu124,
FP32. 음성은 Windows의 일본어 합성 음성으로 로컬에서 작성했습니다. 음성·모델은 리포지토리에 포함하지 않습니다.
재현 절차는 [벤치마크](../../../audio-repair/bench/README.md)를 참조하십시오.

| 조건(모노) | 잡음 제거 RTF | 전체 RTF | PyTorch 예약 피크 | 판정 |
|---|---:|---:|---:|---|
| 환풍기+험 60초, 기존 CUDA, 2회차 | 0.0697 | 0.0903 | 258 MiB | 비교 기준 |
| 환풍기+험 60초, 최적화 CUDA, 2회차 | 0.0268 | 0.0353 | 1,084 MiB | 전체 약 2.56배 고속. CPU 기준에 대한 SI-SDR 127.28 dB. 배치 1 대 19는 130.56 dB |
| 환풍기+험 60분, 최적화 CUDA, 2회차 | 0.0376 | 0.0783 | 1,662 MiB | NFR-CLG-01·02의 목표 이내 |
| 환풍기+험 60초, CUDA 메모리 상한 10% | 0.0827(최초) | 0.1459(최초) | 818 MiB | 19 → 9로 축소하여 GPU에서 완료. CPU 기준에 대한 SI-SDR 127.47 dB, E-2·E-3 합격 |
| 전화 대역 60초, CUDA+Sidon, 2회차(Sidon 시작 전 캐시 해제를 추가하기 전) | 0.0340 | 0.4840 | 11,124 MiB | Sidon을 6개 구간에서 채택. NFR-CLG-03·05의 목표 밖 |
| 전화 대역 60초, CUDA+Sidon, 2회차(Sidon을 cuDNN의 결정적 설정 그대로 실행) | 0.0249 | 0.3901 | 11,202 MiB | NFR-CLG-03·05의 목표 밖 |
| 전화 대역 60초, CUDA+Sidon, 최초(현행 구현) | 0.0251 | 0.2029 | 4,782 MiB | 로드 4.4초 포함. NFR-CLG-03·04의 목표 이내 |
| 전화 대역 60초, CUDA+Sidon, 2회차(현행 구현) | 0.0251 | 0.1288 | 4,794 MiB | 구 구현의 약 3.0배 고속. NFR-CLG-03·05의 목표 이내 |

- 전화 대역이 느렸던 원인은 Sidon의 디코더였습니다. 잡음 제거를 위해 `cudnn.deterministic=True`를 전체에 설정하면,
  Sidon의 디코더가 약 9배 느려지고(60초당 1.9초 → 10.5초), 예약 메모리도 8 GiB를 넘어 공유 메모리로 넘쳤습니다.
  최적화한 CUDA 경로에서만, Sidon 실행 중에는 cuDNN을 기본 알고리즘 선택(`benchmark=False`, TF32 없음, FP32)으로 되돌립니다.
  아울러 TorchScript의 그래프 최적화를 멈췄습니다. 최적화가 활성화되어 있으면 2번째 호출부터 그래프가 바뀌어 출력도 바뀌며,
  구 구현에서는 같은 프로세스의 1회차와 2회차에서 출력의 SHA-256이 달랐습니다. 현행 구현에서는 1회차·2회차·다른 프로세스 모두 일치합니다.
  Sidon 단독 출력은 CPU 버전에 대해 SI-SDR 96.48 dB로, 구 구현(96.48 dB)과 같습니다. 구 구현의 출력에 대해서는 137.28 dB입니다.
- 모델은 먼저 Hugging Face의 로컬 캐시만으로 읽어 들이고, 캐시에 없는 파일만 네트워크에서 취득합니다.
  이전에는 모델마다 허브에 조회하고 있었습니다.

- 60초 평가 세트 5가지 조건과 60분 소재는 모두 CUDA의 2번 출력이 비트 단위로 일치했습니다.
  60분의 SHA-256은 `ec2f7139286a82efdbc1ae06c0911c7b5c5e024129c407dec360912247df981d`입니다.
  전화 대역의 SHA-256(아래에서 다시 작성한 평가 세트)은 3개의 프로세스에서 각각 1회차·2회차를 처리한 총 6회 모두에서
  `400542e833395d903fb8957572cf0ed7891bb7e28f0ed348d243995c556ef5bc`입니다.
- 모델을 취득한 상태에서의 최초 로드(`load`)는, Sidon을 포함하는 전화 대역에서 별도 프로세스 5회가 4.4~5.3초였습니다.
  모델이 캐시되지 않은 상태에서 복제한 직후에도 약 2.7초(`import` 제외)로, NFR-CLG-04의 목표 이내입니다.
  다만 변경 직후의 첫 1회만 93.1초가 걸렸습니다. 네트워크를 사용하지 않는 설정(`HF_HUB_OFFLINE=1`)이나
  파일 캐시가 없는 상태에서는 재현되지 않았으며, 원인은 특정하지 못했습니다. 이전 측정의 80.3초도 같은 현상이었을 가능성이 있습니다.
- 전화 대역의 예약 피크 4,794 MiB는 8 GiB GPU의 계측 시 여유 용량 7,109 MiB의 67%로, NFR-CLG-05의 8 GB 조건 범위 내입니다.
  Sidon의 할당 피크는 4,696 MiB이므로, 4 GB GPU에서는 Sidon 도중에 CPU로 전환될 전망입니다(미검증).
- GPU 배치는 최초 1개 창에서 메모리를 측정하여 결정합니다. CPU 처리 경로와 캐시의 버전 번호는 유지했습니다.
  음질·계산량이 다른 변경을 피하기 위해 AMP는 추가하지 않았습니다. ARM64 고유의 구현·검증은 아직 착수하지 않았습니다.

평가 세트는 Windows의 일본어 합성 음성으로 다시 작성했습니다(이전 평가 세트와는 다른 음성).

| 60초 평가 세트 | CPU 출력에 대한 SI-SDR(E-1, 40 dB 이상) | E-2·E-3 |
|---|---:|---|
| 환풍기+험 | 128.100 dB | 합격 |
| 다른 사람의 말소리 | 115.581 dB | 합격 |
| 잔향 | 132.793 dB | 합격 |
| 전화 대역 | 57.451 dB | 합격 |
| 클린 | 133.775 dB | 합격 |

- 전화 대역은 6개 구간 모두에서 Sidon의 고역을 사용하므로, CPU 버전과 CUDA 버전 Sidon의 차이가 남아 다른 조건보다 SI-SDR이 낮습니다.
  구 구현(cuDNN의 결정적 설정 그대로 Sidon을 실행)에서도 같은 평가 세트에서 57.451 dB였으므로, 이번 변경으로 인한 저하는 없습니다.
- 환풍기+험의 Sidon 없는 전체 RTF는 2회차 0.0363으로, 이전의 0.0353과 동등합니다.

- AT-CLG-04: 좌우 내용이 다른 10분 소재에서, 생성 시작 전에 CUDA·약 6분의 견적을 확인했습니다.
  클리어화는 약 200초에 완료되었으며, GPU 이름, 배치 32, 예약 피크 1,662 MiB, 단계별 시간을 결과와 로그에 기록했습니다.
  예약 피크는 PyTorch 할당자의 계측값이며, 전용 VRAM의 실제 사용량과는 구별합니다.
- AT-CLG-06: 같은 프로젝트를 `Device=cpu`로 재시작하면 견적은 캐시 재사용·0초였습니다.
  재생성은 후보 3건으로 완료되었고, 클리어화 워커의 재시작은 없었으며, 처리된 파일의 갱신 일시와 저장된 CUDA 리포트가 유지되었습니다.
