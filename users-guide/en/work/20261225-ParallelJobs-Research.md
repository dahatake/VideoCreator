# VideoCreator: Research Report on Parallel Processing and Waiting Time

<!-- language-nav -->
[日本語](../../../work/20261225-ParallelJobs-Research.md) | [English](20261225-ParallelJobs-Research.md) | [한국어](../../ko/work/20261225-ParallelJobs-Research.md) | [简体中文](../../zh-CN/work/20261225-ParallelJobs-Research.md)
<!-- /language-nav -->

Research date: 2026-12-25 (times are JST). Target: VideoCreator 0.9.0, revision `92731051`. The stages examined are from "auto-edit analysis" until the result can be reviewed, and from approval until the "deliverables" are published. **Observed** means local records of existing jobs, and **estimate** means a calculation for a method that is not yet implemented; the two do not mean the same thing.

## Conclusion

**There is room to shorten waiting time through parallelization. However, rather than running every job at the same time, it is better to first make the completed episode 1 viewable, and then compare running 2 previews at the same time.**

- **Until the first review is possible**: the 5-episode job in the attached screen reached the review screen at **61 min 45 s**, but the preview of episode 1 had been completed at **41 min 36 s**. If completed episodes could be shown first at the same processing speed, **review could have started about 20 minutes earlier**. This effect is obtained without increasing parallel execution, and it does not make completion of all episodes any earlier.
- **Until previews of all episodes are ready**: previews took **28 min 59 s (47% of the total)**. If these 5 episodes are distributed across 2 slots and each episode is assumed to become 25% slower, all episodes complete at **52 min 51 s** (**8 min 54 s shorter**, estimate). In an FFmpeg experiment with synthetic material on the same PC, completion of both clips became earlier and the first clip became slower, both in the first run and in the re-measurement. The reduction in completion of both clips was about 34–35% in the first run and about 23–24% in the re-measurement. This is not a parallel measurement with production material.
- **Until the deliverables are published**: analysis and export compete for the same queue. Independent work on different material, or composing the video and preparing the post text, can partly be overlapped. The final export cannot be done before analysis of the same candidate, and 2-pass loudness adjustment, approval and QA cannot be skipped. How many minutes the whole final export would be shortened is unverified.

## 1. Reading the attached screen and observing the actual job

The screen's **83% / episode 4, 4/5 / elapsed 54:37** matched a job started at 2026-12-25 13:14:34, split into 5 episodes, with variety-style captions, and without reusing the previous analysis. Episode 3 was completed 54 min 31 s after the start, which is consistent with episode 4 being in progress at the time of the screenshot. "About 1:16 remaining" is a guideline derived from the progress of the subtask in progress, not the time required for all remaining episodes. 83% is based on the weights assigned to stages and the progress of each episode, and is not the proportion of time consumed either ([remaining time calculation on the screen](../../../src/VideoCreator.App/wwwroot/js/app.js#L2471), [progress allocation to each episode](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs#L1043)).

| Stage | Observed seconds | Corresponding waiting time |
| --- | ---: | --- |
| Material preparation (speech clearing enabled, including proxies etc.) | 530.63 | 8 min 51 s |
| Transcription, terminology and related processing | 97.07 | 1 min 37 s |
| Shots, loudness, silence, etc. | 79.94 | 1 min 20 s |
| Selection | 123.95 | 2 min 04 s |
| Face and related analysis | 119.77 | 2 min 00 s |
| Planning, QA repair of candidates, etc. | 1,014.59 | 16 min 55 s |
| Previews of 5 episodes and preview QA | 1,738.58 | 28 min 59 s |
| **From start until all episodes can be reviewed** | **3,704.535** | **61 min 45 s (completed 14:16:19)** |

Queue waiting was **0.003 s**. The main cause of the waiting in this run was not other jobs. The preview completion points were confirmed from each episode's `Render.created_at`.

| Episode | Video length (s) | From start to that episode's preview completion (s) | Approximate serial preview segment (s) |
| ---: | ---: | ---: | ---: |
| 1 | 1,173.51 | 2,496.34 | 530.39 |
| 2 | 1,067.29 | 2,952.36 | 456.01 |
| 3 | 823.44 | 3,270.81 | 318.46 |
| 4 | 722.74 | 3,467.13 | 196.31 |
| 5 | 979.73 | 3,704.44 | 237.31 |

