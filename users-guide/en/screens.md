# Screens and components

<!-- language-nav -->
[日本語](../screens.md) | [English](screens.md) | [한국어](../ko/screens.md) | [简体中文](../zh-CN/screens.md)
<!-- /language-nav -->

[Start](start.md) / [Guide index](README.md) / [Detailed overview](overview.md) / [For engineers](technical-reference.md)

[App README](start.md) / [Guide index](README.md) / [First video](quickstart.md) / [QA/errors](troubleshooting.md) / [Configuration/API](configuration-api.md)

Examples were captured from the current app in Microsoft Edge (1440 px wide) by the [capture script](../tools/capture.mjs) using synthetic assets. The **red frames and numbers** are overlaid for explanation; the table right below each figure lists what you can do there. Grey bars hide personal paths. Captures run without AI (LLM-free mode), so notices that AI is not configured appear on screens such as candidates. Asset names, transcripts and the project name are Japanese synthetic data regardless of the display language. Controls vary with PC width, pattern and asset count. Scroll **inside each column**.

> **Display language:** app buttons and descriptions use your chosen app language. Native file/folder dialogs follow the operating system/browser language instead. Selected filenames are shown verbatim, not translated.

## Shared controls

| Component | Meaning/action |
|---|---|
| Top-left VideoCreator logo | Project list; does not stop work |
| Top-right transcription/selection | Current providers; availability also depends on connection/permissions |
| Settings | AI selector, destinations, storage, help display, tools |
| Screen theme | Switch light/dark; saved in the browser. Does not change the video |
| Interface language | Select and save the display language in the browser without changing the video language. Use Tab to reach the selected language and arrow keys to switch |
| Edit settings → Generate → Review & edit → Deliverables | Workflow position (four steps): blue is current and a check marks completed. A numbered step can still be selected if it has a job or candidates. Switch patterns below the bar |

Step-to-section map: 1 Edit settings = section 2; 2 Generate = section 3; 3 Review & edit = sections 4 and 5; 4 Deliverables = section 6. Following the usual post-production order (edit → review & approval → delivery), approval and export happen in Review & edit; Deliverables is view-only.
| Show safe area | Preview guide against posting-UI overlap; does not alter video |
| Messages/badges | Success/warnings/errors/approvals; read text/codes, not just colors |

## 1. Project list

