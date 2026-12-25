# Troubleshooting: errors, QA, storage

<!-- language-nav -->
[日本語](../troubleshooting.md) | [English](troubleshooting.md) | [한국어](../ko/troubleshooting.md) | [简体中文](../zh-CN/troubleshooting.md)
<!-- /language-nav -->

[Start](start.md) / [Guide index](README.md) / [Detailed overview](overview.md) / [For engineers](technical-reference.md)



[App README](start.md) / [Guide index](README.md) / [Quickstart](quickstart.md) / [Screens](screens.md) / [Configuration/API](configuration-api.md) / [Verification](verification.md)

## Isolate the problem first

1. Is the VideoCreator icon in the notification area (right end of the taskbar)? If not, the app is not running. Opening a browser does not start the server.
2. Are Settings' providers/destinations **your own**?
3. Check source audio, duration, rights, selected pattern.
4. Record failed stage, error code, QA ID/measurements. Never share sign-in tokens.
5. Correct conditions before retrying; do not repeatedly retry unchanged settings without diagnosis.

## Common symptoms

| Symptom/code | Check / next action |
|---|---|
| Cannot launch, missing tools (source edition) | Inspect `FAIL` in `.\run.cmd --check`; reinstall with `.\run.cmd --setup`. Ask administrators about offline/install restrictions |
| Double-clicking the packaged exe shows “Windows protected your PC” | The packaged edition is not code-signed, so this may appear. Choose **More info** → **Run anyway**. If company rules do not allow running it, ask your administrator |
| Double-clicking the packaged exe does not start a new copy | VideoCreator is already running with the same data folder (its icon is in the notification area). To prevent data corruption, a second copy does not start; it opens the running app's page in the browser instead. If the browser does not open, choose **Open VideoCreator** from the notification-area icon. If the app cannot start, a message shows the reason (packaged editions 1.2.2 and earlier close with a port-in-use error when started twice) |
| The app keeps running after the browser is closed | This is by design: generation, exports, and previews run to the end on your PC. Running work is shown under **Running jobs** at the top of the page (all projects; pause, resume, and cancel are there too) and on the notification-area icon. When a video's analysis or export ends, one notification per video says so, such as “The analysis of “…” has finished.” (also when it failed; clicking it opens that page). To stop the app, right-click the notification-area icon and choose **Quit**. Logs are in **Open the log folder** (the location is also shown in **Settings** → “Background running and start at sign-in”). While work runs, the PC does not go to sleep on its own (closing the lid or pressing the power button still puts it to sleep) |
| `az` is not found, or the connection test says “Could not get a Microsoft Entra ID token” | After installing Azure CLI, reopen the terminal and then run `az login`. If it still appears, quit the app once from the notification area and start it again (a running app keeps using the PATH from before the installation) |
| Settings shows “Unavailable: Microsoft Foundry is not connected yet.” | The connection has not been saved yet. It goes away when you **Test and save** Microsoft Foundry under **Settings → AI connections**. Packaged editions 1.2.2 and earlier show “Run scripts/setup.ps1.” instead, but the remedy is the same |
| The exported video is landscape (1920×1080) | **Output orientation** was left at “Match the input” with a landscape video. For portrait, choose **Portrait 9:16 (1080×1920)** and create the candidates again |
| Browser cannot connect | Use startup-log URL, default `http://127.0.0.1:8765/`; changed port means changed URL. Other PCs cannot connect by design |
| Port already in use at launch | If another program is using the default port (8765), the app starts on a free local port and opens that URL (both packaged and source editions; packaged editions 1.2.2 and earlier do not switch automatically, so start with an option such as `--VideoCreator:Port=8766`). If the browser does not open, use the URL in the startup log. If VideoCreator is already running with the same data folder, a second copy does not start and that app's page opens instead |
| `E-RIGHTS-REQUIRED` | Confirm every source's rights; separately confirm BGM/registered clips/images |
| `E-ING-UNSUPPORTED` | Check path, real format, video track, a duration of at least 10 seconds and a short side of at least 360 px (videos over 3 hours only get a warning recommending a split); renaming an extension does not fix encoding |
| Receive/copy failure | Check temporary/project free space; consider full-path reference for large sources |
| `E-ASR-PROVIDER`, transcription connection failure or timeout | Check the endpoint under **Settings → AI connections** and run the connection test. Check the Internet, proxy and firewall, then create the candidates again after service is restored. For 401, also check `az login` to the resource's tenant |
| Speech/OpenAI 403 | Ask administrator about user roles/network restrictions; management-plane access is not data-processing access |
| Connection-test details include `SSL connection could not be established` | Update and restart the app. Azure traffic uses TLS 1.2 for environments that drop TLS 1.3 handshakes. If it persists, ask your administrator to check proxies, certificates and firewalls; do not disable certificate validation |
| Signed into Azure but authentication fails | Set `AZURE_TOKEN_CREDENTIALS=AzureCliCredential` in launch environment if another account takes precedence |
| 429/transient service errors | Check rate limits/capacity/service status; wait if automatic retries fail |
| Missing subtitles/transcript | No source audio, disabled/unconfigured ASR? LLM does not replace ASR |
| Only “signal-based” candidates | LLM unconfigured/unavailable/invalid responses; fallback keeps running but does not understand content |
| Quiet important scene absent | Choose Full text. Without AI, volume dominates; consider AI settings/another pattern |
| `E-SOL-INFEASIBLE` | No feasible range; try more speech/longer footage or another pattern |
| `E-TELOP-SUMMARY`, scene summary could not be generated | An AI connection is required. Invalid summaries, including overlength text, receive up to two targeted repairs (three attempts including the initial generation), with the previous text, measured width and validation reason sent to AI for failed scenes only. Numbers and names are checked against the current range's values and spellings, not meaning alone. AI receives the range's katakana/Latin spellings from the first request and unsupported values/spellings during repair. It must keep the source spelling (for example, コパイロット rather than an unsupported Copilot) or explain the specific point without a proper noun. If AI still writes a spoken katakana name in Latin letters (or the reverse), and the range has exactly one name with the same sound, the name is replaced with the spoken spelling before validation, so a spelling difference alone no longer fails generation (the replacement is recorded in the notes). Acronyms and names that do not sound the same are never replaced. Names found only in another range or the topic are not authorized. Katakana and Latin words are checked even when they are ordinary words rather than names (for example, ツール), so AI is asked to rephrase them in kanji/hiragana when the range does not contain them. If an unsupported word or number survives to the last attempt, AI rewrites the point from the speech alone, without the previous text or the provisional heading. The limit remains 36 full-width-equivalent characters, including punctuation. If no attempt fits, the shortest draft that passes every other check is used up to 45 characters and shown in full at a smaller size on both scene cards and headlines (the headline re-check uses the same 45-character limit). If generation still fails, check the scene number, measurements, validation reason and rejected generated text shown; configure a missing connection or check the transcript and range when source speech is absent, then regenerate. Success is not guaranteed if AI ignores the rules; truncated subtitles and templates never count as success. Series generation also preserves this error instead of replacing it with the duration-related `E-SOL-INFEASIBLE` |
| P7/P10 fails | Check simultaneous sources, audio, roles, sync; distinguish screen/presenter for P10 |
| Series fails | First confirm an AI connection (Microsoft Foundry or GitHub Copilot) in Settings; in LLM-free mode chapter headings cannot be written and generation stops with `E-TELOP-SUMMARY`. Then check speech source, supported pattern, count/duration; review within-topic split warnings |
| “Preview is outdated” | Plan changes are saved; refresh preview before judging |
| `E-NOT-APPROVED` | Review/approve unapproved videos. Batch errors list each video's reason (no edit plan, unapproved, modified, Viva Engage image settings problem, plan-QA failure, exporting); any failure starts nothing. Code is first applicable reason, matching single export |
| `E-JOB-NOT-READY` | The selected video's preview is not ready. Check Generate or Running jobs. Wait rather than regenerate, or review another candidate whose preview is ready |
| `E-EXPORT-BUSY` | Wait for that plan's export (individual/batch) |
| `E-QA-HARDFAIL` | See QA table. Fix plan failures; inspect measurements/rendering for final-file failures. Batch lists failing checks by video |
| `E-RND-FFMPEG` | Check free space, FFmpeg/filters, source existence, output permissions |
| `E-PROJECT-BUSY`, cannot delete | Wait for generation/export; generation and exports can be canceled from **Running jobs** at the top of the page (paused work still counts as busy) |
| `E-PROJECTS-MOVING` | Wait for the project-folder move to finish, then retry. During the move, API requests that change data are temporarily rejected |
| `E-FILE-IN-USE` | Close apps holding project files and retry |
| Storage move fails | Check running jobs, name collisions, space, nested destinations; read failed/remaining items |