**In another run, the queue was the main cause.** In the same request at 15:42 on December 23, 6 shorts (P12) started right after generation of 6 episodes (P3, run time **67 min 35 s**) finished. The shorts' queue wait was **67 min 35 s**, run time **35 min 44 s**, and from request to completion **about 1 h 43 min**. The shorts' material preparation, transcription and signal analysis took a total of **0.94 s**, so we want to keep the design that uses the preceding analysis. This is not an observation of submitting 2 independent jobs on different material at the same time.

For reference, in 4 other series completed on December 15 and 23, previews accounted for **31–49%** of the job run time. This time 5 completed series were referenced, but this is not a repeated comparison with the same material and settings. Do not interpret it as an average reduction rate for typical material.

## 2. Why processing is currently serial

| Target | Current state and dependencies | Parallelization decision |
| --- | --- | --- |
| Whole jobs | Analysis and final export go into the same `Channel`, and a single worker `await`s the completion of each item. [Acceptance and worker](../../../src/VideoCreator.App/JobQueue.cs#L105), [export acceptance](../../../src/VideoCreator.App/JobQueue.cs#L227), [queue consumption](../../../src/VideoCreator.App/JobQueue.cs#L545) | Do not unconditionally run ahead a subsequent job that depends on the preceding analysis of the same material. Even for different material, overlap only when there is spare CPU, disk and cloud capacity. Re-previews from the review screen etc. use a separate path, so include them in the compute resource limit. [Separate path](../../../src/VideoCreator.App/BackgroundWork.cs#L28) |
| Material preparation and analysis | Audio repair → proxy/audio → transcription → shots etc. → selection. Shots and loudness already run concurrently internally. Signal analysis itself does not take the transcript as input. Series wait for laughter detection results before selection. Chapter structuring from long transcripts already runs concurrently per window. [Analysis order](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs#L815), [signal analysis](../../../src/VideoCreator.Core/Signals/SignalExtractor.cs#L13), [chapter structuring](../../../src/VideoCreator.Core/Planning/Series.cs#L272) | Room to overlap cloud transcription and local signal analysis after the proxy/audio is finalized. This time the 2 stages took 97.07 s and 79.94 s, so the ideal reduction from these 2 stages alone is at most about 80 s. Splitting transcription into small pieces affects speaker/time alignment and billing, so it is not prioritized. |
| Candidate planning | A plan is created for each candidate, overlap with candidates adopted so far is judged, then it is QA-repaired and saved. The AI processing for QA already runs up to 4 in parallel. [Candidate adoption order](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs#L976), [QA repair](../../../src/VideoCreator.Core/Qa/QaRepair.cs#L48) | It consumes 16 min 55 s and is the next target for investigation. Measure planning and QA per candidate separately, and run ahead only independent computation. Keep the original order for deduplication and rank adoption, and make sure per-candidate parallelism × each AI batch count does not exceed the cloud limit. |
| Previews | After all plans are saved, each episode is rendered and saved serially, and `Ready` is sent after all episodes. The UI moves to the candidate screen after receiving `Ready`. Series are already composed at half width and height, and FFmpeg's x264 uses 8 threads by default. [Preview loop](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs#L1043), [screen transition](../../../src/VideoCreator.App/wwwroot/js/app.js#L2498), [half size](../../../src/VideoCreator.Core/Rendering/Renderer.cs#L659), [thread setting](../../../src/VideoCreator.Core/Media/FFmpeg.cs#L37) | **Show completed episodes first.** Next, try independent previews in 2 slots. Episode count, order and each QA result stay as before. Clearly indicate unfinished episodes and overall completion, and do not allow export of unapproved items. |
| Deliverables | Before acceptance, approval and QA of all selected candidates are checked, and they are queued in episode order. Within one final export: loudness measurement → composition using the measurement → QA → output of subtitles etc. After that, post title/description drafts, post text, and image generation (when configured) are performed, and the set of files is published. [Bulk acceptance](../../../src/VideoCreator.App/Api.cs#L1217), [final loudness processing](../../../src/VideoCreator.Core/Rendering/Renderer.cs#L876), [QA and accompanying outputs](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs#L1470), [posting processing](../../../src/VideoCreator.App/JobQueue.cs#L255) | Fix the approved plan and make preparation of post text and metadata, which does not take the video as input, a candidate for overlapping with composition. Images need the post text. To avoid increasing wasted AI calls on failure, start after the final pre-QA has passed, and keep plan verification, collision avoidance and bulk publishing at publish time. [Publishing](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs#L1588) |

In the 12 final `Render`s on December 23, the time from the creation time of the render result to registration of publication in the DB was **18.4–27.2 s (median 19.8 s)**. This is an observation of the tail segment including the post text etc., and does not include video composition, QA, thumbnails or queue waiting. Nor does it include file move time after registration. For these 12, the guideline when overlapping only the tail is on the order of tens of seconds per video, and it is not a general upper bound that includes cases with images enabled.

## 3. Estimate for 2 simultaneous previews

Each episode is assigned in episode order to the slot that becomes free earliest. The first **1,965.95 s** of the run is not changed. Using the seconds of each episode observed serially as-is, slot A (episodes 1, 4, 5) is **964.02 s** and slot B (episodes 2, 3) is **774.47 s**. The table below is a sensitivity analysis that, as a simplified model, applies a contention factor uniformly to the time required for all episodes. Actual contention differs per episode and per period of concurrent operation.

| Condition | Until all episodes can be reviewed | Earlier than serial by |
| --- | ---: | ---: |
| Serial, observed | 61 min 45 s | — |
| 2 slots, each episode at the same speed as serial | 48 min 50 s | 12 min 55 s |
| 2 slots, each episode takes 1.25× as long | 52 min 51 s | 8 min 54 s |
| 2 slots, each episode takes 1.50× as long | 56 min 52 s | 4 min 53 s |

The break-even point for this data is **`1,738.58 ÷ 964.02 ≈ 1.80倍`** (1.80×). If each episode becomes uniformly slower than that, using 2 slots does not make completion of all episodes earlier. To prioritize episode 1, another option is to run episode 1 alone and episodes 2–5 in 2 slots. Under the same 1.25× assumption, all episodes complete at **56 min 03 s (5 min 42 s shorter)**, and the time when the first review is possible is the same as the show-first proposal. **The effects of showing first and of CPU parallelization are not simply additive.**

## 4. FFmpeg comparison experiment on the same PC

Different 24-second segments of a synthetic video were converted with the same command settings, either serially or as 2 simultaneous processes. Used Windows 11, Core i7-13800H (14 cores / 20 logical), the bundled FFmpeg `N-129000-g64f6bcffaf-20261117`, and CPU libx264. Started after confirming no existing FFmpeg processes, and child processes were given lower-than-normal priority. Serial and parallel were run 3 times each per condition, in the order serial → parallel, parallel → serial, serial → parallel. The seconds until all processes finished were measured for each run, and the reduction rate was calculated from the medians before rounding for display.

| Encode condition | First clip: serial → 2 slots | Both clips: serial → 2 slots | Reduction in completion of both clips |
| --- | ---: | ---: | ---: |
| Preview-equivalent setting `ultrafast / CRF 30` | 3.181 → 4.133 s | 6.605 → 4.283 s | **35.1%** |
| Final-equivalent setting `veryfast / CRF 19` | 5.667 → 7.506 s | 11.400 → 7.515 s | **34.1%** |

### Re-measurement under the same conditions (started 2026-12-25 14:21)

Serial and 2 slots were each re-run 3 times with the same PC, FFmpeg version, synthetic material and settings. Each run's values are **first clip / both clips (seconds)** from the start. The trial order is the same as above. In aggregation, medians of the first clip and of both clips were taken separately.

| Setting / execution mode | Run 1 | Run 2 | Run 3 | Median |
| --- | ---: | ---: | ---: | ---: |
| Preview-equivalent, serial | 2.407 / 4.927 | 3.677 / 6.764 | 2.861 / 5.738 | 2.861 / 5.738 |
| Preview-equivalent, 2 slots | 3.537 / 3.591 | 4.347 / 4.394 | 4.475 / 4.554 | 4.347 / 4.394 |
| Final-equivalent, serial | 6.952 / 12.820 | 3.711 / 7.336 | 4.262 / 8.517 | 4.262 / 8.517 |
| Final-equivalent, 2 slots | 8.078 / 8.127 | 6.388 / 6.460 | 6.233 / 6.273 | 6.388 / 6.460 |

The median for completion of both clips was **23.4% shorter** for the preview-equivalent setting and **24.2% shorter** for the final-equivalent setting. The first clip became longer by **52.0%** and **49.9%** respectively. **The direction was reproduced, but the reduction rates differ from the first run.** The PC load during each trial was not recorded, and the cause of the difference has not been identified.

In both experiments, for MP4s of the same segment and the same settings, the SHA-256 of serial and parallel matched in all repetitions within each experiment, and 1080p, 720 frames, an audio track present, and a length of 24 seconds (tolerance ±0.05 s) were confirmed with `ffprobe`. Only FFmpeg's simplified composition and encoding were compared. Preprocessing, the app's subtitle and material composition, half resolution of series previews, the actual final 2-pass, QA, posting AI, and queue waiting were not reproduced. Do not apply the reduction rates directly to real jobs.

## 5. Recommended introduction order and acceptance criteria

1. **Make review possible earlier.** After overall validation of the plans has finished, show episodes starting from the completed episode 1. Make "review can start" and "all episodes complete" separate states, and distinguish interruption or failure of subsequent previews from candidates already reviewed. The first improvement does not change the number of workers.
2. **Trial of running only 2 previews at the same time.** Default 1, trial 2. Also compare a method that prioritizes episode 1 by running it alone. Set a common limit for CPU/disk/memory and apply it to on-demand processing as well. Even a single FFmpeg runs decoding, filters etc. in addition to the 8 x264 threads. Do not change thread count and encoder at the same time, so that it is possible to tell which one had the effect.
3. **In analysis and deliverables, overlap CPU processing with cloud waiting.** Start with transcription and local signals, or final composition and post text preparation. These are candidates that can shorten time without increasing the number of running video compositions. Measure start/end, number of AI calls, 429s, number of retries, and presence of images separately.
4. **If queue waiting time remains, try running independent jobs concurrently.** For a subsequent job on the same material, consider starting it once the required shared analysis is finalized, rather than after all previews of the preceding job. As a prerequisite, analysis with the same cache key is executed only once, and the explicit setting not to use previous results is kept. Current locks cover only part of the work such as proxies, and transcription and signals have fixed-name `.tmp` files and shared destinations. Simply increasing workers could cause duplicate billing or cache contention. [Shared cache](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs#L70), [transcription and signal cache](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs#L472), [reuse settings for subsequent jobs](../../../src/VideoCreator.App/Api.cs#L1934)

**Proposed adoption gate**: run 1 slot and 2 slots alternately with the same material, plan and environment. Separate single, 3 episodes, 5 episodes, 6 episodes + shorts, and approved bulk export, and also separate with/without analysis cache and with/without images. On isolated data, first run each condition 5 or more times, add samples for conditions with large variance, and check p50/p95.

- **Speed**: measure separately acceptance → start, start → episode 1 playable on screen, start → all episodes, export acceptance → publication of each file set, and final completion of the batch. As a guideline for adopting 2 slots, all-episode completion p50 for 5 episodes should improve by **15% or more**, and degradation of episode 1 p50 and single-export p95 should be **within 5%**.
- **Quality and stability**: compare frame hashes, length, subtitles, loudness, QA verdicts and the full set of outputs with fixed input. Go through approval expiry, deliverables with the same name, insufficient free space, cancellation, pause/resume and process restart. Do not allow mistaken publication of partial deliverables, overwriting, or duplicated external calls. Also record memory, CPU, disk, UI responsiveness and 429s, and revert to 1 slot if thresholds are not met. [Reproducibility requirements](../docs/PRD.md#122-qualityreliability), [existing tests for resume and unpublished files](../../../tests/VideoCreator.Tests/ApprovalExportTests.cs#L718)

**What can be done with the current version**: for a remake where the material and transcription conditions have not changed and re-analysis is not needed, choose "Reuse" under "Previous analysis results". The analysis cache can be reused, but this does not eliminate the waiting time for edit plans and previews. Do not use it for changes that require re-analysis. [Description of the setting](../docs/IMPLEMENTATION.md#161-reuse-previous-analysis-or-restart-from-the-beginning)

## 6. Verification method and scope

- **Existing jobs**: SQLite in the default data directory was queried with `mode=ro` and `PRAGMA query_only=ON`. The job in the attached screen was matched by `docs.kind='job'`, the JST seconds of `created_at`, the pattern and the episode count. `started_at - created_at` is the queue wait and `finished_at - started_at` is the job run time. `stage_seconds` is saved on success. `preview_render_id` of `docs.kind='candidate' AND parent=job.id` is joined to `id` of `docs.kind='render'`, and `created_at` is read in `rank` order. The approximate seconds for episode 1 are "the seconds from the start time to the creation time of episode 1" minus the sum of `stage_seconds` before previews. For episode 2 onward, it is the difference in creation times. The final tail segment is `updated - created_at` of `json.kind='final'` created on December 23. This `updated` is treated as an observation of the time of publication registration; when measuring with the same procedure, exclude rows that were updated at a later date. [Storage format](../../../src/VideoCreator.Core/Storage/Store.cs#L16), [how stage time is measured](../../../src/VideoCreator.Core/Pipeline/PipelineRunner.cs#L602), [render record](../../../src/VideoCreator.Core/Models/Models.cs#L1148)
- **Code check**: in the 3 files for the queue, the separate path and FFmpeg launching, candidates for synchronous blocking (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`) and `async void` were 0 each. `Task.Run` occurs 2 times (starting the separate path and monitoring FFmpeg). `Channel.Create*` occurs 2 times (progress delivery and the work queue), and 10 of 11 classes are `sealed`. Candidates for single-argument string searches and `Substring`, `stackalloc`, `new byte[]`, `string.Format`, `new HttpClient`, per-call creation of JSON settings, and regex creation were also 0 each. The 6 `ContainsKey` occurrences are existence checks, and no place was detected that re-reads the same key with the indexer immediately afterwards. There is no evidence that the 15 LINQ lines and 1 `Replace` line are the cause of the long-running stages this time. The current serialization is not due to synchronous blocking; it is intentional ordering of processing and resource control.
- The existing records are from 1 machine and a small number of cases, and stage names group several processes together. CPU/GPU utilization, LLM waiting, individual FFmpeg passes, and the breakdown from acceptance to completion of the final export cannot be determined from these records alone. No settings changes to the app, new cloud calls, or re-rendering of real user material were made.

### Reproduction commands for the FFmpeg comparison (PowerShell)

Run in an empty temporary folder. `$ff` is the absolute path of the bundled `ffmpeg.exe`. The first command is not measured. The conversion function is launched with `$offset` set to `0` and `12` and separate output destinations, with the same settings, one at a time / 2 at the same time. For 2 at the same time, start both processes and then wait for completion. Measure from the start to the first finish and the last finish, and compare outputs of the same segment with `Get-FileHash -Algorithm SHA256`.

```powershell
& $ff -v error -nostdin -y -f lavfi -i 'testsrc2=size=1920x1080:rate=30' `
  -f lavfi -i 'sine=frequency=440:sample_rate=48000' -t 40 -c:v libx264 `
  -preset ultrafast -crf 23 -threads:v 8 -c:a aac -aac_coder twoloop source.mp4

function Encode-Clip($offset, $preset, $crf, $out) {
  $g = '[0:v]scale=1600:900:flags=lanczos,pad=1920:1080:160:90,drawbox=x=180:y=810:w=1100:h=100:color=black@0.5:t=fill[v];[0:a]loudnorm=I=-14:TP=-1.5:LRA=11,aresample=48000[a]'
  & $ff -v error -nostdin -y -ss $offset -i source.mp4 -t 24 -filter_complex $g `
    -map '[v]' -map '[a]' -pix_fmt yuv420p -c:v libx264 -preset $preset -crf $crf `
    -threads 8 -r 30 -c:a aac -aac_coder twoloop -ac 2 -movflags +faststart $out
  if ($LASTEXITCODE -ne 0) { throw "FFmpeg failed: $LASTEXITCODE" }
}
```
