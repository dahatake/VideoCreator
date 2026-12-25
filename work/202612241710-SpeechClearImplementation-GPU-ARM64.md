# 音声のクリア化：GPU と Windows ARM64 の PRD と実装プラン

<!-- language-nav -->
[日本語](202612241710-SpeechClearImplementation-GPU-ARM64.md) | [English](../users-guide/en/work/202612241710-SpeechClearImplementation-GPU-ARM64.md) | [한국어](../users-guide/ko/work/202612241710-SpeechClearImplementation-GPU-ARM64.md) | [简体中文](../users-guide/zh-CN/work/202612241710-SpeechClearImplementation-GPU-ARM64.md)
<!-- /language-nav -->

| 項目 | 内容 |
|---|---|
| 版 | 0.2（2026-12-24、Windows x64 CUDA の実測を §10 に追加） |
| 対象機能 | 編集設定「音声のクリア化」（`speech_clarity`。`SpeechClarity.Version` = 1） |
| 関係するコード | [clarity.py](../audio-repair/vcrepair/clarity.py)、[sidon.py](../audio-repair/vcrepair/sidon.py)、[__main__.py](../audio-repair/vcrepair/__main__.py)、[AudioRepair.cs](../src/VideoCreator.Core/Audio/AudioRepair.cs)、[PipelineRunner.cs](../src/VideoCreator.Core/Pipeline/PipelineRunner.cs) |
| 関係する要件 | PRD NFR-MNT-01（Windows 11 x64/arm64）、NFR-PERF-01・05、NFR-REL-02・04 |
| 構成 | §1 現状と確認済みの事実 → §2 測定の定義 → §3 PRD-A（GPU）→ §4 PRD-B（ARM64）→ §5 設計 → §6 実装プラン → §7 テスト・検証 → §8 リスク → §9 文書の更新 |

---

## 0. 結論

1. **GPU**：今の実装でも CUDA で動きますが、窓（4 秒）を 1 つずつ処理し、特徴量・STFT を CPU で作ってから GPU に送っています。まず計測の仕組みを作って現状の速さを測ります。そのうえで、特徴量の GPU 化と窓のバッチ処理を、**CPU と同じ結果になること（§2.3 の等価性）を守ったまま**入れます。fp16 は品質の差を測ってから決め、既定ではオフにします。
2. **ARM64**：NVIDIA GPU のない ARM64 機（Snapdragon X など）では、今は x64 の Python と PyTorch を互換実行しています。PyTorch には Windows ARM64 ネイティブの CPU 版（2.7.0〜2.16.0）がありますが、**torchaudio には Windows ARM64 版がありません**（PyPI と download.pytorch.org の両方で確認）。torchaudio を使っているのは自分たちのコードの 4 か所だけなので、**同じ計算を PyTorch だけで書いた `vcrepair/dsp.py` に置き換え**、ネイティブの `env-arm64-cpu` を追加します。互換実行は、ネイティブ版の準備に失敗したときの予備として残します。
3. ARM64 と NVIDIA の組み合わせ（`env-arm64-cu134`）は、選択の処理はできていますが実機で動かしていません。対応する機材を用意して受け入れテストを通します。
4. NPU（QNN）と DirectML は、上の 1〜3 が終わってから判断する任意の段階（Phase 5）とします。マスクを推定する部分だけを ONNX に書き出す必要があり、量子化で品質が下がるおそれがあるためです。

---

## 1. 現状と確認済みの事実

### 1.1 実行環境の選び方（`PythonAudioRepairer.SelectSetupRuntime`）

| PC | 環境名 | Python | PyTorch / torchaudio | 取得元 | 実機での確認 |
|---|---|---|---|---|---|
| Windows x64、CUDA なし | `env-x64-cpu` | x86_64 | 2.6.0 / 2.6.0（cpu） | download.pytorch.org | 済み（i7-13800H） |
| Windows x64、NVIDIA（CC 5〜9、ドライバー ≥ 12.4） | `env-x64-cu124` | x86_64 | 2.6.0 / 2.6.0（cu124） | download.pytorch.org | **未確認**（RTX 4060 Laptop、CC 8.9 で確認できる） |
| Windows x64、NVIDIA（CC 5〜9、ドライバー ≥ 11.8） | `env-x64-cu118` | x86_64 | 2.6.0 / 2.6.0（cu118） | download.pytorch.org | 未確認 |
| Windows x64、NVIDIA（CC 10/12、ドライバー ≥ 12.8） | `env-x64-cu128` | x86_64 | 2.7.1 / 2.7.1（cu128） | download.pytorch.org | 未確認 |
| Windows ARM64、NVIDIA（CC 8.9 以上 / 10.3 以上 / 12.x、ドライバー ≥ 13.4） | `env-arm64-cu134` | aarch64 | 2.14.0 / 2.11.0（cu134） | pypi.nvidia.com/nvtorch_oot | **未確認** |
| Windows ARM64、CUDA なし | `env-x64-cpu`（互換実行） | **x86_64** | 2.6.0 / 2.6.0（cpu） | download.pytorch.org | **未確認** |

- 環境は uv で作ります（Python 3.12）。PyTorch の wheel は配布元が公開している SHA-256 と照合します。ARM64 用の soxr は同梱の wheel を使います（`audio-repair/wheels/soxr-1.1.0-cp312-abi3-win_arm64.whl`）。
- 準備が終わると `ready-v{EnvVersion}.{SetupRevision}-{環境名}-{torch}.json` を書きます。今は `EnvVersion` = 1、`SetupRevision` = 3 です。
- `prepare` は、PyTorch と torchaudio の版・タグ、`device`、CUDA が使えるかを返します。`ValidatePreparedWorker` は、それが選んだ環境と一致するかを照合します。

### 1.2 配布元で確認した事実（2026-12-24 時点）