Setup `--check` also makes connectivity requests. Obtain data-use authorization before testing external transmission with organizational footage.

## Read QA correctly

If a finding offers **Register “…” as a proper noun**, listen to the source and check the official spelling. Register the name only if it was actually said and spelled correctly. This updates the current edit; review its subtitles and remaining warnings before approval.

![Stage-specific QA and human review](images/qa-gates.svg)

- **pass:** that check meets that stage's criteria.
- **warn:** review needed, even if export remains possible.
- **fail:** `H-` hard checks block export.
- **not_run:** not measured yet; final-only checks show this in previews.
- **plan:** checks current edit plan; **final:** measures completed file.

| ID | Check | Action / limitations |
|---|---|---|
| H-01 | Duration | Short main content must fit pattern; total including inserts has separate rules. Adjust ranges/inserts. Series uses series duration |
| H-02 | Resolution/aspect | Final file matches the plan resolution (vertical 1080×1920 / horizontal 1920×1080); low-resolution preview is not final pass |
| H-03 | Loudness | Final target −14 LUFS ±1 LU; silent sources may not satisfy it |
| H-04 | True Peak | Final ≤−1 dBTP; adjust and remeasure |
| H-05 | Caption safe area | Check placement/length/font; final measures actual rendering, not guide lines alone |
| H-06 | Mid-utterance cuts | Adjust by sentence; ASR tolerance ±150 ms. P5 may warn because beats take priority |
| H-07 | Unsupported caption tokens | Checks numbers/proper tokens against transcript/dictionary; **not full semantic/contextual fact-checking** |
| H-08 | Unapproved captions/cards | Read and approve AI text or disable it |
| H-09 | Asset rights | Confirm used footage/images/inserts; checkboxes are not legal proof |
| H-10 | Masking (when configured) | Ensure manual edits did not restore masked terms. Applies to outputs, not anonymization of sources/cache/cloud inputs |
| H-11 | Overlay / source speech alignment | Quote overlays must match consecutive words, numbers/units/targets and speaker in the speech; summary text is checked against the speech in its source span. A person still checks the meaning |
| S-01 / S-02 / S-08 | Subtitle speed/line width/line-break rules | Shorten without changing meaning; check reading speed/natural breaks |
| Other S checks | Hooks/decorations/black frames etc. | Compare messages/measurements/criteria with footage. Definitions: [QaEngine](../../src/VideoCreator.Core/Qa/QaEngine.cs) |