![Project list](images/screen-home.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | VideoCreator logo | Return to this project list from any screen (running work keeps going) |
| 2 | Mode summary | Check the current selection mode (e.g. no LLM) and the transcription service |
| 3 | Settings | Open AI connections, storage, help display and environment info (section 7) |
| 4 | Theme | Switch light/dark. Saved in this browser |
| 5 | Display language | Choose 日本語, English, 简体中文 or 한국어 for the screens. The video language does not change |
| 6 | Project name | Type the name of a new project |
| 7 | Video language | Choose the language for transcription, captions and generated text |
| 8 | New project | Create the project and open step 1 "Edit settings" |
| 9 | Project card | Click the name to open at the step shown under "Resume at". Also shows creation time, assets, video language and latest generation |
| 10 | Delete | Move the project to the Recycle Bin after confirmation (for cleanup) |

| Component | Meaning/caution |
|---|---|
| Project name / New project | Creates work; empty allowed, distinctive names recommended |
| Project card | The name opens the last work position directly (shown as "Continue at"); also created time, asset count, latest generation. Warns when a source video is missing. Most recently worked-on first |
| Delete | Confirmation; managed folder recycled, analysis/edit DB records deleted |

**Deletion is cleanup, not finishing work.** Full-path originals remain; uploaded assets/exports go to Recycle Bin with the project. Restoring only the folder does not restore DB edits. Wait for completion/cancel when busy.

## 2. Edit settings (assets, pattern, generation settings)

Step bar “1 Edit settings” (`#/p/{id}/settings`). Clicking a project name in the list goes straight to the step shown as “Resume” on its card (candidates, deliverables, etc.); return here with “1 Edit settings” on the step bar or **Back to edit settings** on the candidates screen; the former Assets and Pattern steps are merged here. These are **three columns of one project screen**, not separate screens.

![Three-column layout](images/screen-project.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Step bar | Where you are in the four steps. Open this project's available analysis, candidates or deliverables from Edit settings |
| 2 | Rename | Change the project name (the folder does not move). The grey band below is the storage path, hidden in the image |
| 3 | Video language | Transcription and caption language for this project. Existing results do not change |
| 4 | 1. Choose assets | Add videos and confirm rights (left column) |
| 5 | 2. Choose patterns | Choose the video style; several can be selected (center column) |
| 6 | 3. Edit settings | Set orientation, audio, inserts and more (right column) |
| 7 | "−" | Minimize the column; "+" on the narrow header restores it |
| 8 | Create candidates | Start generation. Missing requirements are explained. The estimated cost is on the right |

Use “−” in each column heading to minimize it and “+” on the narrow heading to reopen it. The remaining columns widen; minimizing all three exposes the workspace below. Expansion states are saved in this browser, and minimizing alone does not discard current inputs.

Top **Rename** opens save/cancel input. Storage path also appears. Renaming does not move folders.

### Left: assets

![Asset controls](images/screen-assets.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Drop area | Drag and drop video files to add them (copied into the project) |
| 2 | Choose files | Add videos from the file picker |
| 3 | Teams/Zoom recordings | Check before adding to register meeting recordings (can be changed per asset later) |
| 4 | Specify a full path | Reference the original by absolute path without copying |
| 5 | Asset card | See name, length, resolution, fps, audio, codec and status |
| 6 | Rights confirmation | Check after confirming copyright, likeness and other rights. Confirmed items cannot be changed |

| Component | Meaning/decision |
|---|---|
| Drop zone / Choose file | Upload/copy PC footage into project |
| Specify full path → Add | Reference absolute path, e.g. `C:\Videos\talk.mp4`; unquoted easiest |
| Teams/Zoom-style meeting recording | Tick before adding to register a Teams/Zoom/Webex/Google Meet recording; each video's own checkbox changes it later. With "Remove participant faces and icons; use only the shared screen" (on by default) the next generation finds where the shared screen sits for most of the recording and uses a copy without the participant faces/icons; the original file is unchanged and the cropped size is shown on the video. Recordings with no shared screen (gallery view only) are used as they are, with a warning. Faces drawn on top of the shared screen (Zoom/Meet speaker thumbnails) cannot be removed |
| Asset information | Name/duration/display resolution/fps/VFR/audio/codec |
| Warnings | Rotation/VFR/no audio; visible video does not guarantee subtitles |
| Confirm rights / Confirmed | Personally check copyright/likeness etc.; confirmed checkbox not editable |
| Role (multiple assets) | Master/camera/wide/audio master/screen; affects P7/P10. Only one video can hold each role except Screen: picking a role another video has swaps that video to the role you gave up, with a warning next to your pick. Videos keep the order they were added (A, B…) |
| Speaker (multiple assets) | Camera's speaker 1–8 in transcript appearance order; blank automatic/unset |
| Offset (seconds)/sync | Camera time relative to master audio; inspect evidence/residual/drift before manual changes |

P7 needs ≥2 simultaneous cameras; P10 screen + presenter. Not synchronization of unrelated events. Automatic sync is imperfect; failures/out-of-range warn or fall back to master.

### Center: patterns

![Pattern controls](images/screen-patterns.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Pattern list | Choose video styles. With several, each runs in turn and has its own results |
| 2 | Checkbox | Select or clear the pattern (P4 is recommended first) |
| 3 | Badges | Category and target length of the main part |
| 4 | Opening/pace/captions/audio | The editing approach of the pattern |
| 5 | Examples | Links to reference videos; not a promise of this app's output |

Select with each card's checkbox; **multiple selection** is allowed and new projects start with P4. Multiple patterns are generated in turn; switch progress and results per pattern with “Patterns to view in this step” at the top of the candidates screen. The cost shown is for one pattern. **Opening/tempo/captions/audio** describe policy; seconds are short main-content targets. “Example” links external footage, not guaranteed app output. Scroll to P10.

| ID | Name | Main target | Use |
|---|---|---|---|
| P1 | High-energy challenge | 25–45 s | Challenges/results/reactions |
| P2 | One-shot gag / loop | 15–25 s | Brief punch/loop to start |
| P3 | Variety captions | 25–60 s | Humor/heavy decoration/reactions |
| P4 | Clip (long → 30 s) | 25–35 s | Recommended first; speech highlights |
| P5 | Beat-sync montage | 15–60 s | Cuts to BGM beats |
| P6 | Explanation/lecture (key points) | 30–60 s | Informative explanation |
| P7 | Interview switching | 30–60 s | Simultaneous cameras |
| P8 | Process compression (cooking/DIY) | 20–60 s | Fast-forward low-activity processes |
| P9 | Minimal/ambient | 30–90 s | Little decoration/original sound |
| P10 | Screen explanation (screen/inset) | 30–60 s | PC screen + presenter |
| P11 | Presenter background + slide PiP | 15–60 s | Places slides away from faces; switches to full-screen slides if necessary |
| P13 | News (anchor + visuals) | 30–120 s | Select one story and overlay visuals on the presenter |
| P14 | Demo video (live demo walkthrough) | 20–180 s | Keep only the part of a screen recording where the screen is operated, with overview, STEPs, operation frame, fast-forward and summary |

For P11, add a presenter as the main asset and one screen recording with role Screen. Open the PiP scene editor, select only authorized scenes and save; proposed scene boundaries are not semantic slide detection. Optional PowerPoint source files (or a ZIP of slide images) replace matched recording frames with high-resolution originals. PowerPoint or LibreOffice converts decks; unmatched demo/video intervals remain the recording. Audio sync must succeed, and speech must overlap the saved scenes. Inspect slide meaning, text readability and face overlap in the preview; changing the main asset resets synchronization and requires new generation. See [P11 details](docs/IMPLEMENTATION.md).

P13 needs presenter footage; visuals are overlaid from a Screen video (with two or more anchors it also works without visuals). Follow the P11 sync and scene-selection steps and choose landscape 16:9 for a layout closer to the reference. Alongside verbatim captions, a headline is shown when supplied, avoiding faces and captions (or omitted if no space is available). When two or more synced anchor videos have the Main, Camera A or Camera B role, the edit automatically becomes a split screen sized to the number of sources (side by side for two, a row for three, stacked on portrait) and the current speaker's box gets a yellow frame. Speakers follow their assignment, otherwise Main, Camera A and Camera B are speakers 1, 2 and 3. While visuals are shown they are overlaid on the current speaker's camera, and an anchor is not shown where their recording has no footage. A fixed breaking-news ticker runs along the bottom: when candidates are built, the topics in the transcript are researched with the web search of the AI connection (Azure OpenAI or GitHub Copilot), and up to 5 items whose source URL actually appears in the search results are shown with source and date. Items without a source, with a future date or that are too long are dropped. In the "Ticker" panel below the telop table you can edit, hide and approve items; export is blocked while unapproved items remain (H-08). Web search may send data outside your organization's compliance boundary, and its cost is not included in the estimate. Connections without web search show no ticker. Review the headline, the correspondence between visuals and speech, and the ticker facts and sources. Studio backgrounds and visuals are not generated automatically.

P14 (Demo video) is the default template for a demo video with commentary. From a screen recording (role Screen; if the screen and the voice are in one file, that file is enough) it keeps only the part where the screen is actually operated: from 4 seconds before the first operation to 6 seconds after the last one, without the chat before or after. From the screen's pixel changes and the word timestamps of the transcript it adds automatically: (1) an overview of the STEPs in the first seconds, (2) a "STEP 2/5" label with a title at the top left (titles come from sentences that start with "next", "finally" and similar, or that follow a wait), (3) a yellow operation frame around where the screen is being operated (none when the whole screen changes), (4) fast-forward of waits without speech (3 seconds or more; 10 seconds or more while the screen is being operated) with a "Fast-forward ×8" badge, and (5) a summary in the last seconds. Speech is never sped up. When the result would exceed the duration limit, the speed goes up to 32×. A recording with no operation produces no candidate (E-DEMO-NOOPS). Two demos far apart with talking in between become separate candidates. It cannot be used for the two-part series split. STEP titles are drafts made from what was said, so check them.

These are not source durations. Inserts extend totals; series uses other rules. Preset `target.aspect` does not force the output orientation.

At the end of the pattern list is **Short video (vertical 9:16)**. Separately from the other patterns, choose whether to make vertical phone videos (1080×1920, 15–60 s).

![Bottom of the pattern list: P14 and short videos](images/screen-patterns-short.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | P14 Demo video | The last pattern; cuts only the sections where the screen recording shows operations |
| 2 | Short video (vertical 9:16) | Choose Don't make (default), Make with the selected patterns, or Make only the short |
| 3 | Make together | Runs after the selected patterns and reuses transcription and analysis. When making, also set the count (1–30, default 3) |
| 4 | Description | 1080×1920, 15–60 s, hook in the first 2 s. Orientation, series and insert settings are not used |

When making only shorts, set the maximum count (1–30) here. Series splitting, output orientation, landscape people focus, speaker introductions, openings/closings, scene cards and quips are disabled in “3. Edit settings”. Their saved values return when switching to another mode.

### Right: edit settings

#### Trim the beginning and end

In “3. Edit settings,” open “Trim beginning / end” to set the main video's body in its own seconds. The collapsed heading shows the saved range or unsaved state. If no expansion preference has been set in this browser, it starts closed without a saved range and open with one. “Analyze and suggest edit points” shows manual boundaries padded around the first and last timestamped speech (transcript times corrected by the measured sound), plus automatic boundaries supported by both black picture and silence. When unbroken sound (music, applause or noise) runs for 1 second or more before or after the speech, its length is shown too. New transcription can incur charges through the configured speech service; previous analysis is reused.

Copy the manual suggestion to the inputs, review the picture and sound in the preview, adjust boundaries with the playhead, and save. Automatic application removes only continuous black, silent edges, keeping the whole recording when evidence is insufficient. It does not semantically identify greetings, setup conversations, silent demonstrations, conclusions or end screens.

Regular output keeps the entire saved body, without internal cuts or speed changes. Series and shorts can also be generated and use only the saved body range. Secondary recordings with different start times follow the same body through their sync information; portions they do not cover use only the main video. If the audio source does not cover the body, or the main video changes, revise the boundaries or sync. Clear trimming to restore ordinary generation. Original files and previously generated videos remain unchanged. Separately configured inserts, including closing videos, are outside this source-trimming operation.

![Basic generation controls](images/screen-generation.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Trim start/end | Set the start and end of the main part. When closed, shows the saved range |
| 2 | Output orientation | Match input / vertical 9:16 / landscape 16:9. For a vertical short from landscape footage, choose vertical 9:16 |
| 3 | Center on people | For landscape talks, move in on the speaker (off by default) |
| 4 | Split into a series | Split long footage into parts. Requires an AI connection (see the series image) |
| 5 | Narrowing long videos | Economy / Standard / Full text: balance between what is sent to AI and cost |
| 6 | Audio | BGM, sound effects and masked words (next image) |
| 7 | Speaker introductions | Introduce speakers' names and titles from left to right |
| 8 | Viva Engage AI image | Whether to create a post image at export (off by default; extra cost) |
| 9 | Opening, closing, scene changes | Inserts, quips, scene descriptions and today's agenda |
| 10 | Previous analysis | Reuse analysis from other patterns (recommended), redo it from scratch, or do not analyze |
| 11 | Transmission | Where audio and text are sent, and where authentication happens |
| 12 | Cost breakdown | Details of the amount sent and estimated cost (not a billing guarantee) |
| 13 | Create candidates | Start generation |

| Component | Meaning/caution |
|---|---|
| Speech clarity | Turning on “Make voices clearer” removes noise and room echo around the voice with an AI model before generation, making the voice easier to hear (off by default, saved per project). It runs on this PC and takes about 1–2× the recording length per channel on a CPU. See [Troubleshooting](troubleshooting.md#making-voices-easier-to-hear-speech-clarity) |
| Output orientation | Match the input (default; landscape video → landscape 1920×1080, portrait → portrait 1080×1920) / Portrait 9:16 (1080×1920) / Landscape 16:9 (1920×1080). **To make a vertical short from a landscape video, choose “Portrait 9:16”.** Use opening/closing assets that match the orientation |
| Focus on people (landscape) | Enable under Output orientation (off by default). In landscape conversation patterns, enlarge one to three stably detected people; when there is sufficient evidence linking two positions to speakers, smoothly move in on the speaker during a long turn and return. If uncertain, keep both people or the original framing; three people are framed together without moving in on anyone. Four or more people, screen footage and PiP are not reframed. Gaze and identity are not detected. Enlargement is limited by image quality, so a bust shot is not guaranteed. The setting affects the next generation, not existing candidates or exports. Review framing and speaker correspondence in the preview |
| Divide into series | Off: highlights; on: whole source into consecutive parts. **Requires an AI connection** (AI writes chapter headings; without it generation stops with `E-TELOP-SUMMARY`) |
| By count | 2–20; balance lengths at topic boundaries |
| By duration | 1–60 min, 0.5 min step; approximate, not identical |
| Split estimate | After assets added; estimates after silence removal when transcript exists |
| Economy | Strong-excitement ranges for long videos; cost/speed first, may miss quiet importance |
| Standard | Transmission/omission balance |
| Full text | Uses all text; may split requests, not necessarily one huge call |
| Cost/amount sent | Internal unit prices/estimates, not billing guarantee; short sources can match across all scopes |
| Destinations | Always above button: audio→ASR, text/signal summary→LLM, authentication; ASR independent of LLM. Cost breakdown expands amounts/costs |
| Create 3 candidates | Requires assets/rights; shows blockers. Up to three results; estimated cost beside button |
| Do not analyze | Chosen under "Previous analysis". Uses no transcription, AI analysis or LLM: the whole video (or the saved body range) becomes one edit plan as it is, at no cost. No captions, BGM, sound effects or AI suggestions are made, so choose it when you only want to delete ranges or fix headings in "5. Review". Not available for Shorts, splitting into parts, or inset/screen-demo patterns |

Groups: Speech clarity, Trim beginning / end, Output orientation, Series, Long-video narrowing, Audio, Speaker introductions, AI image for Viva Engage, Opening/closing/transitions, Previous analysis. Click headings to expand/collapse; collapsed headings summarize settings (“BGM Auto / SFX On”). Reaction settings and their summary are in Opening/closing/transitions. Expansion persists in this browser. Packaging and Speaker introductions are initially collapsed. Long-video narrowing can always be expanded, collapsed and selected, even with series enabled or a warning displayed. Series generation uses full text regardless of that choice; the saved narrowing setting applies when series is turned off. If the main video changed or the saved range is invalid (`E-TRIM-RANGE`), set the body range again. Scroll to Created patterns.

Select **Delete** on the right of a variation. The **Delete** and **Keep** confirmation buttons appear on the right, below the warning.

**AI image for Viva Engage** is a post image separate from the thumbnail. Turn it on with the “Image generation” switch in the “AI image for Viva Engage” group of “3. Edit settings” (off by default). It needs the image model deployment name (GPT Image, or `FLUX-1.1-pro` etc.) in the Microsoft Foundry connection in Settings. The setting is saved automatically and the value at export time is used; for an exported video, recreating the post in Deliverables also creates the image. The post is sent to Foundry and image generation incurs extra charges, not included in the estimate.

Series supports speech-based P1–P4/P6/P7/P9/P10, not P5/P8. Series needs a Microsoft Foundry or GitHub Copilot connection in Settings because AI writes each chapter heading summary; in LLM-free mode generation stops with E-TELOP-SUMMARY. Specify one split method. **Each part must retain at least one minute after silence removal.** Teasers/recaps/headings/next previews make total duration differ from main splits.

### Lower right: audio, masking, inserts

![Additional generation controls](images/screen-generation-extras.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | BGM | Leave to pattern / none / auto per scene / this track throughout |
| 2 | Sound effects | Whether to use sound effects such as pops and booms |
| 3 | Masked words | Words to show as ● in captions and bleep in audio, separated by commas |
| 4 | Use app-wide BGM | Whether this project uses tracks registered for the whole app (on by default) |
| 5 | Speaker introductions | Turn on to open fields for the video, start time, names and titles |
| 6 | Add the opening | Insert the registered opening after the teaser (unavailable until registered) |
| 7 | Add the closing | Insert the registered closing at the end |
| 8 | Scene-change cards | 2–3 s quip cards at scene changes (AI text needs approval) |
| 9 | Scene descriptions | Show one sentence about each scene at the top of the video (requires AI) |
| 10 | Today's agenda | Show a list of all scenes after the opening (requires AI) |
| 11 | Let AI suggest quips | P3 only; cannot export until approved |
| 12 | Register opening/closing | Register Opening/Closing videos and card images from a folder for all projects |
| 13 | Make scene-change images from video | Make / Don't make (default). Making extracts 2–6 images from a video |

| Component | Meaning/caution |
|---|---|
| BGM | Pattern default / none / automatic per scene (own registered tracks, else three built-ins) / whole-video track. A chosen track is always added; with registered tracks (own or shared in use), "Pattern default" also picks from them per scene. All duck during speech; pattern target, normally ≥14 LU below voice |
| SFX | Pop/boom effects on/off |
| Mask words | Japanese/ordinary comma separated; `●` text, beep audio. Does not anonymize source/transcript |
| Own BGM | Batch audio selection, rights registration scoped to project; enables scene auto. Shows loudness/tempo/energy (calm/normal/lively)/usable region excluding leading/trailing silence. Remove unregisters unless plan references it |
| Use app-shared BGM in this project | On by default; includes shared tracks in automatic scene selection and whole-video choices. Off excludes them from future generation, without changing existing plans |
| App-shared BGM | Register rights-cleared tracks for all projects, inspect measurements, or remove unless any plan uses them. Project tracks take precedence when filenames match; a project track can be promoted to shared |
| Insert opening/closing | Available with shared registrations; opening after teaser, closing last |
| Speaker introductions (left to right) | Enable in the separate Speaker introductions group. Select the recording, source start time and seconds per person (2–10, default 4). Add people from left to right with names (up to 40 characters) and organization/title (up to 100), at most 32 people. Detect people in the video runs face detection at 24 points across the whole video (the full frame plus overlapping high-resolution tiles so that small faces are found), treats faces that appear repeatedly as people, and sets a region for each person from left to right (head to upper body, not overlapping the neighbours) and a start time when everyone is visible; entered names and titles are kept in left-to-right order. Briefly visible hands and close-ups from another camera are not treated as people. If no scene shows everyone together, the number of people seen is reported. When the start is zero, adding regions automatically searches for a suggested scene; you can also select Find a scene showing everyone. Review the suggested image and select Use this scene; the start time is unchanged until you do. The local search samples every 5 seconds in the first minute and at up to about 20 later points, checking for a different detected face in every region at the start, middle and near the end of the introduction. Face detection can miss faces or produce false positives; if no suggestion is found or you prefer another scene, adjust the slider, the 5-second buttons or the numeric time manually. Select Preview this person, then drag a rectangle on the source frame or enter left/top/width/height percentages, keeping faces and hair inside. The still is an approximate composition preview; check exact padding, text wrapping and the entire introduction in the generated preview. No identity inference, background removal or automatic tracking. After any teaser and immediately after the opening (or before the body without one), each person's video plays in order from the same selected source time, cropped and enlarged, with white name/title text on a dark lower-left card. Different aspect ratios fit the whole crop over a blurred copy. Source dialogue is not repeated; configured BGM plays, or silence without BGM. Introductions add to total duration without shifting body captions against dialogue. Invalid input is reported by the settings save status; successfully saved settings apply to the next generation, not existing candidates. The Shorts-only template omits introductions. Review allows toggling individual introductions or the entire introduction type |
| Transition cards | Brief still/text/SFX at changes; AI audience reaction/praise text requires approval |
| Always show scene descriptions at the top | Select in “3. Edit settings” under “Opening / closing / scene transitions” (off by default). A translucent rounded card with a shadow appears at full size for about 5 seconds from the start of each scene, then shrinks into the upper-left or upper-right corner for about 6 more seconds before disappearing. It avoids faces without shrinking the picture and shows a number (01, 02…) and a summary in white. Scene boundaries come from series chapters or transcript topics, but the text is not a reused heading: AI reads the whole scene's speech and writes a concrete, self-contained sentence, including terminal punctuation, within 36 full-width display units (half-width Latin letters and digits count as 0.5). No caption-prefix truncation, noun phrases or ellipses; retain negation and conditions and add no unspoken facts. Invalid length, endings, numbers or names trigger one rewrite with feedback. Missing AI, missing speech or a failed rewrite produces an error, never a fragment or topic template; check the AI connection and transcript and regenerate. Automatic checks cannot guarantee all semantic accuracy or naturalness, so compare with the original speech. Descriptions follow cuts and speed changes and do not appear in the opening or closing. When a transition card has its own text overlay, the entire scene description, including the number and program name, is hidden to prevent overlap. While other text overlays such as headlines or emphasis, or today's topics, are shown at the same time, the card moves to a place clear of them too, and is hidden only for the moments when no such place is free. A transition card without its own text still shows the scene description with the same number. The optional program name (up to 40 characters, with masked words hidden) shares the number line. Summaries wrap to at most two lines and shrink to preserve the entire sentence, without rendering-time truncation. Verbatim captions are separate and unchanged; today's topics shows the same summaries. Check placement in the layout preview. Saved settings apply to the next generation's preview and final video, not existing candidates or exported videos. Verify the description and ensure the card does not cover important content |
| Show today's topics after Opening | Enable under “3. Edit settings” → “Opening / closing / scene transitions” (off by default). Uses all body scene boundaries from series chapters or transcript topics, numbered in playback order. Each item shows the same self-contained AI summary of the whole scene's speech as scene descriptions, never a heading or truncated caption (missing AI or a failed rewrite produces an error). A translucent navy panel with a yellow heading, cyan numbers and white text overlays the body immediately after Opening, or at the beginning without Opening. Landscape uses two columns; portrait uses one. More items and long summaries continue on additional pages (8 seconds per page, shortened for a brief body; pauses during cards). Captions, audio and duration are unchanged; other overlay telops pause while visible. Saved for the next generation's preview and final video, not existing candidates. Check summaries against the actual content |
| Let AI suggest reactions | P3 only; read/approve before export |
| Reaction presentation | Appears when enabled: Auto default (cards only at speech boundaries, overlays elsewhere; reasons in notes) / overlay / card (freeze 2–3 s, image/text/BGM). In P3 a card is a silent pause (off-white, dark text, no BGM or effect) and an overlay is a red box at the lower right from 0.6 s after the line for 2.4 s |
| Register/reregister | Folder video names containing `Opening` / `Closing`, PNG/JPG card images; shared across projects |
| Choose folder… | Windows picker; cancel unchanged; check taskbar if hidden |
| Card duration | 2–3 s, default 2.5; full-screen image/panel + text + dedicated BGM, then source resumes. Card BGM plays even when main BGM none |
| Enhance small videos | Background after registration; measured acceptance, environment-dependent timing |
| Unregister | Removes shared registration; existing candidate plans do not automatically rebuild |
| Create transition images from video | Default Do not create; source or registered Opening/Closing, max 2–6 frames |

Topic and series chapter headline telops are also AI summaries of the entire corresponding speech. Whenever a headline is present, AI and source speech are required even if scene descriptions are off; failure produces an error, not a transcript fragment. Recap/next-part labels and verbatim captions are separate. Review shows the source range in body time, but you must compare the meaning and facts with the original speech. Existing plans and exported videos are not updated automatically.

Local extraction rejects black/white/similar images, not AI semantic highlights. Affects **newly generated candidates**. Turning off retains files. Shared card images take priority.

### Subtitle/caption proper nouns

On the project screen, open **Proper nouns in captions/overlays** under **3. Edit settings** to register names of people, places, companies, organizations, products, or works. Enter desired spelling, optionally pronunciation and likely ASR variants. Next generation uses phrases as ASR hints and canonical spellings for caption proper-noun matching. Type is organizational only; ASR receives spelling/pronunciation/variants. Registered spellings and variants are never cut by caption splits, line breaks or the two-stage emphasis reveal; they stay whole (shrunk to fit if too long).

Saved transcripts/word timecodes do not change. A changed dictionary triggers new transcription on next candidate generation. Hints do not guarantee accuracy; review audio/subtitles and correct transcripts as necessary. Word times come from recognition.

## 3. Generation progress

Step bar “2 Generate” (`#/job/{id}` when generation starts, or `#/job/{id}/analysis` from the step bar). Opening this step from the bar can show a completed analysis without running it again.

![Generating](images/screen-progress.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Overall percentage and current stage | How far generation has progressed and which stage is running |
| 2 | Overall bar | Shows overall progress across stage segments and outlines the running stage in blue |
| 3 | Elapsed time | Elapsed time and remaining estimate |
| 4 | Stage list | Check mark for completed, blue ring for running, gray ring for pending |
| 5 | Cancel | Stop generation (separate from cancelling an export) |
| 6 | What happens meanwhile | Explanation of what each stage does |

| Component | Meaning |
|---|---|
| Overall bar | Segment widths show each stage's share of overall progress, not its share of elapsed time |
| Current task bar | Measured when possible; indeterminate otherwise |
| Elapsed/remaining | Elapsed since opening screen; remaining estimated for current measurable task |
| Stages | Proxy → transcription → signals → selection → plan → preview |
| What is happening | Normal descriptions; cache/no AI/pattern can differ |
| Cancel | Stops queued or paused jobs immediately; running jobs show cancelled after they stop. Cancelled jobs do not resume after restart. Separate from cancelling an export. |
| Pause / Resume | Pause stops at the next safe point and frees the PC; it stays paused across app restarts. Resume puts the job back in line and continues, reusing finished steps (cached analysis). |

Leaving the screen does not stop server work. Running and paused jobs from every project can be checked and controlled under **Running jobs** at the top of the page. On failure/cancel, read reasons and Return to project to fix conditions.

When generating several videos, you can play the first preview here as soon as it is ready and open **Review & edit**. The remaining previews are generated in the background and become selectable as each finishes, without interrupting your edits or changing the current video. You can still edit and approve videos whose previews are ready if generation stops. Resuming preserves those edits. You can queue exports for ready videos; they run in the existing queue order.

![Early preview: ① Review & edit, ② remaining work, ③ player](images/screen-first-preview.svg)

## 4. Review & edit: candidate list and series

Step bar “3 Review & edit” list (`#/job/{id}`; heading “Review & edit (N candidates)”, or “Series (N)”). The former Candidates step is merged here: compare candidates, review and approve each video, and export approved videos from this screen.

![Candidate comparison](images/screen-candidates.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Step bar | Now at "3 Review & edit"; you can also go to "Deliverables" |
| 2 | Pattern shown in this step | Switch between patterns and earlier generations |
| 3 | Show safe area | Show with dotted lines where the posting UI tends to overlap |
| 4 | Back to edit settings | Return to step 1 to change patterns or generation settings |
| 5 | Review progress | Approved and exported counts; review the next unapproved / view deliverables |
| 6 | Badges | QA result, source seconds, signal-based and more |
| 7 | Preview | Play at low resolution to check content and sound |
| 8 | Scores | Hook, stands alone, payoff, emotion, audio energy, overall (0–10 guide) |
| 9 | Adjustment log | Why ranges were adjusted or constrained |
| 10 | Review & edit this candidate | Open the per-video review screen (section 5) |
| 11 | Approve as is | Record that you reviewed the current edit plan |
| 12 | Export | Mark approved videos to export |
| 13 | Export approved videos | Select all approved videos or queue selected videos for export |
| 14 | Instruction chips | Insert instructions such as "Shorter" into the field |
| 15 | Additional instructions | Write any instruction (may not apply without AI) |
| 16 | Regenerate | "Find other candidates": look for different candidates |

| Component | Meaning/caution |
|---|---|
| Number/title/reason | Rank/evidence; AI/signal proposals, not popularity guarantees |
| “n seconds source” / source times | Selected range, not final after cuts/teaser |
| Preview/player | Watch/listen; low-res, not final-quality judgment |
| Hook/self-contained/payoff/emotion | Content assessment; signal fallback need not imply AI understanding |
| Audio energy/overall | Signals/composite; indicative 0–10 |
| Signal-based | AI missing/failed, volume-first fallback |
| QA badges | Plan passes/warnings versus final not-run |
| Adjustment record | Corrections/constraint reasons |
| Review & edit this candidate | Open its review screen (section 5) |
| Generate other candidates | Pick a chip such as “Make it shorter” or “Use a different scene”, or type in “Additional instruction (optional)”, then press **Regenerate** to make new candidates; semantic instructions may not apply without AI |
| Back to edit settings | Return to step “1 Edit settings” to change pattern/options |

Series replaces rank/scores with first/middle/last or episode order, source main ranges, split reasons, chapters. Change count/duration in project and regenerate to alter boundaries.

![Series settings](images/screen-series-options.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Split into a series | Click the header to open or close. When closed, shows the current setting |
| 2 | Switch | On splits the whole source into consecutive parts (requires AI) |
| 3 | By number of parts | 2–20 parts |
| 4 | By part length | 1–60 min (0.5 min steps). A guide; parts may differ in length |
| 5 | Split estimate | Estimate based on assets and transcript |

### Approve and export (Export approved videos)

Use each candidate’s approval box and the **Export approved videos** box below the list.

| Component | Meaning |
|---|---|
| Approve this content | Record review of **the current plan** |
| Unapproved/approved/modified after approval | Edits require reapproval |
| Revoke/approve again | Update judgment |
| Export checkbox | Select approved/not-exporting candidates; approved not-yet-exported videos are preselected |
| Select all approved | In the Export approved videos box. Selection aid, not automatic approval |
| Export selected videos | In the Export approved videos box. All selections are checked first; if any are invalid, none start. Queued by rank/part; up to two can run at once by default and may finish in a different order |
| Progress/open exported video | Per-candidate state/completed file |
| Pause / Resume / Cancel | Pause a queued or rendering export (partial files are discarded; stays paused across restarts). Resume renders it again from the start. Cancel publishes nothing |

### Review videos individually, export together

With ≥2 videos in one pattern (Job), **Review progress** appears above candidates.

| Component | Meaning |
|---|---|
| Approved n / N · Exported m / N | Approved count includes exporting/exported; completed count |
| Review next unapproved (name) | First unapproved video editor |
| View deliverables (n exported) | Step “4 Deliverables” list; primary button once any video is exported. Export from **Export approved videos** on this screen |
| Per-video state | Unreviewed/approved/reapproval/exporting/exported; name opens editor |

Step bar Review & edit links to this list; Deliverables links to the deliverables list.

## 5. Review & edit: per-video review screen

Per-video review screen of step “3 Review & edit” (`#/ep/{id}`). Header button **Back to the video list** returns to the candidate list.

![Review/edit](images/screen-review.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Video selector | Switch between videos of the same pattern (‹ previous / next › also work) |
| 2 | Next video | Open the next video |
| 3 | Show safe area | Overlay the area the posting UI tends to cover |
| 4 | Monitor | Play the edited preview |
| 5 | Transport | Previous edit / play-pause / next edit and timecode |
| 6 | Update preview | Re-render with your edits |
| 7 | Inspector | View and fix the selected block (text, time, approval, visibility…) |
| 8 | Timeline tools | Snap, visible range, zoom and fit |
| 9 | Track names | Markers / T2 / T1 / V2 / V1 / A1–A3 rows |
| 10 | T1 captions | Caption blocks. Drag an edge to change duration, the middle to move |
| 11 | V1 video | Cuts, opening, cards, closing (cut points cannot be moved) |
| 12 | Overview bar | Drag the middle to move the visible range, the edges to zoom |
| 13 | Approval and export | Check approval status, approve and go to the next video or back to the list, or export this video |

At the top, **Approval and export** sits just above the **Inspector**, beside the preview monitor. The full-width timeline and detail panels follow below.

Long timelines initially show about 60 seconds (short videos fit entirely). Choose 10 / 30 / 60 / 300 seconds or Fit in “View span”; − / +, the slider and Ctrl+wheel also zoom. Within the timeline, `+` / `-` zoom and `\` fits the full length. Zoom anchors on the visible playhead; Ctrl+wheel anchors on the pointer. Drag the center of the bottom overview bar to pan the view without seeking, or its edges to zoom. You can also click the bar, focus it and use ←→ / Home / End, or focus either edge and use ←→. Shift+wheel and horizontal scrolling pan too. The visible start/end timecodes appear above the tracks. Dense captions, findings and sound effects occupy separate rows based on their actual displayed widths. Extra rows scroll vertically inside the timeline; track names stay fixed when panning horizontally.

| Component | Meaning/action |
|---|---|
| Monitor and playback | Preview video with previous edit point / play-pause / next edit point and a timecode (hours:minutes:seconds:frames). Always linked to the timeline playhead (red line) |
| Timeline | On the time axis of the exported video, from the top: markers (check findings: red = fail, orange = warning; today's topics and STEP positions) / T2 titles / T1 captions / V2 inset / V1 video (cuts, opening, cards, closing) / A1 speech (transcript words of the used ranges, coloured per speaker) / A2 BGM (music per scene; dark areas are where the BGM is lowered, height = depth) / A3 sound effects. Shown at their exported positions, after the opening and cards have pushed later content back. Overlapping telops get their own rows, hidden ones are hatched, unapproved AI text has a yellow corner mark, items with findings a red or orange top line. A telop across a card shows the card as a hatched gap. An unused card is a dotted mark |
| Timeline actions | Click or drag the ruler to move the playhead. Click a block to select it (and move there). Drag the left or right edge of a caption or title to change when it shows, or its middle to move it (saved back in body seconds; never shorter than 0.3 s). Snap (on by default) aligns to cuts, speech boundaries, other telops and the playhead; hold Alt while dragging to turn it off. Zoom with − / + / the slider / Ctrl+wheel; “Fit” shows the whole length. Cut points and lengths do not change (they stay as the automatic edit plan made them) |
| Timeline keys | On the ruler: ←→ one frame, Shift+←→ one second, ↑↓ previous/next edit point, Home/End start/end, Space play/pause. On a block: ←→ previous/next on the track, ↑↓ track above/below, Alt+←→ move a telop by 0.1 s, Alt+Shift+←→ change its end by 0.1 s |
| Inspector | The selected block and the edits available for it. Telop: text, text color (#RRGGBB; can apply to every telop of the same type or reset to default), start/end (body seconds), approve, show, width and speed, evidence, the check findings for it, “Show in the list”. Card: text, approve, use/do not use. Cut: source and source range, speed, framing, inset, scene change. BGM: track, level, rationale. Sound effect: level, delete |
| Update preview | Rerender after edits; do not judge old preview |
| Duration/main/total/cut/caption counts | Plan data; total includes enabled inserts |
| Captions/transitions | One final-time-ordered table for text/opening/transition/reaction cards/closing. Top switches bulk-enable Caption/Emphasis/Headline/Counter/Onomatopoeia/Reaction/opening/speaker introductions/transition cards/closing (types other than Caption, Emphasis and Headline appear only when the video has them); reactions include overlays and cards |
| Opening/card rows | Position/duration/text/enabled. Card text ≤20 chars. Freeze full-screen: similar-aspect images fill; others fit over blurred copy |
| Approve all reactions/cards | Bulk approval is at the top left of the captions and transitions panel; each row's approval and visibility controls are in the leftmost column. Read AI text yourself. Manually rewritten card text is recorded as human-authored |
| Cuts (video/speed) | List of source/duration/speed/face tracking/screen zoom/inset. Edits that move cut points or lengths (general timeline editing) are not available |
| BGM/SFX | Audio/BGM chooses none/per-scene/whole track, speech-to-BGM difference chosen from 10–24 LU (10 LU approximate intelligibility floor), nonspeech BGM. Per scene: times, energy/measurements, track (auto/none possible), −12–+6 dB, rationale. The timeline's BGM track shows the music flow and ducking (height of the dark areas = reduction). Update preview measures actual speech difference (S-15). P5 track locked to beat cuts; volume editable |
| Correct transcript | Words within used range; times unchanged, captions regenerated; manual caption edits may be overwritten |
| Start/end one sentence earlier/later | Short boundaries; source/duration limits may prevent |
| Delete a range | In "Audio & BGM". Enter a start and end in body seconds (excluding inserted cards; "Playhead" fills in the current position) to delete that range from the video. Telops, BGM and sound effects are rebuilt for the new length; text and colors you fixed are kept. Deleted ranges are listed and can be restored one by one with "Restore". Available only on plans made with "Do not analyze" or with a saved body range (not series) |
| Scene switches | In "Audio & BGM". Lists scene-change cards with their position, origin (automatic, manual, speech, AI) and reason. Change the time (body seconds) and "Move", or "Remove". Automatic switches are only turned off and can be brought back with "Restore". Add one with "Add a switch at the playhead", or "Add" on a candidate: a sentence in the transcript that opens with "next", "moving on" and similar. The position snaps to a nearby sentence start (otherwise a word start); switches cannot go within 1 s of either end of the body or next to another card. They stay before the same speech after a range is deleted. AI edit suggestions can also propose switches, with reasons |
| AI edit suggestions | In "Audio & BGM". The configured AI reads the transcript and telops and suggests ranges to delete (aligned to sentence boundaries) and telop fixes, each with a reason. You can add a wish (e.g. less small talk). Each suggestion shows its reason, and only those you "Apply" are reflected. Suggestions removed by the checks can be reviewed with their reasons. On plans whose ranges cannot be deleted, only telop fixes are suggested. Needs a transcript and an AI connection |
| Automatic checks | Left of the captions and transitions panel, or above it on narrower screens. Immediate plan QA, not final loudness/resolution. Findings are also marked on the timeline; pressing a marker or a finding's time selects that item on the timeline |
| Approve/revoke check review | Save/revoke review record/time |
| Bulk check approval | Approve performed checks and all captions, cards and ticker items, including disabled items; refresh existing candidate approval. Excludes unrun checks |
| Approve and export this content | Single video; approve current then export (size follows the output orientation) |
| Approve only and return to the list | Single video; save approval, back to candidate list |

With two or more videos in the same pattern, you can switch videos beside the heading and use these **Approval and export** actions:

| Component | Meaning/action |
|---|---|
| ‹ Previous / Video i / N selector / Next › | Switch within pattern; options show review state |
| Approve/next (name) | Approve current; next unapproved, wrapping |
| Approve and export from the list | When all others approved; approve and return to the candidate list, then export with **Export approved videos** |
| Approve and return to the list | Approve, back to candidate list to inspect progress |
| Export only this video now | Approve/export without list |

Already-current approvals are not duplicated. Hard failures disable the buttons for approving a candidate and proceeding or exporting.

Individual check approval records review. Bulk approval actually approves captions, cards and ticker items, so inspect their content and sources first; it does not newly approve an unapproved candidate. Other failures, warnings and export constraints remain. Content approval can invalidate the preview. Records persist across reload, but edits or changed results require reapproval.

Series boundaries cannot change here. Transcript UI currently replans, potentially producing a series restriction error. Correct series subtitles in caption rows; for underlying transcript correction, use a short workflow and inspect [API restrictions](configuration-api.md#editing-operations).

Below the timeline, **Audio & BGM**, **Automatic checks**, and **Captions & scene changes** have equal widths (they stack on narrow screens). The chevron at the right of each heading points down when expanded and right when collapsed. Click a heading or use Tab and Enter/Space to collapse or expand just that panel. Collapsing a panel does not change your edits.

![Review: three panels below the timeline](images/screen-review-panels.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Audio & BGM heading | Collapse or expand the audio panel |
| 2 | BGM | None / per scene / this track throughout |
| 3 | Sound effects | Turn sound effects on or off |
| 4 | Fix transcript | Correct misrecognized words and rebuild captions (timing unchanged) |
| 5 | Range adjustment (by sentence) | Move start/end one sentence earlier or later |
| 6 | Cut list (video/speed) | Check the source, length, speed and framing of each cut |
| 7 | Automatic checks heading | Collapse or expand the checks panel |
| 8 | Approve all | Approve completed checks and all captions, cards and news items at once (read them first) |
| 9 | Whether fixes are needed | None are needed in this image. **Auto-repair with Copilot** appears when there are applicable findings; without an AI connection it only applies rule-based fixes |
| 10 | Passed / not run | Open to see passed checks and items checked at export |
| 11 | Captions & scene changes heading | Collapse or expand the captions and transitions panel |

### Caption table

![Caption table](images/screen-telops.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Type switches | Show or hide captions, emphasis, headings and other types at once |
| 2 | Table header | Approval/visibility, type, time, text, length, speed |
| 3 | Row switch | Show or hide that row (disabled rows are dimmed) |
| 4 | Start/end | Adjust display start and end in seconds. The time link above jumps there |
| 5 | Text | Edit the text. When focus leaves, the change is saved and automatic checks rerun without resetting the scroll position |
| 6 | Source utterance | Choose the utterance an emphasis or heading is based on |
| 7 | Find and replace | Search telop, card and ticker text; move between matches or replace them |

| Field/control | Meaning |
|---|---|
| Type | Subtitle=speech, emphasis=key words, hook=opening draw, heading=topic, reaction=commentary, onomatopoeia=sound text, counter=numbers |
| Time | Final-video seconds, including inserts |
| Text | Edit; blur saves. 40-character input cap does not imply readability/safe placement |
| Length | Full-width equivalent (half-width about 0.5); width guide |
| Speed | Full-width chars/second; excessive unreadable |
| Row switch | Individual enable/disable, disabled faint |
| Type switch | Bulk show/hide |
| Approval | Review unapproved AI text; reactions need explicit approval |
| Find and replace | Enter text in **Find** to see the match count (case-insensitive by default). **Previous** and **Next** select matches in order; **Replace** changes the selected match and **Replace all** changes all targets. Search is literal text, not a regular expression. Replacements exceeding a field's character limit are skipped and counted |

Restoring masked terms/numbers/names manually may fail QA. Prioritize readable faithful content, not merely clearing warnings.

### AI analysis

**AI analysis (review and edit everything)**, below the caption table, gathers what AI decided that you can change: scene order and transitions, program name and proper nouns, sound effects and more. With an AI connection, **Optimize with Copilot** in each section lets AI review that item and applies only fixes that add no unspoken words and do not worsen automatic checks. **Undo** reverts the result. Without AI, only rule-fixable items are fixed.

![Review: AI analysis](images/screen-review-ai.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | AI analysis | Everything AI decided that you can change, in one place |
| 2 | Optimize everything with Copilot | AI reviews each item and applies only fixes that do not worsen automatic checks (undo available). Without an LLM, only rule-fixable items |
| 3 | Scenes and transitions | The scenes AI chose; click a time to jump there |
| 4 | Transition | Cut only / crossfade (up to 1 s) |
| 5 | Program name and proper nouns | Words that must not be split by caption line breaks |
| 6 | Proper nouns (one per line) | Add or remove words |
| 7 | Sound effects | Change the volume of, or delete, the sound effects AI placed |

## 6. Deliverables

Step bar “4 Deliverables”. View-only screen for exported videos and files; **it never starts an export** (no approve button, export checkbox or batch export). Approve and export in Review & edit.

### Deliverables list

Open via **View deliverables** in the candidate list or from the export progress screen (`#/job/{id}/exports`; heading “Deliverables (N videos)”). Play or save finished videos without waiting for the others. Later results appear on the same screen without interrupting playback. Reopens here after app restart. **Back to the Review & edit list** returns to the candidate list.

![Step 4 Deliverables: deliverables list](images/screen-deliverables.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Back to the review list | Return to the candidate list |
| 2 | Review progress | Approved and exported counts |
| 3 | Review the next unapproved | Open the review screen of an unapproved video |
| 4 | Per-video status | Exported, not reviewed, etc. Click a name to review it |
| 5 | Approval status | Display only (approve in Review & edit) |
| 6 | Review & edit | Open that video's review screen |
| 7 | Exported video | Final video, location, post text and other deliverables |
| 8 | Not yet exported | Shows a prompt to approve and export it in Review & edit |

| Component | Meaning |
|---|---|
| Review progress | Approved/exported counts, unapproved links |
| Video rows | Name/title/duration/QA/Review & edit button/approval state |
| Approval state | Shows approved/unapproved/modified after approval only; approve or revoke in Review & edit |
| Not-yet-exported video | Shows “Not exported yet. Approve and export it in Review & edit.” with a link to Review & edit |
| Progress/open exported | Per-video export state (queued/exporting progress) and completion screen |
| Final video/location | Automatically shows final player per completed video; play/seek/safe guides/absolute path/copy/**Open folder** |
| Posting copy | Saved read-only YouTube/Viva Engage/chapters, individual Copy. Missing: **Create posting text**; opening list alone does not generate |
| Other artifacts/previews | Expand per-file paths/Open/Save. Image previews; SRT/ASS/Markdown/JSON text **Preview contents**, first 65,536 chars plus full link |
| Viva Engage image (if configured) | Preview/save a 1000×200 px image separate from the thumbnail. The generation prompt and original post are saved as JSON too. Recreating the post also regenerates the image, which incurs extra charges |

Previous final remains inspectable during re-export. Edit-invalidated results are not shown as current. Missing/play/copy/folder failures show per video; select text + Ctrl+C if copy fails. After moving/deleting files, **Reload artifacts**.

### Export progress and completion

![Completion/files](images/screen-export.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Back links | Back to the review list / deliverables list |
| 2 | Automatic checks | Hard-constraint passes for the final file (measured with ffprobe/loudnorm) |
| 3 | Final video | Play at final quality (safe area can be shown) |
| 4 | Video file location | Absolute path of the final file (greyed out in the image) |
| 5 | Copy path | Copy the path to the clipboard |
| 6 | Open folder | Open Explorer with the final file selected |
| 7 | YouTube description | Copy for pasting with "Copy" (up to 5,000 characters) |
| 8 | Viva Engage post | Internal post text (up to 10,000 characters) |
| 9 | Make another version | Regenerate the post text |
| 10 | Other deliverables | Open, save or preview captions (SRT/ASS), thumbnails, JSON and more |
| 11 | Reload deliverables | Recheck after moving or deleting files |

Opened from **Approve and export this content**, **Export only this video now** or **Open exported video** (`#/render/{id}`; step bar shows “4 Deliverables”). While exporting or queued, **Pause** / **Resume** / **Cancel** are also available (the same actions are under **Running jobs** at the top of the page). On cancel/failure/stale, **Back to review & edit** returns to the review screen. While exporting: composition, loudness, QA, related-file creation. Afterwards:

| Component | Meaning |
|---|---|
| Back to the Review & edit list / Deliverables list | Return to reviewing/exporting other same-pattern videos, or to the deliverables list |
| Hard-pass count | Plan/final results; row count differs from distinct IDs |
| Final video | Review at final quality |
| Location/copy/open folder | Absolute path, copy, select completed file in Explorer; messages on failure |
| Other exported files (N) and previews | Expand to list MP4, captions (SRT/ASS), edit plan/metadata (JSON), post text, thumbnail candidates 1–3 and more. **Open**/**Save** per row; images preview inline, text via “Preview contents”. Choose a thumbnail yourself and set it on the platform |
| Posting text (copy/paste) | Shared read-only snippets: YouTube ≤5,000 chars, Viva Engage ≤10,000, chapters `00:00 Title`. Counts, red over limit. Copy; revise at destination. Generate if absent; Create another proposal. Yellow rejected-word/reason warnings; chapter omission reason replaces chapter field |
| Automatic checks (QA) | Bottom of the page: each check's ID, result, measurement, criterion and stage (`plan` / `final`) |

## 7. Settings

![Settings](images/screen-settings.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Transmission notice | What is sent where (audio still goes to transcription without an LLM) |
| 2 | AI selection mode | Microsoft Foundry / GitHub Copilot / no LLM. Applied immediately |
| 3 | Microsoft Foundry | Authentication, endpoint and deployment names. Save with "Test and save" |
| 4 | GitHub Copilot | Sign-in, model, reasoning effort and context size |
| 5 | Project storage | Scroll down for storage, help display and environment info (next image) |
| 6 | Close | Close the dialog (not a save button) |

| Component | Meaning/caution |
|---|---|
| Foundry/Copilot/no LLM | Highlight selection; immediate server change. Close is not Save |
| Unavailable | Missing endpoint/CLI, forced no-LLM startup |
| AI connections | Azure uses **a single Microsoft Foundry connection**, and subtitles (Azure Speech) use the same resource. Choose the authentication method (Microsoft Entra ID / API key) and specify the endpoint and deployment names. GitHub Copilot: sign-in, model, reasoning effort, context size (reasoning effort and context size become available after you choose a model). **Test connection** does not save; **Test and save** tests again and persists only on success. As the subtitle test, one second of synthesized silence is sent; if transcription fails, nothing can be saved. Required even in LLM-disabled mode. Keys/tokens use Windows DPAPI and are never returned; unsupported OSes refuse secret storage. **Choose from Azure** lists the resources and deployments available to the signed-in Entra ID identity and fills the boxes (saving still requires a test). Until configured, the top of the screen shows `Transcription: None`. See [Azure access](azure-access.md) |
| Unapplied input (drafts) | Foundry/Copilot and save-location input is auto-saved as a draft in the local DB about 0.5 s after each change and on Close/page exit, and is restored after reopening the dialog or restarting the app, with "Restored your unsaved input from a draft (time)" (for the save location: "Restored input you had not applied from a draft…") and **Discard draft**. Drafts are never used for connections (only settings saved after a passing test and an applied location change are used), and keys/tokens are never put in drafts (only **Test and save** stores them, DPAPI-encrypted). A successful save, forget or location change removes that draft, as does returning to the saved values |
| Dialog width, folder picker | Width is 65% of the window, at least 600px and at most 1140px (never wider than the window minus 32px). Basis: Fluent 2's 600px default dialog width, Bootstrap's 1140px XL width, and WCAG 1.4.8 line length (80 characters, about 40 for CJK); explanatory text is capped at 40em. 1280px window → 832px (65%); 1920px → 1140px cap (59%). The **Choose folder** dialog opens in front of other windows with a purpose-specific title |
| Destinations | Audio/text/authentication; no LLM ≠ no ASR |
| Current storage/count | New-project location, existing count |
| New storage/choose folder | Not DB/cache DataDir |
| Move everything/do not move | Includes root files in current storage / only new projects at new location |
| Review details | Sizes/space/items/problems; no move yet |
| Apply after review | Actually changes; refuses busy/collisions |
| Background running and start at sign-in | VideoCreator keeps running in the notification area after you close the browser (to quit, right-click its icon and choose Quit). "Start when I sign in to Windows" (off by default) makes it wait in the notification area without opening the browser and restart interrupted exports. "Log folder:" is also shown |
| FFmpeg/missing filters/CLI/pattern count | Diagnostics; mask personal CLI paths before sharing |
| Close | Closes dialog |

AI choice and connection settings persist in `DataDir/ai-settings.json` across restart, overriding startup configuration. Removing a saved connection restores its startup configuration. UI storage location settings persist in DB and take precedence. Do not manually move folders back after relocation; see [recovery cautions](troubleshooting.md#storage-and-backups).

![Lower settings: storage/diagnostics, personal paths masked](images/screen-settings-storage.svg)

What each numbered callout does:

| No. | Where | What you can do |
|---|---|---|
| 1 | Current location | Where new projects are stored and how many exist (greyed out in the image) |
| 2 | Check projects in the location | List projects in the folder and restore them by merging or overwriting |
| 3 | New location | Type the folder path to use |
| 4 | Choose folder… | Open the folder picker |
| 5 | Move / don't move | Whether existing projects and files move to the new location |
| 6 | Review | Check size, free space and issues (nothing changes yet) |
| 7 | Show button tips | Show a tip when you hover or move with the keyboard |
| 8 | Show the tour on first launch | When off, the tour never appears, even if unseen |
| 9 | Replay the tour | Show the guided tour of the screens again |
| 10 | Environment | Version, build, FFmpeg, missing filters, Copilot CLI and pattern count (hide personal paths before sharing) |
| 11 | Background running and start at sign-in | Configure app startup at Windows sign-in (off by default) and see the log folder |
---