| 項目 | 結果 | 確認方法 |
|---|---|---|
| PyTorch の Windows ARM64 CPU 版 | cp312 の win_arm64 が 2.7.0〜2.16.0（2.11 を除く）にある | `https://download.pytorch.org/whl/cpu/torch/` の一覧 |
| PyTorch の Windows ARM64 版（PyPI） | なし（2.16.0 は win_amd64 のみ） | PyPI JSON API |
| torchaudio の Windows ARM64 版 | **PyPI にも download.pytorch.org にもない** | 同上 |
| numpy 2.5.5・scipy 1.18.1・soundfile 0.14.0 | win_arm64 版あり（cp312） | PyPI JSON API |
| tokenizers・safetensors・hf-xet・pyyaml・regex・charset-normalizer・sentencepiece・psutil | win_arm64 版あり | 同上 |
| transformers・huggingface_hub・einops・rotary-embedding-torch・torchinfo・yamlargparse・pystoi・protobuf | 純 Python（`none-any`） | 同上 |
| soxr | win_arm64 版なし（同梱の自前ビルドで対応済み） | 同上 |
| onnxruntime 1.32.0・onnxruntime-qnn 2.9.0 | win_arm64 版あり（cp312） | 同上 |
| onnxruntime-directml 1.24.4 | win_arm64 版なし | 同上 |
| torchaudio の今後 | 2.9 からメンテナンスのみ。`compliance.kaldi`・`functional` の大部分は残る。I/O は TorchCodec へ移る | [pytorch/audio#3902](https://github.com/pytorch/audio/issues/3902) |
| clearvoice 0.1.2 が読み込むもの | `clearvoice/__init__.py` → `network_wrapper.py`（argparse・json・yamlargparse・torch.nn）→ `models/mossformer2_se/*`（torch・einops・rotary_embedding_torch）。この経路は **torchaudio を読み込まない**（torchaudio を使うのは `utils/decode*.py`・`dataloader` で、今の実装では読み込まない） | wheel を展開して import 文を確認 |

**自分たちのコードで torchaudio を使っている所**（全部で 4 か所）

| 場所 | 関数 | 用途 |
|---|---|---|
| `clarity.py` `Denoiser._segment` | `compliance.kaldi.fbank` | MossFormer2 の入力（60 次元のメル）。dither = 1.0 |
| 同上 | `functional.compute_deltas` ×2 | Δ・ΔΔ |
| `sidon.py` `Sidon.to_16k` | `functional.highpass_biquad`（50 Hz）、`functional.resample`（→16 kHz） | Sidon の前処理 |
| `__main__.py` `prepare` | `functional.resample` | 準備の確認 |

### 1.3 GPU で遅くなりそうな所（コードから分かること）

| # | 場所 | 内容 | 影響 |
|---|---|---|---|
| G1 | `Denoiser.enhance` | 4 秒の窓（3 秒ずつずらす）を 1 つずつ処理している（バッチ 1） | 60 分の音声で約 1,200 回モデルを呼ぶ。GPU の並列性を使い切れない |
| G2 | `Denoiser._segment` | fbank・Δ・STFT・iSTFT を CPU で計算し、特徴量を GPU に送ってマスクを CPU に戻している | 1 窓ごとに CPU で計算し、GPU と 2 回やりとりする |
| G3 | 同上 | `torch.manual_seed(seed)` で CPU の乱数を固定して dither を作っている | 特徴量を GPU で作ると乱数が変わり、CPU と結果がずれる（§5.1 で対処） |
| G4 | `Sidon.restore` | 96 秒ごとに処理する。帯域が 7 kHz 未満のときだけ使う | 電話帯域の録音では処理時間の大部分を占めるおそれがある |
| G5 | `finish`・`extend_band`・`stoi` | numpy・scipy で CPU 処理（FIR は 4,095 タップ、STOI は 10 秒ごと） | 処理時間の割合は Phase 0 で測る。GPU 化の対象にするかはその結果で決める |
| G6 | `clarify_channel` | 1 チャンネル全体を float32 で何本も持っている（x・d・y・低域・高域） | 3 時間の音声では 1 本 2 GB を超え、NFR-PERF-05（4 GB）を超える。GPU・ARM64 とは別の課題（§8 R-9） |

### 1.4 まだ分かっていないこと

- U-1：RTX 4060 Laptop（8 GB）での段階ごとの速さ（RTF）と VRAM の最大使用量
- U-2：CPU と CUDA で出力がどれだけ違うか（§2.3 の基準を満たすか）
- U-3：Snapdragon X で x64 互換実行したときの速さ。互換実行で x64 の PyTorch（MKL・oneDNN）が AVX/AVX2 の経路で動くか
- U-4：ネイティブ ARM64 の PyTorch（CPU）の速さと、x64 と同じ結果になるか
- U-5：`env-arm64-cu134`（torch 2.14 / torchaudio 2.11）で、MossFormer2・Sidon の TorchScript・`compute_deltas` などが動くか
- U-6：Sidon の TorchScript（`feature_extractor_cpu.pt`・`decoder_cpu.pt`）が ARM64 の PyTorch で読み込めるか

---

## 2. 用語と測定の定義

### 2.1 速さ

- **RTF**（実時間比）＝ 処理時間 ÷ 音声の長さ。1 チャンネルあたりで測ります。2 チャンネルの内容が違う場合は、2 チャンネル分の時間を合計してから音声の長さで割った値（ステレオ RTF）も記録します。
- **初回**：モデルの読み込みを含む時間。**2 回目以降**：同じプロセスで同じ処理を続けたときの時間。目標は 2 回目以降の値で判定し、初回の時間は別に上限を決めます。
- 段階：`load`（モデルの読み込み）、`features`（fbank・Δ・STFT）、`model`（MossFormer2）、`istft_ola`（iSTFT・重ね合わせ）、`sidon`、`extend`（帯域を補う判定）、`finish`（HPF・EQ・ディエッサー）、`io`（入出力）
- GPU の時間は `torch.cuda.synchronize()` を挟んで測ります。VRAM は `torch.cuda.max_memory_allocated()` と `max_memory_reserved()` を記録します。

### 2.2 品質（合成評価セット）

- きれいな音声に雑音などを加えて作った 5 条件（換気扇＋ハム 5 dB、話し声の雑踏 5 dB、残響 RT60 0.6 秒＋雑音 15 dB、電話帯域＋雑音 20 dB、雑音なし）で、SI-SDR、STOI、ESTOI、4〜12 kHz の対数スペクトル距離（LSD）を測ります。
- 基準値は、今の CPU 版（`env-x64-cpu`）の結果です（例：換気扇＋ハムで SI-SDR 15.4 dB・ESTOI 0.93、電話帯域で LSD 6.9 dB）。

### 2.3 等価性（どの環境でも同じ結果になること）

環境やデバイスが違っても、同じ入力からは**同じとみなせる出力**が出ることを、次の 3 つで判定します。

| 判定 | 基準 | 理由 |
|---|---|---|
| E-1 波形 | 基準（`env-x64-cpu`）の出力に対する SI-SDR が **40 dB 以上**（チャンネルごと） | 差が −40 dB 以下なら聞いて分からない。浮動小数点の計算順序の違いは許す |
| E-2 指標 | §2.2 の各指標と基準の差が SI-SDR ±0.1 dB、STOI・ESTOI ±0.005、LSD ±0.3 dB 以内 | 品質が変わっていないことを確認する |
| E-3 判定 | 帯域を補うかどうか（`applied`・`blocks_used`）、`presence_db`（±0.05 dB）、`deessed_ms`（±5%）が基準と同じ | しきい値の近くで判定が反転していないことを確認する |

- 同じ環境で 2 回処理した出力は、**ビット単位で同じ**であることを求めます（決定性）。CUDA では `torch.backends.cudnn.deterministic = True`・`benchmark = False` にし、それでも同じにならない場合は差を E-1 の範囲で記録して、受け入れるかどうかを決めます。
- クリア化の結果は `audio-clarity-v1` などのフォルダーに保存して再利用し、デバイスはキャッシュのキーに含めません。E-1〜E-3 を満たす限り、CPU で作った結果を GPU の PC で再利用しても問題ありません。満たさない変更をする場合は `SpeechClarity.Version` を上げます。

---

## 3. PRD-A：GPU（NVIDIA CUDA）で速くする

### 3.1 目的

60 分・2 人（左右のチャンネルの内容が違う）の録音でクリア化をオンにすると、CPU では約 3〜4 時間かかります（RTF 1.5〜1.9 × 2 チャンネル）。NVIDIA GPU のある PC では、**音質を CPU 版と同じに保ったまま**、この時間を生成全体の目標（NFR-PERF-01：p50 15 分）に近づけます。

### 3.2 対象と対象外

- 対象：Windows x64 の NVIDIA GPU（`env-x64-cu118`・`cu124`・`cu128`）。基準機は RTX 4060 Laptop（8 GB、CC 8.9）。最低条件は VRAM 4 GB です。
- 対象外：AMD・Intel の GPU（DirectML・ROCm）、macOS の MPS、Linux の CUDA。これらは Phase 5 または別の計画で扱います。最終書き出しの NVENC も対象外です（NFR-REL-04 の決定性を優先するため）。

### 3.3 ユーザーストーリー

- US-G1：GPU のある PC で、クリア化をオンにしても生成の待ち時間が大きく延びない。
- US-G2：GPU が他の処理で使われていたり、VRAM が足りなかったりしても、クリア化が失敗せずに終わる（遅くなってもよい）。
- US-G3：生成を始める前に、クリア化にかかるおおよその時間と、GPU と CPU のどちらで処理するかが分かる。

### 3.4 機能要件

| ID | 要件 | 優先度 |
|---|---|---|
| FR-CLG-01 | 特徴量（fbank・Δ・ΔΔ）、STFT、マスクの適用、iSTFT を、モデルと同じデバイスで計算する。dither の乱数は CPU で今と同じ順序で作ってから送り、CPU 版と等価な結果にする（§5.1） | M |
| FR-CLG-02 | 窓をまとめて（バッチで）モデルに渡す。バッチの大きさは、VRAM の空き容量と、Phase 0 で測った「1 窓あたりの VRAM」から決める（上限 32、下限 1） | M |
| FR-CLG-03 | VRAM が足りずに失敗した場合（`torch.cuda.OutOfMemoryError`）は、`empty_cache()` のあとバッチを半分にして同じ窓からやり直す。1 でも失敗したら、その音声を CPU で最初から処理し、警告に理由を出す | M |
| FR-CLG-04 | Sidon（帯域の補完）も同じ GPU で動かす。VRAM が足りなければ FR-CLG-03 と同じく CPU に切り替える | M |
| FR-CLG-05 | 半精度（fp16 / bf16 の autocast）は**既定ではオフ**にする。Phase 1 の評価で E-1〜E-3 を満たした場合だけ、`AudioRepair:ClarityPrecision`（`fp32` / `auto`）の `auto` で使えるようにする | S |
| FR-CLG-06 | 処理したデバイス、GPU の名前、バッチの大きさ、VRAM の最大使用量、段階ごとの時間を、クリア化の結果（`SpeechClarityReport`）とログに残す。CPU に切り替えた場合は、その理由も残す | M |
| FR-CLG-07 | クリア化をオンにしたプロジェクトで生成を始める前に、目安の時間とデバイス（例：「GPU で約 6 分」「CPU で約 2 時間」）を示す。目安は、素材の長さ、処理するチャンネル数、その PC で前回測った RTF から計算する。まだ測っていない PC では、同じ種類のデバイスの標準値を使う | S |
| FR-CLG-08 | クリア化を GPU で処理している間は、同じ GPU を使うほかの処理（DirectML の顔検出など）と同時に動かさない。今の順序（生成の最初にクリア化を終えてから解析する）を保ち、テストで確認する | M |

### 3.5 非機能要件

| ID | 項目 | 目標 | 測り方 |
|---|---|---|---|
| NFR-CLG-01 | 雑音を取り除く段（`features`〜`istft_ola`）の RTF（2 回目以降、RTX 4060 Laptop） | **0.05 以下**（60 分の音声 1 チャンネルで 3 分以下） | `bench_clarity.py`、60 分の合成音声 |
| NFR-CLG-02 | クリア化全体の RTF（Sidon なし） | **0.10 以下** | 同上 |
| NFR-CLG-03 | クリア化全体の RTF（電話帯域で Sidon を使う場合） | **0.30 以下** | 電話帯域の条件 |
| NFR-CLG-04 | 初回のモデル読み込み | 30 秒以下（SSD、モデルを取得済み） | `load` の時間 |
| NFR-CLG-05 | VRAM の最大使用量 | 4 GB の GPU で動く。8 GB では空き容量の 70% 以下 | `max_memory_reserved` |
| NFR-CLG-06 | 品質 | §2.3 の E-1〜E-3 を満たす（CPU 版と等価） | `equivalence.py` |
| NFR-CLG-07 | 決定性 | 同じ環境で 2 回処理した出力がビット単位で同じ（できない場合は E-1 の範囲で記録） | 同上 |
| NFR-CLG-08 | CPU 版の速さ | 今より遅くならない（RTF の悪化 5% 以内）。CPU でもバッチ化で速くなるならそれを使う | `bench_clarity.py --device cpu` |

> 目標の数値は仮の値です。Phase 0 で現状を測った後に見直し、この文書の版を上げて確定します。現状で NFR-CLG-01 を満たしていれば、Phase 1 は FR-CLG-03・06・07 だけにします。

### 3.6 受け入れテスト

| ID | Given | When | Then |
|---|---|---|---|
| AT-CLG-01 | RTX 4060 Laptop、`env-x64-cu124`、評価セット 5 条件（各 60 秒）と 60 分の合成音声 | `bench_clarity.py` を CPU と CUDA で実行する | NFR-CLG-01〜05 を満たし、5 条件すべてで E-1〜E-3 を満たす |
| AT-CLG-02 | 同上 | CUDA で 2 回実行する | 出力の SHA-256 が一致する（NFR-CLG-07） |
| AT-CLG-03 | VRAM を人為的に制限する（`torch.cuda.set_per_process_memory_fraction(0.1)`） | クリア化を実行する | バッチを小さくして完了するか、CPU に切り替えて完了する。結果に切り替えの理由が残り、出力は E-1〜E-3 を満たす |
| AT-CLG-04 | アプリで、2 チャンネル 10 分の素材でクリア化をオンにして生成する | 生成を始める | 開始前に目安の時間とデバイスが表示される。ログと `SpeechClarityReport` に、GPU の名前・バッチの大きさ・VRAM・段階ごとの時間が残る |
| AT-CLG-05 | `Device=cpu` を指定した PC | 同じ素材で生成する | CPU で処理し、結果は AT-CLG-01 の CPU の結果と同じ |
| AT-CLG-06 | GPU で作ったクリア化の結果がキャッシュにある | `Device=cpu` にして同じ素材で生成する | キャッシュを再利用し、クリア化をやり直さない |

---

## 4. PRD-B：Windows ARM64 で動かす

### 4.1 目的

PRD は Windows 11 arm64 を対応 OS にしていますが（NFR-MNT-01）、クリア化は ARM64 で動かしたことがなく、NVIDIA GPU のない ARM64 機では x64 の PyTorch を互換実行します。ARM64 機でも**x64 と同じ音質で、実用的な時間で**クリア化が終わるようにし、それを実機で確認します。

### 4.2 対象と対象外

- 対象 1：Snapdragon X シリーズ（X Elite / X Plus。Windows 11 24H2 以降）の CPU。
- 対象 2：Windows ARM64 と NVIDIA GPU（`env-arm64-cu134` の条件を満たすもの）。
- 対象外（Phase 5 で判断）：Snapdragon の NPU（QNN）と GPU（Adreno、DirectML）。macOS（arm64）と Linux（aarch64）。

### 4.3 ユーザーストーリー

- US-A1：Snapdragon の PC で、クリア化をオンにして生成すると、x64 の PC と同じ音質の結果になる。
- US-A2：ARM64 用の部品を取得できない、または準備に失敗しても、互換実行で処理を続けられる。
- US-A3：すでに互換実行用の環境（約 3 GB）を取得済みの PC でも、手間なくネイティブの環境に移れる。不要になった環境の容量は、確認したうえで消せる。

### 4.4 機能要件

| ID | 要件 | 優先度 |
|---|---|---|
| FR-CLA-01 | torchaudio を使っている 4 か所を、PyTorch だけで書いた `vcrepair/dsp.py`（kaldi 互換の fbank、`compute_deltas`、`highpass_biquad`、`resample`）に置き換える。**すべての環境で同じ実装を使う**。torchaudio 2.6.0 の出力と比べて、許容差（§5.1）の範囲で一致することをテストで確認する | M |
| FR-CLA-02 | NVIDIA GPU のない Windows ARM64 では、ネイティブの `env-arm64-cpu`（Python は `cpython-3.12-windows-aarch64-none`、torch は `+cpu` の win_arm64 版、torchaudio は入れない）を選ぶ。表示は「CPU 用（ARM64）」にする | M |
| FR-CLA-03 | `env-arm64-cpu` の準備に失敗した場合（取得の失敗、wheel が見つからない、`prepare` の確認に不合格）は、理由をログと進捗に出し、今の `env-x64-cpu`（互換実行）で準備し直す。設定 `AudioRepair:Arm64Native`（`auto` / `off`。既定は `auto`）が `off` なら、最初から互換実行にする | M |
| FR-CLA-04 | 依存パッケージは、ARM64 の環境に限り**版を固定したロックファイル**（`audio-repair/requirements-win-arm64.lock`。各 wheel の SHA-256 付き）から入れる。ロックファイルは x64 の PC で `uv pip compile --python-platform aarch64-pc-windows-msvc --only-binary :all: --generate-hashes` で作る。soxr は同梱の wheel を使う | M |
| FR-CLA-05 | `prepare` は torchaudio がない環境では torchaudio を確認しない。代わりに `dsp.resample` と `dsp.fbank` の確認（既知の入力に対する出力の要約値）を行う。`ValidatePreparedWorker` は `AudioVersion` が null の環境では torchaudio の版を照合しない（今の分岐を使う） | M |
| FR-CLA-06 | `env-arm64-cu134`（ARM64＋NVIDIA）を実機で確認する。MossFormer2、Sidon の CUDA 版 TorchScript、`dsp.py` が動き、PRD-A の受け入れテスト（AT-CLG-01〜03）を満たすこと | M |
| FR-CLA-07 | 使っていない環境のフォルダー（例：ネイティブに移った後の `env-x64-cpu`）を、設定画面の音声修復の欄に容量とともに表示し、確認したうえで消せるようにする。自動では消さない | C |
| FR-CLA-08 | FR-CLG-06・07（デバイスと時間の記録・表示）を ARM64 でも行う。互換実行の場合は「互換実行」であることも示す | M |

### 4.5 非機能要件

| ID | 項目 | 目標 | 測り方 |
|---|---|---|---|
| NFR-CLA-01 | 品質 | ネイティブ ARM64・互換実行のどちらでも、x64 の基準と §2.3 の E-1〜E-3 を満たす | `equivalence.py` |
| NFR-CLA-02 | 速さ（Snapdragon X Elite、ネイティブ CPU、Sidon なし、2 回目以降） | クリア化全体の RTF **2.0 以下**（x64 の i7-13800H と同じ程度） | `bench_clarity.py` |
| NFR-CLA-03 | ネイティブと互換実行の比較 | ネイティブの RTF が互換実行の **0.7 倍以下**（30% 以上速い）。満たさない場合は、既定をどちらにするかを測った結果で決め、この文書に記録する | 同上 |
| NFR-CLA-04 | 決定性 | 同じ環境で 2 回処理した出力がビット単位で同じ | 同上 |
| NFR-CLA-05 | 取得する容量 | `env-arm64-cpu` は合計 1.5 GB 以下（CPU 版の PyTorch は CUDA 版より小さい） | 環境のフォルダーの大きさ |
| NFR-CLA-06 | 供給元の安全性 | すべての wheel を SHA-256 で照合する（PyTorch は配布元の公開値、ほかはロックファイル、soxr は同梱の固定値） | テストと準備のログ |
| NFR-CLA-07 | 既存の修復機能 | 同じ環境を使う音声修復（欠落の補完・Sidon の修復）も、ARM64 で x64 と同じ結果になる（既存の修復の評価で E-1 を満たす） | 修復の評価 |

### 4.6 受け入れテスト

| ID | Given | When | Then |
|---|---|---|---|
| AT-CLA-01 | x64 の PC、torchaudio 2.6.0 | `test_dsp.py` を実行する | `dsp.fbank`・`compute_deltas`・`highpass_biquad`・`resample` が torchaudio と許容差内で一致する |
| AT-CLA-02 | Snapdragon X、NVIDIA なし、音声修復の環境がない | アプリでクリア化をオンにして生成する | `env-arm64-cpu` を準備する（進捗に「CPU 用（ARM64）」と出る）。クリア化が終わり、評価セットで E-1〜E-3・NFR-CLA-02 を満たす |
| AT-CLA-03 | 同上、`env-x64-cpu` を準備済み（`ready-v1.3-env-x64-cpu-2.6.0.json` がある） | アプリを新しい版に更新して生成する | `env-arm64-cpu` を新しく準備して使う。`env-x64-cpu` は消さず、設定画面に「使っていない環境」として表示される |
| AT-CLA-04 | 同上、ARM64 の wheel を取得できない（取得元を遮断する） | 生成する | 理由を表示して互換実行で準備し直し、クリア化が終わる。出力は E-1〜E-3 を満たす |
| AT-CLA-05 | `AudioRepair:Arm64Native=off` | 生成する | 最初から互換実行の環境を使う |
| AT-CLA-06 | Snapdragon X | 互換実行とネイティブの両方で `bench_clarity.py` を実行する | 両方の RTF と段階ごとの時間を記録し、NFR-CLA-03 を判定する |
| AT-CLA-07 | ARM64＋NVIDIA（条件を満たす機材） | AT-CLG-01〜03 を実行する | すべて合格する |

---

## 5. 設計

### 5.1 `vcrepair/dsp.py`：torchaudio を使わずに同じ計算をする

torchaudio（BSD-2-Clause）の該当部分を PyTorch だけで書き直します。移植したファイルの先頭に、元の著作権表示とライセンス文を残します。

| 関数 | 元にする実装 | 守ること | 許容差（torchaudio 2.6.0 との比較） |
|---|---|---|---|
| `fbank(x, generator, device)` | `torchaudio.compliance.kaldi.fbank` | フレームの切り出し（`snip_edges=True`）→ dither（`randn` をフレーム×窓長の形で作る）→ 直流の除去 → プリエンファシス 0.97 → ハミング窓 → 2,048 点の FFT（2 のべき乗に切り上げ）→ パワー → kaldi のメル（低域 20 Hz、高域はナイキスト）→ `log(max(eps, ·))` | dither = 0 で最大絶対誤差 ≤ 1e-4。dither = 1 でも同じ乱数を使えば ≤ 1e-4 |
| `deltas(x)` | `functional.compute_deltas`（`win_length=5`、`mode="replicate"`） | 係数は (−2…2)/10 | ≤ 1e-6 |
| `highpass_biquad(x, sr, f)` | `functional.highpass_biquad`（Q = 0.707） | 係数の式と、`lfilter` を出力 [−1, 1] に制限する動作を同じにする | ≤ 1e-5 |
| `resample(x, 48000, 16000)` | `functional.resample`（`sinc_interp_hann`、`lowpass_filter_width=6`、`rolloff=0.99`） | 窓の作り方と、端の扱い（パディング）を同じにする | ≤ 1e-6 |

**dither の乱数**：今は `torch.manual_seed(seed)` の直後に kaldi の fbank が CPU で `torch.randn(496, 1920)`（フレーム数 × 窓長）を作っています。`dsp.fbank` は `torch.Generator("cpu").manual_seed(seed)` で**同じ形・同じ順序の乱数を CPU で作ってから**、計算するデバイスに送ります。これで CPU・CUDA・ARM64 のどれでも同じ乱数になり（G3）、グローバルな乱数の状態も変えずに済みます。1 窓あたり 496 フレーム × 1,920 の float32（約 3.8 MB）を作ることになるので、送る時間も Phase 0 で測ります。

### 5.2 窓のバッチ処理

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

- MossFormer2 の `TestNet` が 1 より大きいバッチで正しく動くか（パディングやバッチの次元の扱い）を、最初にバッチ 1 とバッチ B の出力を比べて確かめます（E-1 で 60 dB 以上を目安にします）。
- 最後の窓だけは開始位置が `n − WINDOW` になりますが、長さは同じなので同じバッチに入れられます。`n ≤ WINDOW` の場合は今の処理のままにします。
- バッチの大きさ B は `min(32, floor(空き VRAM × 0.6 ÷ 1 窓あたりの VRAM))` とします。1 窓あたりの VRAM は Phase 0 で測り、定数にします。
- CPU でも B を 1 より大きくすると速くなるかを測り、速くなるなら CPU でも使います（NFR-CLG-08）。

### 5.3 半精度（AMP）

- `torch.autocast("cuda", dtype=torch.float16)` をモデルの呼び出し部分だけにかけ、特徴量・STFT・マスクの適用は fp32 のままにします。
- 評価セットで E-1〜E-3 を満たし、速さの改善が 1.3 倍以上の場合だけ `auto` の選択肢として残します（FR-CLG-05）。満たさない場合は機能を入れません。

### 5.4 実行環境の選択（変更後）

| PC | 変更前 | 変更後 |
|---|---|---|
| Windows ARM64、NVIDIA なし | `env-x64-cpu`（互換実行） | **`env-arm64-cpu`**（torch `+cpu` win_arm64、torchaudio なし）。失敗した場合と `Arm64Native=off` の場合は `env-x64-cpu` |
| それ以外 | 変更なし | 変更なし（torchaudio は入れたままにするが、コードでは使わない） |

- `SetupRuntime` に「失敗したときに使う環境」（`Fallback`）を加えます。`EnsureReadyAsync` は、準備に失敗すると一度だけ `Fallback` で準備し直し、その結果を `fallback-{環境名}.json` に記録します。次回からは、ネイティブの環境の準備をやり直すまで（アプリの更新時、または利用者が設定画面で操作したとき）`Fallback` を使います。
- `env-arm64-cpu` の PyTorch の版は、download.pytorch.org の `cpu` で win_arm64 の cp312 版がある版から選び、Phase 2 で決めます。候補は 2.9.1 と最新の 2.16.0 です。clearvoice 0.1.2・`rotary-embedding-torch==0.8.3`・Sidon の TorchScript が動き、評価で E-1〜E-3 を満たす版のうち、最も新しいものを選びます。
- 取得元は `https://download.pytorch.org/whl/cpu/`（SHA-256 付き）です。`FetchTorchWheelAsync` は今 `WheelPlatform == "win_arm64"` で nvtorch_oot を選んでいるので、取得元を `SetupRuntime` に持たせるよう変えます。
- `SetupRevision` は 3 のまま、`EnvVersion` も 1 のままにします。新しい環境名を追加するだけなので、ready ファイル名が違い、既存の環境には影響しません。今の x64 の環境から torchaudio を外すことはしません（3 GB の取り直しを避けるため）。

### 5.5 クリア化の結果に残す情報

`SpeechClarityReport` と `clarity` の結果の JSON に、次を加えます（今の `Device`・`Seconds` は残します）。

```json
{"runtime": {"env": "env-arm64-cpu", "torch": "2.9.1+cpu", "arch": "arm64", "emulated": false,
             "gpu": null, "batch": 8, "precision": "fp32", "fallback": null},
 "timing": {"load": 4.1, "features": 12.0, "model": 140.2, "istft_ola": 6.3, "sidon": 0, "extend": 0, "finish": 9.8},
 "vram_peak_mb": null, "rtf": 0.94}
```

- 目安の時間（FR-CLG-07）は、`{データフォルダー}/audio-repair/rtf.json` に「環境名・デバイス・Sidon の有無ごとの直近 5 回の RTF の中央値」を保存して計算します。保存のない PC では、§6 の Phase 0・2 で測った値を標準値として使います。

### 5.6 Phase 5（任意）：NPU・DirectML

- 対象は MossFormer2 のマスクを推定する部分だけです（入力は 180 次元の特徴量、出力はマスク）。STFT・特徴量・重ね合わせは今の Python のまま使います。
- 手順：`torch.onnx.export`（opset 17、バッチの次元は固定）→ onnxruntime の CPU で E-1〜E-3 を満たすか確認 → QNN の HTP（NPU）は QDQ 量子化（uint16 の活性化・uint8 の重み）をしてから E-1〜E-3 と速さを確認 → QNN の GPU（fp16）でも確認。
- 期限を決めずに始めないよう、着手の条件を次のように決めます：Phase 2 の結果、ネイティブ CPU の RTF が 1.0 を超え、かつ Snapdragon の利用者から速さの要望がある場合。DirectML は onnxruntime-directml に win_arm64 版がないため、x64 の AMD・Intel の GPU 向けとして別に判断します。

---

## 6. 実装プラン

各 Phase の終わりに、その Phase の受け入れテストに合格したことを確認してから次に進みます。

### Phase 0：計測の仕組みと現状の把握（x64 の開発機、RTX 4060 Laptop）

| # | 作業 | 成果物 |
|---|---|---|
| 0-1 | 評価セットを作るスクリプトを追加する。きれいな音声と雑音は、リポジトリに入れずに SHA-256 付きの一覧（`audio-repair/bench/manifest.json`）で指定する。日本語の音声と雑音のコーパスは、商用利用できるライセンスのものを選ぶ（候補：JVS、DEMAND、MUSAN。採用する前にライセンスを確認する）。60 分の音声は、評価用の音声をつないで作る | `audio-repair/bench/make_set.py`、`manifest.json` |
| 0-2 | ベンチマーク：段階ごとの時間（§2.1）、RTF、VRAM の最大値、初回と 2 回目以降の時間を JSON で出す。`--device`、`--batch`、`--precision`、`--cases`、`--repeat` を指定できるようにする | `audio-repair/bench/bench_clarity.py` |
| 0-3 | 等価性の判定：2 つの出力フォルダーを比べて E-1〜E-3 を判定し、表を出す | `audio-repair/bench/equivalence.py` |
| 0-4 | `clarity.py` に段階ごとの時間を測る仕組みを入れる（`time.perf_counter`、CUDA では同期を挟む）。結果は `info["timing"]` に入れる | `clarity.py` |
| 0-5 | `env-x64-cpu` と `env-x64-cu124` を準備し、5 条件と 60 分の音声で測る。現状の値（U-1・U-2）を §10 に記録する | 計測結果 |
| 0-6 | 測った値で §3.5 の目標を見直し、この文書の版を上げる | この文書 |

完了の条件：CPU と CUDA の現状の RTF・VRAM・E-1〜E-3 の結果が記録されていること。

### Phase 1：GPU で速くする

| # | 作業 | 対象のファイル |
|---|---|---|
| 1-1 | `dsp.py` を作る（§5.1）。`test_dsp.py` で torchaudio 2.6.0 と比べる（torchaudio がない環境ではスキップする） | `vcrepair/dsp.py`、`tests/test_dsp.py` |
| 1-2 | `Denoiser._segment` を `dsp` に置き換える。dither の乱数は CPU で作る。CPU で今の出力とビット単位で同じか、E-1 で 60 dB 以上であることを確認する | `clarity.py` |
| 1-3 | 特徴量・STFT・iSTFT をモデルと同じデバイスで計算する（FR-CLG-01） | `clarity.py` |
| 1-4 | バッチ処理（§5.2）。最初にバッチ 1 と B の出力を比べる。B を VRAM から決める | `clarity.py`、`tests/test_clarity.py` |
| 1-5 | VRAM 不足時の再試行と CPU への切り替え（FR-CLG-03・04）。Sidon にも同じ処理を入れる | `clarity.py`、`sidon.py` |
| 1-6 | 決定性の設定（`cudnn.deterministic`）と AT-CLG-02 | `clarity.py` |
| 1-7 | AMP を評価する（§5.3）。条件を満たした場合だけ `ClarityPrecision` を追加する | `clarity.py`、`AudioRepairOptions` |
| 1-8 | 結果の情報を増やす（§5.5）。C# 側で読み取ってログと `SpeechClarityReport` に入れる | `clarity.py`、`AudioRepair.cs`、`Models.cs` |
| 1-9 | 目安の時間を表示する（FR-CLG-07）。生成の開始画面で、クリア化がオンのときに「デバイス・目安の時間」を出す。文言は `trUi` のキーで 4 言語にする | `PipelineRunner.cs`、`Api.cs`、`app.js`、UI の翻訳 |
| 1-10 | AT-CLG-01〜06 を実行し、結果を §10 に記録する | — |

### Phase 2：ARM64 のネイティブ CPU

| # | 作業 | 対象のファイル |
|---|---|---|
| 2-1 | 依存関係を解決できるかを x64 の PC で確認する：`uv pip compile requirements.txt --python-platform aarch64-pc-windows-msvc --python-version 3.12 --only-binary :all:`（soxr を除き、torch は download.pytorch.org/whl/cpu を参照）。解決できたらハッシュ付きでロックファイルにする（FR-CLA-04） | `audio-repair/requirements-win-arm64.lock` |
| 2-2 | `sidon.py` の `to_16k` と `__main__.py` の確認を `dsp` に置き換える。`prepare` で torchaudio がない場合の分岐を作る（FR-CLA-05） | `sidon.py`、`__main__.py`、`tests/test_device.py` |
| 2-3 | `SelectSetupRuntime` に `env-arm64-cpu` を加え、`SetupRuntime` に取得元と `Fallback` を持たせる。`Arm64Native` の設定を追加する | `AudioRepair.cs`、`AudioRepairOptions` |
| 2-4 | `EnsureReadyAsync` で、準備に失敗したときに `Fallback` で準備し直す処理と、その記録（`fallback-*.json`）を作る（FR-CLA-03） | `AudioRepair.cs` |
| 2-5 | ARM64 では、requirements の代わりにロックファイルから `--require-hashes` で入れる | `AudioRepair.cs` |
| 2-6 | Snapdragon X の実機で、互換実行とネイティブの両方を測る（U-3・U-4・U-6）。PyTorch の版の候補（2.9.1・2.16.0）で E-1〜E-3 を確認し、版を決める | 計測結果 |
| 2-7 | 測った結果に応じて、PyTorch のスレッド数（`torch.set_num_threads`。性能コアの数を基準にする）と、CPU のバッチの大きさを調整する | `clarity.py` |
| 2-8 | AT-CLA-01〜06 を実行し、結果を §10 に記録する | — |
| 2-9 | 使っていない環境の表示と削除（FR-CLA-07。優先度 C。時間があれば行う） | `Api.cs`、`app.js` |

### Phase 3：ARM64＋NVIDIA（`env-arm64-cu134`）

| # | 作業 |
|---|---|
| 3-1 | 条件を満たす機材を用意する（Windows ARM64 で NVIDIA の CC 8.9 以上 / 10.3 以上 / 12.x、ドライバー ≥ 13.4）。用意できない場合は、この Phase を「未確認」として文書に残し、利用者には `Device=cpu` で使えることを案内する |
| 3-2 | 準備（U-5）：torch 2.14.0 / torchaudio 2.11.0 の取得、`prepare` の合格、Sidon の CUDA 版 TorchScript の読み込みを確認する |
| 3-3 | AT-CLG-01〜03 と AT-CLA-07 を実行する。Phase 1 の変更（`dsp`・バッチ・VRAM 不足時の切り替え）がそのまま動くことを確認する |

### Phase 4：文書と仕上げ

| # | 作業 |
|---|---|
| 4-1 | PRD に FR-CLG・FR-CLA・NFR・AT を追加し、改訂履歴を書く（§9） |
| 4-2 | 実装の資料（docs/IMPLEMENTATION.md）と、利用者向けの資料（技術資料・困ったとき・設定）を更新し、users-guide の en / ko / zh-CN に同じ変更を反映する |
| 4-3 | `node scripts/verify-localized-docs.mjs` と `node ui/verify-localization.mjs` を実行する |

### Phase 5（任意）：NPU・DirectML

§5.6 の着手の条件を満たした場合だけ、別の計画として始めます。

### 作業の順序と見積もり

| Phase | 前提 | 見積もり（1 人） |
|---|---|---|
| 0 | なし | 2〜3 日 |
| 1 | 0 | 4〜6 日 |
| 2 | 1-1・1-2（`dsp.py`）、Snapdragon X の実機 | 4〜5 日 |
| 3 | 1、ARM64＋NVIDIA の機材 | 1〜2 日（機材があれば） |
| 4 | 1・2（3 は結果だけ反映） | 1〜2 日 |

Phase 1 の 1-3 以降と、Phase 2 の 2-1・2-3〜2-5 は、互いに関係しないので並行して進められます。

---

## 7. テストと検証

### 7.1 自動テスト

| 種類 | テスト | 内容 |
|---|---|---|
| Python | `tests/test_dsp.py`（新規） | §5.1 の 4 関数を torchaudio と比べる（torchaudio がなければスキップ）。同じ seed で同じ乱数になること |
| Python | `tests/test_clarity.py` | バッチ 1 とバッチ B の出力が同じ。VRAM 不足（`OutOfMemoryError` を起こすモック）で、バッチを小さくしてから CPU に切り替えること。`info["timing"]` があること |
| Python | `tests/test_device.py` | torchaudio がない環境での `prepare` の結果 |
| C# | `AudioHealthTests`（`SelectSetupRuntime`） | ARM64 で NVIDIA なし → `env-arm64-cpu`。`Arm64Native=off` → `env-x64-cpu`。ARM64＋NVIDIA → `env-arm64-cu134`。x64 は今と同じ |
| C# | 同上（`ValidatePreparedWorker`） | `AudioVersion` が null の環境で torchaudio を照合しないこと |
| C# | 同上（準備のやり直し） | 1 回目の準備が失敗したときに `Fallback` で準備し直し、記録が残ること（Python と取得処理はモックにする） |

実行するコマンド：

```powershell
# Python（audio-repair の環境で）
python -m pytest audio-repair/tests -q
# C#（関係するテストだけ。アプリが起動中で DLL がロックされている場合は --artifacts-path をリポジトリ内に指定する）
dotnet test --project tests/VideoCreator.Tests --filter-class "*AudioHealthTests"
```

### 7.2 実機での検証

| 機材 | 行うこと |
|---|---|
| x64 ＋ RTX 4060 Laptop（開発機） | Phase 0・1 の計測、AT-CLG-01〜06 |
| Snapdragon X Elite / Plus（Windows 11 24H2 以降） | Phase 2 の計測、AT-CLA-01〜06 |
| Windows ARM64 ＋ NVIDIA | Phase 3、AT-CLA-07 |

### 7.3 第三者が確認できること

- **基準の実装**：`dsp.py` の正しさは、torchaudio 2.6.0（公式の実装）の出力と比べて判定します。
- **客観指標**：SI-SDR・STOI・ESTOI は公開された定義と実装（pystoi）で計算します。等価性（E-1〜E-3）は、入出力の WAV とスクリプトがあれば誰でも同じ結果を得られます。
- **出力の同一性**：出力の SHA-256 を §10 に記録し、同じ環境での決定性を誰でも確認できるようにします。
- **配布物**：PyTorch の wheel は配布元の SHA-256、ほかはロックファイルのハッシュで照合します。
- **聞いて分かる違い**：E-1（SI-SDR 40 dB）を満たさない環境が出た場合は、ABX テスト（同じ区間を基準と比べ、聞き分けられるかを 20 回試す）で判断します。

---

## 8. リスクと対策

| ID | リスク | 影響 | 対策 |
|---|---|---|---|
| R-1 | `dsp.fbank` が torchaudio と完全には一致しない（FFT の実装差など） | 等価性の基準を満たさない | 許容差（≤ 1e-4）で判定する。満たさない場合は、差の出る段を特定して直す。最後の手段として、x64 では torchaudio を使い続け、ARM64 だけで `dsp` を使う（E-1〜E-3 は必須） |
| R-2 | MossFormer2 がバッチの次元を正しく扱わない | バッチ処理で結果が変わる | 1-4 の最初に比べる。扱えない場合は、CUDA ストリームで窓を重ねて処理するなど、別の方法で G1 を減らす |
| R-3 | ARM64 のネイティブ PyTorch（CPU）が互換実行より遅い、または同じ程度 | ネイティブの環境を作る利点が小さい | Phase 2-6 で両方を測り、既定を決める（NFR-CLA-03）。`dsp.py` は x64 でも使うので無駄にはならない |
| R-4 | clearvoice 0.1.2・`rotary-embedding-torch==0.8.3` が新しい PyTorch で動かない | `env-arm64-cpu`・`env-arm64-cu134` で動かない | Phase 2-6 で版を絞り込む。必要なら、MossFormer2_SE の 7 ファイル（Apache-2.0）を `vcrepair/third_party/` に取り込み、版の固定を自分で管理する |
| R-5 | 依存パッケージの新しい版で win_arm64 版がなくなる | 準備に失敗する | ロックファイルで版とハッシュを固定する（FR-CLA-04）。失敗時は互換実行で続ける（FR-CLA-03） |
| R-6 | Sidon の TorchScript が ARM64 の PyTorch で読み込めない | 電話帯域の録音で高音を補えない | 帯域の補完だけを止め、警告を出す（クリア化そのものは続ける）。Sidon の配布元に ARM64 での動作を確認する |
| R-7 | GPU のドライバーやほかのアプリによって VRAM が足りない | 失敗や遅延 | FR-CLG-03 の再試行と CPU への切り替え |
| R-8 | fp16 で音質が変わる | 品質の低下 | 既定はオフ。E-1〜E-3 を満たす場合だけ使えるようにする |
| R-9 | 長い録音（3 時間）で、1 チャンネル全体を何本もメモリに持つ（G6） | NFR-PERF-05（4 GB）を超える | この計画の対象外。Phase 0 で 3 時間の音声のピークメモリを測り、超える場合は別の計画（チャンネルを区間に分けて処理する）にする |
| R-10 | ARM64＋NVIDIA の機材を用意できない | Phase 3 を確認できない | 「未確認」と明記し、`Device=cpu` で使えることを案内する |

---

## 9. 文書の更新

| 文書 | 変えること |
|---|---|
| docs/PRD.md | §7 に FR-CLG-01〜08・FR-CLA-01〜08、§11 に NFR-CLG・NFR-CLA、§14 に AT-CLG・AT-CLA を追加し、改訂履歴を書く |
| docs/IMPLEMENTATION.md | 実行環境の表（`env-arm64-cpu`・`Fallback`）、`dsp.py`、バッチ処理、VRAM 不足時の処理、計測の仕組みと結果 |
| users-guide/technical-reference.md | 準備の欄（ARM64 のネイティブと互換実行）、クリア化で確認した範囲（GPU・ARM64 の速さ） |
| users-guide/troubleshooting.md | 時間の目安（GPU・ARM64）。ARM64 で準備に失敗したときの説明 |
| 設定の資料 | `AudioRepair:Arm64Native`、（採用した場合）`AudioRepair:ClarityPrecision` |
| users-guide/en・ko・zh-CN | 上の 3 つの利用者向けの文書に、同じ変更を反映する |

---

## 10. 計測の記録（Phase 0〜3 で記入）

| 環境 | 機材 | 条件 | RTF（雑音除去） | RTF（全体） | VRAM 最大 | E-1（最小 SI-SDR） | E-2・E-3 | 出力の SHA-256（2 回） |
|---|---|---|---|---|---|---|---|---|
| env-x64-cpu | i7-13800H | 5 条件 / 60 分 | | 1.5〜1.9（既存の値） | — | 基準 | 基準 | |
| env-x64-cu124 | RTX 4060 Laptop | 同上 | | | | | | |
| env-x64-cpu（互換実行） | Snapdragon X | 同上 | | | — | | | |
| env-arm64-cpu | Snapdragon X | 同上 | | | — | | | |
| env-arm64-cu134 | ARM64＋NVIDIA | 同上 | | | | | | |

### Windows x64 CUDA の実測

RTX 4060 Laptop（8 GiB）、Core i7-13800H、PyTorch / torchaudio 2.6.0+cu124、
FP32。音声は Windows の日本語合成音声からローカルで作成。音声・モデルはリポジトリに含めない。
再現手順は [ベンチマーク](../audio-repair/bench/README.md) を参照。

| 条件（モノラル） | 雑音除去 RTF | 全体 RTF | PyTorch の予約ピーク | 判定 |
|---|---:|---:|---:|---|
| 換気扇＋ハム 60 秒、従来 CUDA、2 回目 | 0.0697 | 0.0903 | 258 MiB | 比較基準 |
| 換気扇＋ハム 60 秒、最適化 CUDA、2 回目 | 0.0268 | 0.0353 | 1,084 MiB | 全体約 2.56 倍高速。CPU 基準に対する SI-SDR 127.28 dB。バッチ 1 対 19 は 130.56 dB |
| 換気扇＋ハム 60 分、最適化 CUDA、2 回目 | 0.0376 | 0.0783 | 1,662 MiB | NFR-CLG-01・02 の目標内 |
| 換気扇＋ハム 60 秒、CUDA メモリ上限 10% | 0.0827（初回） | 0.1459（初回） | 818 MiB | 19 → 9 に縮小し GPU で完了。CPU 基準に対する SI-SDR 127.47 dB、E-2・E-3 合格 |
| 電話帯域 60 秒、CUDA＋Sidon、2 回目（Sidon 開始前のキャッシュ解放を追加する前） | 0.0340 | 0.4840 | 11,124 MiB | Sidon を 6 区間で採用。NFR-CLG-03・05 の目標外 |
| 電話帯域 60 秒、CUDA＋Sidon、2 回目（Sidon を cuDNN の決定的設定のまま実行） | 0.0249 | 0.3901 | 11,202 MiB | NFR-CLG-03・05 の目標外 |
| 電話帯域 60 秒、CUDA＋Sidon、初回（現行実装） | 0.0251 | 0.2029 | 4,782 MiB | 読み込み 4.4 秒を含む。NFR-CLG-03・04 の目標内 |
| 電話帯域 60 秒、CUDA＋Sidon、2 回目（現行実装） | 0.0251 | 0.1288 | 4,794 MiB | 旧実装の約 3.0 倍高速。NFR-CLG-03・05 の目標内 |

- 電話帯域が遅かった原因は Sidon のデコーダーだった。雑音除去のために `cudnn.deterministic=True` を全体に設定すると、
  Sidon のデコーダーが約 9 倍遅くなり（60 秒あたり 1.9 秒 → 10.5 秒）、予約メモリも 8 GiB を超えて共有メモリにあふれていた。
  最適化した CUDA 経路だけ、Sidon の実行中は cuDNN を既定のアルゴリズム選択（`benchmark=False`、TF32 なし、FP32）に戻す。
  あわせて TorchScript のグラフ最適化を止めた。最適化が有効だと 2 回目の呼び出しからグラフが替わって出力も変わり、
  旧実装では同じプロセスの 1 回目と 2 回目で出力の SHA-256 が異なっていた。現行実装では 1 回目・2 回目・別プロセスのいずれも一致する。
  Sidon 単体の出力は CPU 版に対して SI-SDR 96.48 dB で、旧実装（96.48 dB）と同じ。旧実装の出力に対しては 137.28 dB。
- モデルはまず Hugging Face のローカルキャッシュだけで読み込み、キャッシュにないファイルだけをネットワークから取得する。
  以前はモデルごとにハブへ問い合わせていた。

- 60 秒の評価セット 5 条件と 60 分の素材は、いずれも CUDA の 2 回の出力がビット単位で一致した。
  60 分の SHA-256 は `ec2f7139286a82efdbc1ae06c0911c7b5c5e024129c407dec360912247df981d`。
  電話帯域の SHA-256（下の再作成した評価セット）は、3 つのプロセスでそれぞれ 1 回目・2 回目を処理した計 6 回すべてで
  `400542e833395d903fb8957572cf0ed7891bb7e28f0ed348d243995c556ef5bc`。
- モデルを取得済みの初回の読み込み（`load`）は、Sidon を含む電話帯域で別プロセス 5 回が 4.4〜5.3 秒。
  モデルを未キャッシュの状態から複製した直後でも約 2.7 秒（`import` を除く）で、NFR-CLG-04 の目標内。
  ただし変更直後の最初の 1 回だけ 93.1 秒かかった。ネットワークを使わない設定（`HF_HUB_OFFLINE=1`）や
  ファイルキャッシュのない状態では再現せず、原因は特定できていない。旧測定の 80.3 秒も同じ現象だった可能性がある。
- 電話帯域の予約ピーク 4,794 MiB は、8 GiB の GPU の計測時の空き容量 7,109 MiB の 67% で、NFR-CLG-05 の 8 GB の条件の範囲内。
  Sidon の割り当てピークは 4,696 MiB のため、4 GB の GPU では Sidon の途中で CPU に切り替わる見込み（未検証）。
- GPU バッチは初回の 1 窓でメモリを測って決める。CPU の処理経路とキャッシュの版番号は維持した。
  音質・計算量の異なる変更を避けるため AMP は追加していない。ARM64 固有の実装・検証は未着手。

評価セットは Windows の日本語合成音声から再作成した（前の評価セットとは別の音声）。

| 60 秒の評価セット | CPU 出力に対する SI-SDR（E-1、40 dB 以上） | E-2・E-3 |
|---|---:|---|
| 換気扇＋ハム | 128.100 dB | 合格 |
| 他者の話し声 | 115.581 dB | 合格 |
| 残響 | 132.793 dB | 合格 |
| 電話帯域 | 57.451 dB | 合格 |
| クリーン | 133.775 dB | 合格 |

- 電話帯域は 6 区間すべてで Sidon の高域を使うため、CPU 版と CUDA 版の Sidon の差が残り、ほかの条件より SI-SDR が低い。
  旧実装（cuDNN の決定的設定のまま Sidon を実行）でも同じ評価セットで 57.451 dB で、今回の変更による低下はない。
- 換気扇＋ハムの Sidon なしの全体 RTF は 2 回目 0.0363 で、前回の 0.0353 と同等。

- AT-CLG-04：左右の内容が異なる 10 分の素材で、生成開始前に CUDA・約 6 分の見積もりを確認。
  クリア化は約 200 秒で完了し、GPU 名、バッチ 32、予約ピーク 1,662 MiB、段階別の時間を結果とログに記録した。
  予約ピークは PyTorch のアロケーターの計測値で、専用 VRAM の実使用量とは区別する。
- AT-CLG-06：同じプロジェクトを `Device=cpu` で再起動すると、見積もりはキャッシュ再利用・0 秒。
  再生成は候補 3 件で完了し、クリア化ワーカーの再起動はなく、処理済みファイルの更新日時と保存済みの CUDA レポートが維持された。