Pass counts are not fixed: H-01/H-05 can appear in both plan/final rows; masking and other checks are conditional. **Passing hard QA means passing those automatic tests, not guaranteed fidelity, rights, privacy, popularity, or platform approval.**

During generation, automatic repair looks for usable display time around each part's captions and repairs summaries using the speech from their entire source range. Findings still present after the recheck, content awaiting review and approval (H-08), and findings requiring a check of media or settings (such as S-12) are shown separately. In Review & edit, compare AI rewrites with the source before approving. For the other findings, see the check ID and recommendation in Automatic checks.

Failed final MP4s may move to project `rejected`; do not treat them as successful publishable files.

## Repairing distorted or dropped audio automatically

When you add a video, a sound check runs in the background (about a minute even for a long recording; the file is never modified). What it finds appears under the video as a warning such as “Pre-check: left channel has audio distortion — …” or “Pre-check: N dropout(s) (stretches of digital silence), …”.

| Found | What it means | What happens when you generate |
|---|---|---|
| Distortion (periodic) | After a wireless microphone loses its link, one channel's sound is damaged in a regular pattern (rough, gritty voice) | The damaged samples are interpolated and the audio goes through the Sidon repair model. Training adapted to this speaker is run on the healthy part and used only when it is shown to help |
| Distortion (clipping) | The sound was too loud and the waveform is flattened at full scale | Repaired with Sidon |
| Left/right voice level difference | In a recording made with one microphone per side, one microphone was off or badly set, so one voice is far too quiet (“Pre-check: the voice on the left channel is about 15 dB quieter than on the right channel, …”) | The quiet channel is raised to the loud voice's level (one gain for the whole recording). The other speaker's voice that reached the raised microphone from afar is kept down so it does not sound like an echo. If the quiet channel holds almost no voice, the loud channel is used on both sides; stretches where it went silent use the other channel for that time. No Python or repair components are used, and it finishes within minutes |
| Dropout (missing sound) | Complete silence of 10 ms or more | The inaudible stretch is measured, including the fades a wireless receiver puts around the silence. Short ones are interpolated. Longer ones are filled from the other microphone when it picked up the same voice, or, when both dropped out, from the voice on both sides and the surrounding sound (room tone). The result is measured again, and anything still far below the surrounding sound is filled again |

Nothing else is needed from you. **Just press Generate**: repair, then captions and loudness are measured again, then automatic editing.

- The first time only, the repair components (about 3 GB: PyTorch and the repair model) are downloaded to this PC. Your audio is never sent outside the PC. If your network or company rules prevent the download, ask your administrator and include the warning.
- Time: about 20 minutes for a 37-minute two-person recording with a GPU. Much longer without one.
- The words in a stretch where both channels dropped out were never recorded, so the filled sound is estimated (the generation result says how many stretches were filled). Only a stretch that is still silent after the final check is listed with its time in the warnings. In the generation settings, “Stretches where the recording dropped out” lets you keep them (default), cut all of them out, or cut only the ones you select. Removed parts are closed up, and captions and telops follow the shortened timeline. The list appears after the first generation has repaired the sound.
- The original video file is not changed. The repaired audio goes into a working copy (picture unchanged) that the app makes in its own folder.
- To switch automatic repair off, set `VideoCreator:AudioRepair:Enabled` to `false` in the settings file (the warning still appears, and the audio is used as it is). To stop only the left/right level matching, set `VideoCreator:AudioRepair:BalanceChannels` to `false`.
- The left/right level is not matched when the voices differ by less than 6 dB (a normal difference between microphones). If the other speaker is picked up strongly by the raised microphone, a little of that voice remains.

## Making voices easier to hear (speech clarity)

For recordings where noise (air conditioning, fans, people talking nearby) or room echo makes the voice hard to hear, turn on “Speech clarity” in “2. Edit settings” and generate (a per-project setting, off by default). At the start of generation an AI model removes the sounds other than the voice, and then captions and loudness are measured again.

- Processing runs on this PC; no audio is sent out. The first time only, the audio repair components (about 3 GB) are downloaded.
- Check the device and time estimate before starting. Different left and right audio takes two channels' worth of processing, and restoring the high band takes additional time. Clarified audio is kept and reused next time the same file is generated.
- If native CPU setup fails on Windows ARM64, the app uses x64 emulation. To retry native setup, close the app, delete only `audio-repair/fallback-env-arm64-cpu.json` in its data folder, and restart. If CUDA is unavailable, set `VideoCreator:AudioRepair:Device=cpu`.
- Recordings missing their high band, such as phone calls, get that band restored by AI. It is used only where it matches the original voice, and the result says so when it was used.
- Sounds other than the voice are not erased completely; the original is kept, much quieter. Applause, laughter and music become quieter too, and highlight picking that relies on laughter becomes weaker, so turn it off for videos where the audience's reactions should stay.
- The original video file is not changed. Turning it off again uses the original audio from the next generation on.

## Storage and backups

| Location | Contents |
|---|---|
| DataDir (default `%LOCALAPPDATA%\VideoCreator`) | SQLite DB, transcript/signal cache, QA workspace, audio assets |
| ProjectsDir (default VideoCreator in Windows Videos) | Per-project asset copies, previews, exports, card images, and each project's `.videocreator\state.json` (a project snapshot; **Scan projects folder** in **Settings** restores projects that are not on this PC) |
| External full-path references | Source/registered videos; separately back up files outside managed folders |

Recommended: finish processing, stop the app, then back up DataDir, every actual project folder, and external references together. SQLite uses WAL: avoid copying only one live DB file. Backups contain audio, transcripts, personal paths; handle appropriately.

Change storage through Settings. Do not move leaves old projects in place. Move includes other files in the current storage root. **It does not move DataDir or unmanaged external references.**

If interrupted, record failed/remaining items and close locked files. Next startup recovers using `projects-move.json`. Do not manually delete the journal or change only DB absolute paths.

Startup requeues unfinished generation and reuses available stage caches. Final-export requests are also saved and are requeued in request order at the next startup as “Waiting to resume” (an interrupted export is rendered again from the start). Requests whose edit plan or project was deleted are dropped, so check completed files and re-export any missing candidates.
---

