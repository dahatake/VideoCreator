import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';
import axe from 'axe-core';

const root = path.resolve(fileURLToPath(new URL('../src/VideoCreator.App/wwwroot/', import.meta.url)));
const preset = JSON.parse(await fs.readFile(new URL('../presets/P4.json', import.meta.url), 'utf8'));
const secondPreset = JSON.parse(await fs.readFile(new URL('../presets/P6.json', import.meta.url), 'utf8'));
const shortPreset = JSON.parse(await fs.readFile(new URL('../presets/P12.json', import.meta.url), 'utf8'));
const project = { id: 'p-trim', name: 'Trim fixture', directory: 'C:\\Videos\\fixture', language: 'ja-JP', generation_settings: {} };
const asset = { id: 'a-main', path: 'C:\\Videos\\talk.mp4', media: { duration: 20, width: 1920, height: 1080, fps: 30, audio_channels: 1, video_codec: 'h264' }, role: 'main', warnings: [] };
const analysis = { asset_id: asset.id, duration: 20, suggested: { t0: 2.75, t1: 15.5 }, automatic: { t0: 1.75, t1: 17.5 }, first_speech: '最初の発話。', last_speech: '結論。', notes: [], sound_before: 0, sound_after: 2 };
const writes = [], errors = [];
let assets = [asset], rights = [{ asset_id: asset.id }], failSettingsSave = false;
let brandKit = { registered: false, opening: null, closing: null };
let analyzeCount = 0, slowResolve;
let sceneReply = { time: 5 }, sceneFailure = false, sceneWait = null, frameWait = null;
const detected = [{ x: .14, y: .18, width: .24, height: .6 }, { x: .60, y: .18, width: .16, height: .6 }, { x: .77, y: .18, width: .16, height: .6 }];
let regionReply = { regions: detected };
let clarityRuntime = { device: 'cuda', arch: 'arm64' };
const json = (res, value, status = 200) => { res.writeHead(status, { 'Content-Type': 'application/json' }); res.end(JSON.stringify(value)); };
const server = createServer(async (req, res) => {
  const url = new URL(req.url, 'http://fixture');
  if (url.pathname.startsWith('/api/')) {
    if (url.pathname === '/api/assets/a-main/frame') {
      if (frameWait) { const wait = frameWait; frameWait = null; await wait; }
      res.writeHead(200, { 'Content-Type': 'image/svg+xml', 'Cache-Control': 'no-store' });
      if (url.searchParams.get('t') === '2')
        return res.end('<svg xmlns="http://www.w3.org/2000/svg" width="480" height="270"><path fill="black" d="M0 0h480v270H0z"/><path fill="blue" d="M104 70h40v80h-40z"/><path fill="lime" d="M310 70h32v80h-32z"/><path fill="red" d="M393 70h30v80h-30z"/></svg>');
      const left = Number(url.searchParams.get('t')) >= 5 ? 'blue' : 'black';
      return res.end(`<svg xmlns="http://www.w3.org/2000/svg" width="480" height="270"><path fill="${left}" d="M0 0h240v270H0z"/><path fill="red" d="M240 0h240v270H240z"/></svg>`);
    }
    let body = {};
    if (req.method !== 'GET') {
      let raw = ''; for await (const chunk of req) raw += chunk;
      body = raw ? JSON.parse(raw) : {};
      writes.push({ path: url.pathname, body });
    }
    if (url.pathname === '/api/assets/a-main/speaker-scene') {
      if (sceneWait) { const wait = sceneWait; sceneWait = null; await wait; }
      if (sceneFailure) return json(res, { error: { code: 'E-FACE-MODEL', message: '顔検出モデルがありません。設定またはツールを確認してください。' } }, 503);
      return json(res, sceneReply);
    }
    if (url.pathname === '/api/assets/a-main/speaker-regions')
      return json(res, url.searchParams.get('t') === '2' ? regionReply : { regions: [] });
    if (url.pathname === '/api/assets/a-main/speaker-people') return json(res, { people: [], cast: 0, time: null });
    if (url.pathname.endsWith('/body-trim/analyze')) {
      analyzeCount++;
      if (slowResolve) { const wait = slowResolve; slowResolve = null; await wait; }
      return json(res, analysis);
    }
    if (url.pathname.endsWith('/body-trim')) {
      project.body_trim = body.mode === 'off' ? null : {
        asset_id: asset.id, mode: body.mode,
        start: body.mode === 'auto' ? analysis.automatic.t0 : body.start,
        end: body.mode === 'auto' ? analysis.automatic.t1 : body.end,
      };
      return json(res, { body_trim: project.body_trim });
    }
    if (url.pathname.endsWith('/generation-settings')) {
      if (failSettingsSave) return json(res, { error: { message: 'Fixture save failure' } }, 500);
      project.generation_settings = body; return json(res, body);
    }
    if (url.pathname.endsWith('/jobs')) return json(res, { job_id: 'j-scope' });
    const fixtures = {
      '/api/health': { version: 'test', presets: 1, llm_provider: 'none', asr: 'none', local_only: true },
      '/api/settings': { local_only: true, llm_provider: 'none', asr_configured: false, transmission: { llm_disabled: true } },
      '/api/projects': [],
      '/api/projects/p-trim': { project, assets, rights, rights_statement: '', jobs: [], resume_state: { step: 'project' } },
      '/api/projects/p-trim/estimate': { duration: 20, clarity: { ...clarityRuntime, seconds: 355, measured: true, setup_pending: true },
        scopes: ['economy', 'balanced', 'full'].map((scope, i) => ({ scope, share: 1, cost: { estimated_jpy: i + 1, asr_minutes: 0 } })) },
      '/api/presets': [preset, secondPreset, shortPreset],
      '/api/bgm': [], '/api/bgm/shared': [],
      '/api/brandkit': brandKit,
      '/api/projects/p-trim/layouts': [{ preset_id: 'P4', planner: 'single', width: 1920, height: 1080, captions: null, issues: [], face_basis: '',
        beats: [{ kind: 'single', sec: 3, speaker: 0, boxes: [{ slot: 'main', asset_id: 'a-main', shape: 'rect', x: 0, y: 0, w: 1920, h: 1080, backdrop: false }] }],
        scene_card: { x: 84, y: 281, width: 826, padding: 27, radius: 27, title_font: 68, label_font: 40 } }],
      '/api/projects/p-trim/patterns': [],
    };
    return json(res, fixtures[url.pathname] ?? {});
  }
  try {
    const file = path.resolve(root, url.pathname === '/' ? 'index.html' : decodeURIComponent(url.pathname.slice(1)));
    if (!file.startsWith(root + path.sep) && file !== path.join(root, 'index.html')) { res.writeHead(403); return res.end(); }
    const data = await fs.readFile(file);
    res.writeHead(200, { 'Content-Type': { '.js': 'text/javascript', '.css': 'text/css', '.html': 'text/html', '.svg': 'image/svg+xml' }[path.extname(file)] ?? 'application/octet-stream' });
    res.end(data);
  } catch { res.writeHead(404); res.end(); }
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const browser = await chromium.launch({ channel: 'msedge', headless: true });
try {
  const page = await browser.newPage({ viewport: { width: 1540, height: 1100 } });
  page.on('pageerror', e => errors.push(e.message));
  await page.addInitScript(() => localStorage.setItem('vc.help.tourSeen', '1'));
  const base = `http://127.0.0.1:${server.address().port}`;
  await page.goto(`${base}/#/p/p-trim`);
  try { await page.locator('#trim-title').waitFor(); }
  catch (e) {
    console.error('UI errors:', errors, 'page:', await page.locator('main').innerText(), 'writes:', writes);
    throw e;
  }

  const peopleFocus = page.locator('#peopleFocus');
  assert.equal(await peopleFocus.evaluate(el => el.checked), false, 'people framing is off by default');
  const focusSaved = value => page.waitForResponse(r => r.url().endsWith('/generation-settings')
    && r.request().method() === 'PUT' && r.request().postDataJSON()?.people_focus === value && r.ok());
  let savedFocus = focusSaved(true);
  await peopleFocus.press('Space');
  await savedFocus;
  assert.equal(project.generation_settings.people_focus, true);
  await page.reload();
  await peopleFocus.waitFor();
  assert.equal(await peopleFocus.evaluate(el => el.checked), true, 'people framing survives reload');
  savedFocus = focusSaved(false);
  await peopleFocus.press('Space');
  await savedFocus;

  const clarity = page.locator('#speechClarity');
  const clarityEstimate = page.locator('#clarityEstimate');
  assert.equal(await clarityEstimate.getAttribute('hidden'), '');
  const clarityGroup = page.locator('[data-group="clarity"]');
  await clarityGroup.evaluate(el => { el.open = true; });
  const claritySaved = value => page.waitForResponse(r => r.url().endsWith('/generation-settings')
    && r.request().method() === 'PUT' && r.request().postDataJSON()?.speech_clarity === value && r.ok());
  let savedClarity = claritySaved(true);
  await clarity.press('Space');
  await savedClarity;
  assert.match(await clarityEstimate.textContent(), /GPU \(CUDA\) \(ARM64\) で約 6 分.*初回の取得・セットアップ時間は含みません/);
  clarityRuntime = { device: 'cpu', arch: 'amd64', emulated: true };
  await page.reload();
  await clarityGroup.evaluate(el => { el.open = true; });
  await clarityEstimate.waitFor();
  assert.match(await clarityEstimate.textContent(), /CPU（x64 互換実行） で約 6 分/);
  savedClarity = claritySaved(false);
  await clarity.press('Space');
  await savedClarity;
  assert.equal(await clarityEstimate.getAttribute('hidden'), '');
  await clarityGroup.evaluate(el => { el.open = false; });

  const thirdStep = page.locator('#steps .step').nth(1);
  assert.equal(await thirdStep.textContent(), '2自動編集の分析');
  await page.setViewportSize({ width: 375, height: 800 });
  await thirdStep.scrollIntoViewIfNeeded();
  const stepBox = await thirdStep.boundingBox(), barBox = await page.locator('#steps').boundingBox();
  assert.ok(stepBox.x >= barBox.x && stepBox.x + stepBox.width <= barBox.x + barBox.width, 'analysis step is fully visible when scrolled into view');
  await page.setViewportSize({ width: 1540, height: 1100 });

  const packGroup = page.locator('[data-group="pack"]');
  const speakerGroup = page.locator('[data-group="speaker"]');
  assert.equal(await speakerGroup.locator('summary h3').textContent(), '登壇者紹介');
  assert.equal(await speakerGroup.evaluate(el => {
    const pack = document.querySelector('[data-group="pack"]');
    return el.parentElement === pack.parentElement && !!(el.compareDocumentPosition(pack) & Node.DOCUMENT_POSITION_FOLLOWING);
  }), true, 'speaker introductions are a sibling of packaging, placed before it');
  assert.equal(await packGroup.locator('#speakerIntroduction').count(), 0);
  assert.equal(await speakerGroup.locator('#speakerIntroduction').count(), 1);
  assert.equal(await packGroup.evaluate(el => el.open), false);
  assert.equal(await speakerGroup.evaluate(el => el.open), false);
  assert.equal(await page.locator('#sum-speaker').textContent(), 'オフ');
  await packGroup.locator('summary').first().click();
  await speakerGroup.locator('summary').evaluate(el => el.scrollIntoView({ block: 'center' }));
  const speakerHeading = await speakerGroup.locator('summary').boundingBox();
  const packHeading = await packGroup.locator('summary').first().boundingBox();
  const settingsViewport = await page.locator('[data-panel="settings"] .col-body').boundingBox();
  assert.ok(speakerHeading.y >= settingsViewport.y && packHeading.y + packHeading.height <= settingsViewport.y + settingsViewport.height,
    'both headings remain visible together when packaging is expanded');
  const sceneDescriptions = page.locator('#sceneDescriptionsSw');
  assert.equal(await sceneDescriptions.evaluate(el => el.checked), false);
  assert.equal(await page.locator('#programNameRow').isHidden(), true);
  assert.equal(await page.locator('#layoutPreview .lp-scene-card').count(), 0);
  await sceneDescriptions.focus();
  await page.keyboard.press('Space');
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  assert.equal(project.generation_settings.scene_descriptions, true);
  const card = page.locator('#layoutPreview svg.lp-large .lp-scene-card > rect').first();
  assert.equal(await card.getAttribute('rx'), '27');
  assert.equal(await card.getAttribute('fill-opacity'), '0.72');
  assert.equal(await page.locator('#layoutPreview svg.lp-large .lp-beat > rect').first().getAttribute('width'), '1920');
  await page.locator('#programName').fill('  Hubらじお ');
  await page.waitForFunction(() => document.querySelector('#layoutPreview svg.lp-large .lp-program')?.textContent === '01  /  Hubらじお');
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  await page.waitForFunction(() => document.querySelector('#sum-pack')?.textContent.includes('Hubらじお'));
  assert.equal(project.generation_settings.program_name, 'Hubらじお');
  if (process.env.VC_STRIP_SHOT) await page.locator('#layoutPreview').screenshot({ path: process.env.VC_STRIP_SHOT });
  const agenda = page.locator('#todayAgendaSw');
  assert.equal(await agenda.evaluate(el => el.checked), false);
  await agenda.focus();
  await page.keyboard.press('Space');
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  assert.equal(project.generation_settings.today_agenda, true);
  const recap = page.locator('#chapterRecapSw');
  assert.equal(await recap.evaluate(el => el.checked), false, 'chapter recaps are off by default');
  assert.match(await page.locator('#chapterRecapHelp').textContent(), /その章で話した内容だけ/);
  await recap.focus();
  await page.keyboard.press('Space');
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  assert.equal(project.generation_settings.chapter_recap, true);
  await page.reload();
  await sceneDescriptions.waitFor();
  assert.equal(await sceneDescriptions.evaluate(el => el.checked), true);
  assert.equal(await agenda.evaluate(el => el.checked), true);
  assert.equal(await recap.evaluate(el => el.checked), true);
  await page.waitForFunction(() => document.querySelector('#sum-pack')?.textContent.includes('上部のシーン説明'));
  await page.waitForFunction(() => document.querySelector('#sum-pack')?.textContent.includes('章のまとめ あり'));

  assert.equal(await speakerGroup.evaluate(el => el.open), false, 'opening packaging does not open the speaker section');
  await packGroup.locator('summary').first().click();
  await speakerGroup.locator('summary').focus();
  await page.keyboard.press('Enter');
  assert.equal(await speakerGroup.evaluate(el => el.open), true, 'the speaker section is keyboard operable');
  assert.equal(await packGroup.evaluate(el => el.open), false);
  await page.locator('#speakerEnabled').check();
  await page.locator('#speakerAdd').click();
  const person = index => page.locator(`[data-person="${index}"]`);
  await person(0).locator('[data-key="name"]').fill('左の氏名');
  await person(0).locator('[data-key="title"]').fill('左の肩書');
  await page.locator('#speakerAdd').click();
  await person(1).locator('[data-key="name"]').fill('右の氏名');
  await person(1).locator('[data-key="title"]').fill('右の肩書');
  await person(1).locator('[data-key="title"]').blur();
  assert.equal(await page.locator('#sum-speaker').textContent(), '登壇者紹介 2人');
  await page.waitForFunction(() => document.querySelector('#speakerSearchMsg')?.textContent.includes('候補：5秒') &&
    document.querySelector('#speakerUseScene') && !document.querySelector('#speakerUseScene').disabled);
  assert.equal(await page.locator('#speakerTime').inputValue(), '0', 'a suggestion never silently changes the selected time');
  assert.equal(project.generation_settings.speaker_introduction.source_t, 0);
  assert.equal(new URL(await page.locator('#speakerSuggestionFrame').getAttribute('src'), base).searchParams.get('t'), '5');
  assert.deepEqual(writes.filter(w => w.path.endsWith('/speaker-scene')).at(-1).body.regions,
    [{ x: 0, y: 0, width: .5, height: 1 }, { x: .5, y: 0, width: .5, height: 1 }]);
  await page.locator('#speakerUseScene').click();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  await page.waitForFunction(() => document.querySelector('#speakerSourceFrame')?.getContext('2d').getImageData(120, 135, 1, 1).data[2] > 200);
  assert.equal(await page.locator('#speakerTime').inputValue(), '5');
  assert.equal(project.generation_settings.speaker_introduction.source_t, 5);
  assert.equal(project.generation_settings.speaker_introduction.people[0].name, '左の氏名');
  const searchCount = writes.filter(w => w.path.endsWith('/speaker-scene')).length;
  await page.reload();
  await person(1).waitFor();
  assert.equal(await speakerGroup.evaluate(el => el.open), true, 'the speaker section remains open after reload');
  assert.equal(await packGroup.evaluate(el => el.open), false, 'packaging stays closed independently after reload');
  assert.equal(await page.locator('#speakerTime').inputValue(), '5', 'the selected scene survives reopening');
  await page.waitForTimeout(400);
  assert.equal(writes.filter(w => w.path.endsWith('/speaker-scene')).length, searchCount, 'a saved nonzero time is not automatically replaced');

  await page.locator('#speakerTime').fill('0');
  await page.locator('#speakerTime').blur();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  let releaseShortSearch;
  sceneWait = new Promise(resolve => { releaseShortSearch = resolve; });
  const searchBeforeShort = page.waitForRequest(req => req.url().endsWith('/speaker-scene'));
  await page.locator('#speakerFind').click();
  await searchBeforeShort;
  await page.locator('#shortMode fluent-radio[value="only"]').click();
  releaseShortSearch();
  await page.waitForFunction(() => document.querySelector('#speakerSearchMsg')?.textContent === '', null, { timeout: 3000 });
  assert.equal(await page.locator('#speakerSuggestion').isHidden(), true, 'switching to shorts cancels a speaker search');
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  const searchesInShortMode = writes.filter(w => w.path.endsWith('/speaker-scene')).length;
  await page.reload();
  await page.locator('#speakerEnabled').waitFor();
  await page.waitForTimeout(500);
  assert.equal(writes.filter(w => w.path.endsWith('/speaker-scene')).length, searchesInShortMode,
    'a disabled speaker section does not start automatic analysis after reload');
  await page.locator('#shortMode fluent-radio[value="off"]').click();
  await page.waitForFunction(() => document.querySelector('#speakerSearchMsg')?.textContent.includes('候補：5秒') &&
    document.querySelector('#speakerUseScene') && !document.querySelector('#speakerUseScene').disabled);
  await page.locator('#speakerUseScene').click();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));

  let releaseScene;
  sceneWait = new Promise(resolve => { releaseScene = resolve; });
  const searchBeforeClose = page.waitForRequest(req => req.url().endsWith('/speaker-scene'));
  await page.locator('#speakerFind').click();
  await searchBeforeClose;
  await packGroup.locator('summary').first().click();
  await packGroup.locator('summary').first().click();
  assert.match(await page.locator('#speakerSearchMsg').textContent(), /検索しています/, 'packaging does not cancel a speaker search');
  await speakerGroup.locator('summary').click();
  await page.waitForFunction(() => !document.querySelector('[data-group="speaker"]').open &&
    document.querySelector('#speakerSearchMsg').textContent === '');
  releaseScene();
  await page.waitForTimeout(200);
  assert.equal(await page.locator('#speakerSuggestion').evaluate(el => el.hidden), true, 'closing the speaker section cancels its search');
  assert.equal(await page.locator('#speakerTime').inputValue(), '5');
  await speakerGroup.locator('summary').click();

  await page.locator('#speakerLater').click();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  assert.equal(await page.locator('#speakerTime').inputValue(), '10');
  assert.equal(project.generation_settings.speaker_introduction.source_t, 10);
  sceneWait = new Promise(resolve => { releaseScene = resolve; });
  const waitingSearch = page.waitForRequest(req => req.url().endsWith('/speaker-scene'));
  await page.locator('#speakerFind').click();
  await waitingSearch;
  await page.locator('#speakerEarlier').click();
  releaseScene();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  assert.equal(await page.locator('#speakerTime').inputValue(), '5');
  assert.equal(await page.locator('#speakerSuggestion').isHidden(), true, 'an obsolete search cannot show or apply a candidate');
  assert.equal(project.generation_settings.speaker_introduction.source_t, 5);

  sceneReply = { time: null };
  await page.locator('#speakerFind').click();
  await page.waitForFunction(() => document.querySelector('#speakerSearchMsg')?.textContent.includes('見つけられませんでした'));
  assert.equal(await page.locator('#speakerTime').inputValue(), '5', 'no-match leaves the chosen time intact');
  sceneFailure = true;
  await page.locator('#speakerFind').click();
  await page.waitForFunction(() => document.querySelector('#speakerSearchMsg')?.textContent.includes('顔検出モデルがありません'));
  sceneFailure = false;
  sceneReply = { time: 0 };
  sceneWait = new Promise(resolve => { releaseScene = resolve; });
  const searchBeforeDurationEdit = page.waitForRequest(req => req.url().endsWith('/speaker-scene'));
  await page.locator('#speakerFind').click();
  await searchBeforeDurationEdit;
  await page.locator('#speakerDuration').fill('3');
  releaseScene();
  assert.equal(await page.locator('#speakerSuggestion').isHidden(), true, 'editing duration immediately cancels the old search');
  assert.equal(await page.locator('#speakerSearchMsg').innerText(), '');
  await page.locator('#speakerDuration').blur();

  await page.locator('#speakerLater').click();
  await page.waitForFunction(() => document.querySelector('#speakerTime')?.value === '10' &&
    document.querySelector('#speakerFrameMsg')?.textContent === '');
  let releaseFrame;
  frameWait = new Promise(resolve => { releaseFrame = resolve; });
  const oldFrameRequest = page.waitForRequest(req => req.url().includes('/frame?') && new URL(req.url()).searchParams.get('t') === '15');
  await page.locator('#speakerLater').click();
  await oldFrameRequest;
  await page.locator('#speakerTime').fill('19');
  await page.locator('#speakerTime').blur();
  assert.equal(await page.locator('#speakerTime').getAttribute('aria-invalid'), 'true');
  assert.match(await page.locator('#speakerFrameMsg').innerText(), /動画内で/);
  releaseFrame();
  await page.waitForTimeout(200);
  assert.match(await page.locator('#speakerFrameMsg').innerText(), /動画内で/, 'a late frame cannot clear an invalid-time error');
  assert.equal(await page.locator('#speakerSourceFrame').evaluate(el => el.getContext('2d').getImageData(120, 135, 1, 1).data[3]), 0,
    'the last valid frame is not shown as the invalid time');
  await page.locator('#speakerFrame').click();
  assert.match(await page.locator('#speakerFrameMsg').innerText(), /動画内で/, 'refresh must not display an old frame as the invalid time');
  assert.equal(project.generation_settings.speaker_introduction.source_t, 15, 'an out-of-range time is not saved');
  await page.locator('#speakerSeek').evaluate(el => {
    el.value = '2'; el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true }));
  });
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  assert.equal(await page.locator('#speakerTime').inputValue(), '2');
  assert.equal(project.generation_settings.speaker_introduction.source_t, 2, 'the slider selects and persists the visible frame');

  await page.locator('#speakerTime').fill('2');
  await page.locator('#speakerDuration').fill('3');
  await page.locator('#speakerFrame').click();
  await page.waitForFunction(() => document.querySelector('#speakerSourceFrame')?.width === 480 && !document.querySelector('#speakerCrop')?.hidden);
  assert.equal(await page.locator('#speakerCrop').getAttribute('width'), '640');
  await person(0).locator('[data-preview]').click();
  await page.locator('#speakerSourceFrame').scrollIntoViewIfNeeded();
  const sourceFrame = await page.locator('#speakerSourceFrame').boundingBox();
  await page.mouse.move(sourceFrame.x + sourceFrame.width * .1, sourceFrame.y + sourceFrame.height * .1);
  await page.mouse.down();
  await page.mouse.move(sourceFrame.x + sourceFrame.width * .45, sourceFrame.y + sourceFrame.height * .9, { steps: 4 });
  await page.mouse.up();
  await page.waitForFunction(() => Math.abs(Number(document.querySelector('[data-person="0"] [data-key="width"]')?.value) - 35) < .1);
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  assert.equal(project.generation_settings.speaker_introduction.people[1].name, '右の氏名');
  assert.ok(Math.abs(project.generation_settings.speaker_introduction.people[0].x - .1) < .001);
  assert.equal(project.generation_settings.speaker_introduction.source_t, 2);
  await page.reload();
  await person(1).waitFor();
  assert.equal(await person(0).locator('[data-key="name"]').inputValue(), '左の氏名');
  assert.equal(await person(1).locator('[data-key="title"]').inputValue(), '右の肩書');
  assert.equal(await page.locator('#speakerEnabled').isChecked(), true);
  if (process.env.VC_SPEAKER_SHOT) await page.locator('#speakerIntroduction').screenshot({ path: process.env.VC_SPEAKER_SHOT });
  await page.addScriptTag({ content: axe.source });
  const speakerViolations = await page.evaluate(async () => (await axe.run(document.querySelector('[data-group="speaker"]'), {
    runOnly: { type: 'rule', values: ['label', 'button-name', 'aria-valid-attr', 'aria-valid-attr-value'] },
  })).violations);
  assert.deepEqual(speakerViolations, [], 'speaker controls are labeled');
  assert.deepEqual(await page.evaluate(() => {
    const ids = [...document.querySelectorAll('[data-group="speaker"] [id]')].map(el => el.id);
    return ids.filter((id, i) => ids.indexOf(id) !== i);
  }), [], 'speaker controls have unique ids');
  assert.notEqual(await page.locator('#speakerDetectPeople').textContent(), await page.locator('#speakerDetect').textContent(),
    'people and region detection keep their own labels');
  await page.locator('#speakerDetectPeople').click();
  await page.waitForFunction(() => document.querySelector('#speakerDetectMsg')?.textContent.includes('映像から人物を検出できませんでした'));
  assert.equal(writes.at(-1).path, '/api/assets/a-main/speaker-people', 'people detection calls its own endpoint');
  assert.equal(await page.locator('#speakerRegionMsg').textContent(), '', 'people detection does not report as region detection');
  for (const [key, number] of Object.entries({ x: '0', y: '0', width: '50', height: '100' })) {
    const field = person(0).locator(`[data-key="${key}"]`);
    await field.fill(number);
    await field.blur();
  }
  await page.locator('#speakerAdd').click();
  assert.equal(await person(2).locator('[data-key="width"]').inputValue(), '33.333', 'adding a third default region does not leave a narrow strip');
  await person(2).locator('[data-key="name"]').fill('右端の氏名');
  await person(2).locator('[data-key="title"]').fill('右端の肩書');
  await person(2).locator('[data-key="title"]').blur();
  regionReply = { regions: detected.slice(0, 2) };
  await page.locator('#speakerDetect').click();
  await page.waitForFunction(() => document.querySelector('#speakerRegionMsg')?.textContent.includes('枠は変更していません'));
  assert.equal(await person(2).locator('[data-key="width"]').inputValue(), '33.333', 'fewer detections must not overwrite existing regions');
  regionReply = { regions: detected };
  await page.locator('#speakerDetect').click();
  await page.waitForFunction(() => document.querySelector('#speakerRegionMsg')?.textContent.includes('左から3人分の枠を設定しました'));
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  const savedPeople = project.generation_settings.speaker_introduction.people;
  assert.deepEqual(savedPeople.map(({ name, title, ...region }) => region), detected);
  assert.deepEqual(savedPeople.map(p => p.name), ['左の氏名', '右の氏名', '右端の氏名']);
  assert.equal(savedPeople[2].title, '右端の肩書');
  assert.equal(await page.locator('#speakerTime').inputValue(), '2', 'detecting crops keeps the selected time');
  await page.locator('#speakerCrop').waitFor();
  for (const [i, expected] of [[0, [0, 0, 255]], [1, [0, 255, 0]], [2, [255, 0, 0]]]) {
    await person(i).locator('[data-preview]').click();
    const rgb = await page.locator('#speakerCrop').evaluate(el => [...el.getContext('2d').getImageData(320, 170, 1, 1).data].slice(0, 3));
    assert.deepEqual(rgb, expected, `speaker ${i + 1} shows only its assigned position`);
  }
  await person(2).locator('[data-remove]').click();
  await person(1).locator('[data-remove]').click();
  assert.equal(await page.locator('[data-person]').count(), 1);
  await page.locator('#speakerEnabled').uncheck();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  assert.equal(project.generation_settings.speaker_introduction.enabled, false);
  assert.equal(await page.locator('#sum-speaker').textContent(), 'オフ');
  await speakerGroup.locator('summary').click();
  await packGroup.locator('summary').first().click();
  await page.waitForFunction(() => {
    const groups = JSON.parse(localStorage.getItem('vc.genGroups'));
    return groups.pack === true && groups.speaker === false;
  });
  await page.reload();
  await page.locator('#gen').waitFor();
  assert.equal(await packGroup.evaluate(el => el.open), true, 'packaging can remain open when the speaker section is closed');
  assert.equal(await speakerGroup.evaluate(el => el.open), false, 'the speaker section remains closed after reload');
  assert.equal(await page.locator('#sum-speaker').textContent(), 'オフ');

  const trimGroup = page.locator('[data-group="trim"]');
  const firstPattern = page.locator('#presets [role=checkbox][data-id="P4"]');
  const secondPattern = page.locator('#presets [role=checkbox][data-id="P6"]');
  await secondPattern.focus();
  await page.keyboard.press('Space');
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  assert.deepEqual(project.generation_settings.preset_ids, ['P4', 'P6']);
  assert.match(await page.locator('#costShort').innerText(), /合計ではありません/);
  await page.reload();
  await secondPattern.waitFor();
  assert.equal(await firstPattern.getAttribute('aria-checked'), 'true');
  assert.equal(await secondPattern.getAttribute('aria-checked'), 'true');
  await page.locator('#shortMode fluent-radio[value="with"]').click();
  await page.locator('#gen').click();
  await page.waitForURL('**/#/job/j-scope');
  assert.equal(writes.findLast(w => w.path.endsWith('/jobs')).body.options.scene_descriptions, true);
  assert.equal(writes.findLast(w => w.path.endsWith('/jobs')).body.options.program_name, 'Hubらじお');
  assert.equal(writes.findLast(w => w.path.endsWith('/jobs')).body.options.today_agenda, true);
  assert.equal(writes.findLast(w => w.path.endsWith('/jobs')).body.options.speaker_introduction.people[0].name, '左の氏名');
  assert.deepEqual(writes.filter(w => w.path.endsWith('/jobs')).at(-1).body.preset_ids, ['P4', 'P6', 'P12']);
  await page.goto(`${base}/#/p/p-trim`);
  await secondPattern.waitFor();
  await firstPattern.click();
  await secondPattern.click();
  await page.locator('#gen').click();
  assert.match(await page.locator('#genMsg').innerText(), /1つ以上/);
  assert.equal(writes.filter(w => w.path.endsWith('/jobs')).length, 1, 'empty selection does not start a job');
  await page.locator('#seriesSw').click();
  await page.waitForFunction(() => document.querySelector('#seriesSw').checked &&
    document.querySelector('#settingsSaveMsg').textContent.includes('保存しました'));
  await page.locator('#cardsSw').click();
  await page.locator('#tsukkomi').click();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg').textContent.includes('保存しました'));
  const beforeShortOnly = structuredClone(project.generation_settings);
  await page.locator('#shortMode fluent-radio[value="only"]').click();
  const unusedShortControls = [
    '#orientation', '#peopleFocus', '#seriesSw', '#partCount', '#partMin', '#speakerEnabled',
    '#openingSw', '#closingSw', '#cardsSw', '#tsukkomi', '#tsukkomiStyle',
    '#kitPath', '#kitBrowse', '#kitCardSec', '#kitRights', '#cardMake', '#cardSource', '#makeCards',
  ];
  const usableShortControls = [
    '#trim-start', '#trim-end', '#trim-analyze', '#trim-save', '#scopes', '#bgm', '#sfx',
    '#maskWords', '#bgmFile', '#useSharedBgm', '#sharedBgmFile',
    '#sceneDescriptionsSw', '#programName', '#todayAgendaSw', '#analysisReuse', '#gen',
  ];
  const checkShortSettings = async (count = 3) => {
    assert.equal(await page.locator('#shortSettingsNote').isVisible(), true);
    for (const selector of ['[data-group="output"]', '[data-group="series"]', '[data-group="speaker"]', '#shortBumpers', '#shortKit', '#shortCardImages']) {
      assert.equal(await page.locator(selector).evaluate(el => el.classList.contains('muted-box') && el.getAttribute('aria-disabled') === 'true' && !el.hidden), true,
        `${selector} is visibly unavailable, not hidden`);
    }
    for (const selector of unusedShortControls) {
      assert.equal(await page.locator(selector).evaluate(el => !!el.closest('[inert]')), true, `${selector} is inoperable in shorts-only mode`);
    }
    for (const selector of usableShortControls) {
      assert.equal(await page.locator(selector).evaluate(el => !!el.closest('[inert]')), false, `${selector} still works for shorts`);
    }
    assert.equal(await page.locator('#seriesSw').evaluate(el => el.disabled), true, 'the series switch is disabled');
    assert.equal(await page.locator('#partCount').isDisabled(), true, 'the series count is disabled');
    assert.equal(await page.locator('#shortCount').isEnabled(), true, 'the short count remains editable');
    assert.equal(await page.locator('#gen').innerText(), `候補を最大${count}本つくる`, 'the generate label reflects the short count, not the series count');
    assert.match(await page.locator('#seriesInfo').textContent(), /2\. パターンを選ぶ/);
    assert.match(await page.locator('#costShort').innerText(), /2\.0/, 'shorts use the selected scope, not the ignored full-series scope');
    assert.match(await page.locator('#sum-pack').textContent(), /場面転換カード ショートでは使用しません/);
    assert.match(await page.locator('#sum-pack').textContent(), /ツッコミ ショートでは使用しません/);
    assert.match(await page.locator('#sum-pack').textContent(), /上部のシーン説明 あり/);
    assert.match(await page.locator('#sum-pack').textContent(), /今日のテーマ あり/);
  };
  await checkShortSettings();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg').textContent.includes('保存しました'));
  assert.deepEqual(project.generation_settings, { ...beforeShortOnly, short: 'only' }, 'disabling controls keeps every setting value');
  await page.reload();
  await firstPattern.waitFor();
  await checkShortSettings();
  for (const count of [1, 30, 7]) {
    const savedCount = page.waitForResponse(r => r.url().endsWith('/generation-settings') &&
      r.request().method() === 'PUT' && r.request().postDataJSON().short_count === count && r.ok());
    await page.locator('#shortCount').fill(String(count));
    await savedCount;
    assert.equal(project.generation_settings.short_count, count);
    assert.equal(await page.locator('#gen').innerText(), `候補を最大${count}本つくる`);
  }
  const jobsBeforeInvalidCount = writes.filter(w => w.path.endsWith('/jobs')).length;
  for (const invalid of ['', '0', '31', '1.5']) {
    await page.locator('#shortCount').fill(invalid);
    assert.equal(await page.locator('#shortCount').getAttribute('aria-invalid'), 'true');
    assert.equal(await page.locator('#shortCountError').isVisible(), true);
    await page.locator('#gen').click();
    assert.match(await page.locator('#genMsg').innerText(), /1〜30/);
    assert.equal(writes.filter(w => w.path.endsWith('/jobs')).length, jobsBeforeInvalidCount, 'invalid counts cannot start a job');
  }
  await page.locator('#shortMode fluent-radio[value="off"]').click();
  assert.equal(await page.locator('#shortCountError').isHidden(), true, 'an unused short count does not block the normal mode');
  assert.equal(await page.locator('#genMsg').innerText(), '', 'the no-longer-applicable count warning is cleared');
  await page.locator('#shortMode fluent-radio[value="only"]').click();
  assert.equal(await page.locator('#shortCountError').isVisible(), true, 'the invalid count must be corrected when shorts are enabled');
  await page.locator('#shortCount').fill('7');
  assert.equal(await page.locator('#shortCountError').isHidden(), true);
  await packGroup.locator('summary').first().click();
  await page.locator('#cardsSw').click({ force: true });
  assert.equal(await page.locator('#cardsSw').evaluate(el => el.checked), beforeShortOnly.scene_cards, 'mouse input cannot toggle an inert Fluent switch');
  await page.locator('#cardsSw').evaluate(el => el.focus());
  assert.equal(await page.locator('#cardsSw').evaluate(el => el.matches(':focus-within')), false, 'keyboard focus cannot enter an ignored setting');
  const oldSfx = beforeShortOnly.sfx;
  if (!await page.locator('[data-group="sound"]').evaluate(el => el.open))
    await page.locator('[data-group="sound"] summary').first().click();
  await page.locator('#sfx').click();
  await page.waitForFunction(old => document.querySelector('#sfx').checked !== old &&
    document.querySelector('#settingsSaveMsg').textContent.includes('保存しました'), oldSfx);
  assert.equal(project.generation_settings.sfx, !oldSfx, 'usable settings still accept and save input');
  brandKit = { registered: true, opening: { path: 'Opening.mp4', width: 1080, height: 1920, duration: 2, needs: true }, closing: null };
  await page.reload();
  await firstPattern.waitFor();
  await checkShortSettings(7);
  assert.equal(await page.locator('#enhanceBtn').evaluate(el => el.disabled), true, 'unused bumper enhancement is disabled');
  for (const mode of ['with', 'off']) {
    await page.locator(`#shortMode fluent-radio[value="${mode}"]`).click();
    assert.equal(await page.locator('#shortSettingsNote').isHidden(), true);
    for (const selector of unusedShortControls) {
      assert.equal(await page.locator(selector).evaluate(el => !!el.closest('[inert]')), false, `${selector} is restored for ${mode}`);
    }
    assert.equal(await page.locator('#seriesSw').evaluate(el => el.checked), true);
    assert.equal(await page.locator('#partCount').isDisabled(), false);
    assert.equal(await page.locator('#partMin').isDisabled(), true, 'restoring keeps the series input dependency');
    assert.equal(await page.locator('#openingSw').evaluate(el => el.disabled), false, 'a registered bumper becomes operable again');
    assert.equal(await page.locator('#closingSw').evaluate(el => el.disabled), true, 'a missing bumper stays disabled');
    assert.equal(await page.locator('#enhanceBtn').evaluate(el => el.disabled), false, 'bumper enhancement is restored');
    assert.equal(await page.locator('#tsukkomiStyle').evaluate(el => !!el.disabled), false, 'the enabled quip style is restored');
    assert.match(await page.locator('#sum-pack').textContent(), /場面転換カード あり/, 'the saved packaging setting is shown again');
  }
  brandKit = { registered: false, opening: null, closing: null };
  await page.locator('#shortMode fluent-radio[value="only"]').click();
  await page.locator('#gen').click();
  await page.waitForURL('**/#/job/j-scope');
  const shortOnlyJob = writes.filter(w => w.path.endsWith('/jobs')).at(-1).body;
  assert.deepEqual(shortOnlyJob.preset_ids, ['P12']);
  assert.equal(shortOnlyJob.options.short_count, 7, 'the selected short count reaches the job');
  assert.equal(shortOnlyJob.options.parts, null, 'the saved series count is not submitted for shorts alone');
  assert.equal(shortOnlyJob.options.part_minutes, null);
  assert.equal(shortOnlyJob.options.tsukkomi, false, 'unused quips are not submitted for shorts alone');
  assert.equal(shortOnlyJob.options.speaker_introduction, null, 'unused speaker settings are not submitted for shorts alone');
  assert.equal(project.generation_settings.series, true, 'the series setting remains saved for other modes');
  assert.equal(project.generation_settings.tsukkomi, true, 'the quip setting remains saved for other modes');
  await page.goto(`${base}/#/p/p-trim`);
  await firstPattern.waitFor();
  await page.locator('#shortMode fluent-radio[value="off"]').click();
  if (!await packGroup.evaluate(el => el.open)) await packGroup.locator('summary').first().click();
  await page.locator('#tsukkomi').click();
  assert.equal(await page.locator('#tsukkomiStyle').evaluate(el => el.disabled), true, 'an off switch keeps its style disabled');
  await page.locator('#seriesSw').click();
  await firstPattern.click();
  writes.splice(0, writes.length);
  assert.equal(await trimGroup.evaluate(el => el.open), false, 'trim starts compact when unused');
  assert.match(await page.locator('#sum-trim').innerText(), /削除なし/);
  assert.equal(await page.locator('#orientation').isVisible(), true, 'existing settings remain visible');
  await trimGroup.locator('summary').click();
  await page.locator('#trim-analyze').waitFor();
  const panel = name => page.locator(`.step-col[data-panel="${name}"]`);
  const toggle = name => panel(name).locator('.step-toggle');
  const width = async name => (await panel(name).boundingBox()).width;
  assert.equal(await page.locator('#h-gen').innerText(), '3. 編集設定');
  assert.equal(await panel('source').locator('#trim-title').count(), 0, 'trim is no longer in media');
  assert.equal(await panel('settings').locator('#trim-title').count(), 1, 'trim is in editing settings');
  const originalWidths = Object.fromEntries(await Promise.all(
    ['source', 'pattern', 'settings'].map(async name => [name, await width(name)])));
  for (const name of ['source', 'pattern', 'settings']) {
    const other = name === 'source' ? 'pattern' : 'source';
    const button = toggle(name);
    assert.equal(await button.getAttribute('aria-expanded'), 'true');
    assert.ok(await button.getAttribute('aria-controls'));
    await button.click();
    assert.equal(await button.getAttribute('aria-expanded'), 'false');
    assert.equal(await panel(name).locator('.step-content').isVisible(), false);
    assert.ok(await width(name) <= 64, `${name} minimizes to a narrow strip`);
    assert.ok(await width(other) > originalWidths[other] + 50, `${other} gains workspace`);
    await button.click();
    assert.equal(await button.getAttribute('aria-expanded'), 'true');
    assert.equal(await panel(name).locator('.step-content').isVisible(), true);
  }
  for (const [first, second, remaining] of [
    ['source', 'settings', 'pattern'], ['pattern', 'settings', 'source'],
  ]) {
    await toggle(first).click();
    await toggle(second).click();
    assert.ok(await width(remaining) > originalWidths[remaining] + 150, `${remaining} expands when the others minimize`);
    await toggle(first).click();
    await toggle(second).click();
  }
  const settingsBody = panel('settings').locator('.col-body');
  await settingsBody.evaluate(el => { el.scrollTop = 500; });
  const scrollBefore = await settingsBody.evaluate(el => el.scrollTop);
  assert.ok(scrollBefore > 0, 'settings can scroll independently');
  await toggle('settings').click();
  await toggle('settings').click();
  assert.equal(await settingsBody.evaluate(el => el.scrollTop), scrollBefore, 'minimizing preserves the scroll position');
  await toggle('source').hover();
  await page.locator('#vc-tip:popover-open').waitFor();
  assert.match(await page.locator('#vc-tip').innerText(), /折りたた/);
  await page.mouse.move(0, 0);

  await page.locator('#trim-start').fill('4');
  await page.locator('#trim-end').fill('16');
  await trimGroup.locator('summary').click();
  assert.match(await page.locator('#sum-trim').innerText(), /未保存/);
  await page.locator('#presets [role=checkbox]').first().click();
  await page.locator('#presets [role=checkbox]').first().click();
  assert.match(await page.locator('#sum-trim').innerText(), /未保存/, 'other settings do not hide unsaved trim');
  await page.locator('#gen').click();
  assert.equal(await trimGroup.evaluate(el => el.open), true, 'generation reopens unsaved trim');
  await page.waitForFunction(() => document.activeElement?.id === 'trim-save');
  await toggle('source').click();
  await toggle('pattern').click();
  await page.setViewportSize({ width: 390, height: 900 });
  await speakerGroup.locator('summary').scrollIntoViewIfNeeded();
  const narrowSpeaker = await speakerGroup.locator('summary').boundingBox();
  assert.ok(narrowSpeaker.x >= 0 && narrowSpeaker.x + narrowSpeaker.width <= 390, 'the speaker heading fits on narrow screens');
  await page.locator('#trim-start').scrollIntoViewIfNeeded();
  const narrowInput = await page.locator('#trim-start').boundingBox();
  assert.ok(narrowInput.x >= 0 && narrowInput.x + narrowInput.width <= 390, 'settings remain reachable on narrow screens');
  for (const viewportWidth of [600, 900, 1540]) {
    await page.setViewportSize({ width: viewportWidth, height: 1100 });
    const box = await panel('settings').boundingBox();
    assert.ok(box.width > 390 && box.x + box.width <= viewportWidth, `settings fits and expands at ${viewportWidth}px`);
  }
  if (process.argv[2]) await page.screenshot({ path: process.argv[2] });
  await toggle('settings').focus();
  await page.keyboard.press('Space');
  assert.equal(await toggle('settings').getAttribute('aria-expanded'), 'false');
  assert.ok((await page.locator('#patterns').boundingBox()).y < 1100, 'minimizing all panels exposes the workspace below');
  if (process.argv[3]) await page.screenshot({ path: process.argv[3] });
  await page.keyboard.press('Enter');
  assert.equal(await toggle('settings').getAttribute('aria-expanded'), 'true');
  assert.equal(await page.locator('#trim-start').inputValue(), '4', 'minimizing preserves unsaved input');
  assert.equal(await page.locator('#trim-end').inputValue(), '16');
  await toggle('settings').click();
  await page.reload();
  await toggle('settings').waitFor();
  for (const name of ['source', 'pattern', 'settings']) {
    assert.equal(await toggle(name).getAttribute('aria-expanded'), 'false', `${name} remains minimized after reload`);
    await toggle(name).click();
  }
  await page.addScriptTag({ content: axe.source });
  const patternViolations = await page.evaluate(async () => (await axe.run(document.getElementById('presets'), {
    runOnly: { type: 'rule', values: ['aria-toggle-field-name', 'aria-valid-attr', 'aria-valid-attr-value', 'aria-allowed-attr'] },
  })).violations);
  assert.deepEqual(patternViolations, [], 'pattern checkboxes have valid accessible names and attributes');
  for (const id of ['h-src', 'h-pat', 'h-gen']) {
    const violations = await page.evaluate(async headingId => (await axe.run(document.getElementById(headingId), {
      runOnly: { type: 'rule', values: ['button-name', 'aria-valid-attr', 'aria-valid-attr-value', 'aria-allowed-attr'] },
    })).violations, id);
    assert.deepEqual(violations, [], `${id}: accessible toggle`);
  }
  failSettingsSave = true;
  await toggle('settings').click();
  await page.locator('#presets [role=checkbox]').first().click();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('Fixture save failure'));
  assert.equal(await toggle('settings').getAttribute('aria-expanded'), 'true', 'a failed settings save is visible');
  failSettingsSave = false;

  // Manual saving must analyze even when the user has not explicitly asked for suggestions yet.
  await page.locator('#trim-start').fill('4');
  await page.locator('#trim-end').fill('16');
  await page.locator('#trim-save').click();
  await page.waitForFunction(() => document.querySelector('#trim-message').textContent.includes('4〜16'));
  await trimGroup.locator('summary').click();
  assert.match(await page.locator('#sum-trim').innerText(), /4〜16/, 'closed trim shows its saved range');
  await trimGroup.locator('summary').click();
  assert.equal(analyzeCount, 1);
  assert.equal(project.body_trim.start, 4);
  assert.equal(project.body_trim.end, 16);
  assert.match(await page.locator('#trim-analysis').innerText(), /2.75.*15.5/);
  assert.match(await page.locator('#trim-analysis').innerText(), /最後の発話の後に2秒、途切れない音/);
  await page.locator('#trim-suggest').click();
  assert.equal(await page.locator('#trim-start').inputValue(), '2.75');
  assert.equal(await page.locator('#trim-end').inputValue(), '15.5');
  await page.locator('#gen').click();
  assert.match(await page.locator('#genMsg').innerText(), /未保存/);
  assert.ok(!writes.some(w => w.path.endsWith('/jobs')), 'unsaved edit points cannot accidentally generate the older range');
  await page.locator('#trim-auto').click();
  await page.waitForFunction(() => document.querySelector('#trim-message').textContent.includes('1.75〜17.5'));
  assert.equal(project.body_trim.mode, 'auto');
  await page.reload();
  await page.locator('#trim-analyze').waitFor();
  assert.equal(await page.locator('#trim-start').inputValue(), '1.75');
  assert.equal(await page.locator('#trim-end').inputValue(), '17.5');
  const before = writes.length;
  await page.locator('#trim-start').fill('18');
  await page.locator('#trim-end').fill('10');
  await page.locator('#trim-save').click();
  assert.match(await page.locator('#trim-message').innerText(), /開始より終了/);
  assert.equal(writes.length, before);
  await page.locator('#trim-reset').click();
  await page.waitForFunction(() => document.querySelector('#trim-message').textContent.includes('削除を解除'));
  assert.equal(project.body_trim, null);
  await page.locator('#trim-start').fill('');
  await trimGroup.locator('summary').click();
  assert.match(await page.locator('#sum-trim').innerText(), /未保存/, 'empty input is not mistaken for zero');
  await page.locator('#gen').click();
  assert.equal(await trimGroup.evaluate(el => el.open), true, 'invalid unsaved input is revealed');
  assert.match(await page.locator('#genMsg').innerText(), /未保存/);
  assert.ok(!writes.some(w => w.path.endsWith('/jobs')), 'empty input cannot start generation');
  await page.locator('#trim-reset').click();
  await page.waitForFunction(() => document.querySelector('#trim-message').textContent.includes('削除を解除'));

  project.body_trim = { asset_id: 'old-main', start: 0, end: 20 };
  await page.reload();
  await page.locator('#trim-analyze').waitFor();
  await trimGroup.locator('summary').click();
  assert.match(await page.locator('#sum-trim').innerText(), /主動画が変わ/);
  await page.locator('#gen').click();
  assert.equal(await trimGroup.evaluate(el => el.open), true);
  assert.match(await page.locator('#genMsg').innerText(), /主動画が変わ/);
  assert.ok(!writes.some(w => w.path.endsWith('/jobs')), 'a previous main video cannot supply the trim');
  await page.locator('#trim-reset').click();
  await page.waitForFunction(() => document.querySelector('#trim-message').textContent.includes('削除を解除'));

  // Scope remains operable with series enabled.
  const scopeGroup = page.locator('#scopeBox');
  const scopeCard = scope => page.locator(`#scopes [data-scope="${scope}"]`);
  const setSeries = async on => {
    await page.locator('#seriesSw').click();
    await page.waitForFunction(on => document.querySelector('#seriesSw').checked === on, on);
  };
  const selectScope = async scope => {
    await scopeCard(scope).click();
    assert.equal(await scopeCard(scope).getAttribute('aria-checked'), 'true');
    await page.waitForFunction(() => document.querySelector('#settingsSaveMsg').textContent.includes('保存しました'));
    assert.equal(project.generation_settings.scope, scope, 'scope choice persists');
  };
  await setSeries(true);
  assert.equal(await scopeGroup.evaluate(el => el.inert), false, 'series does not disable scope');
  await selectScope('economy');
  await selectScope('full');
  await scopeCard('full').focus();
  await page.keyboard.press('ArrowLeft');
  await page.keyboard.press('Space');
  await page.waitForFunction(() => document.querySelector('#scopes [data-scope="balanced"]').getAttribute('aria-checked') === 'true');
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg').textContent.includes('保存しました'));
  assert.equal(project.generation_settings.scope, 'balanced', 'scope supports keyboard selection during series');
  await scopeGroup.locator('summary').click();
  await setSeries(false);
  await setSeries(true);
  assert.equal(await scopeGroup.evaluate(el => el.open), false, 'series toggles preserve scope expansion state');
  await scopeGroup.locator('summary').click();
  await selectScope('economy');
  await page.reload();
  await page.locator('#seriesSw').waitFor();
  assert.equal(await page.locator('#seriesSw').evaluate(el => el.checked), true);
  assert.equal(await scopeCard('economy').getAttribute('aria-checked'), 'true', 'scope survives reload with series on');
  const economyName = await scopeCard('economy').locator('b').innerText();
  assert.ok((await page.locator('#sum-scope').innerText()).includes(economyName), 'series summary shows the saved scope');
  await selectScope('full');
  await page.locator('#shortMode fluent-radio[value="with"]').click();
  await page.locator('#trim-start').fill('4');
  await page.locator('#trim-end').fill('16');
  await page.locator('#trim-save').click();
  await page.waitForFunction(() => document.querySelector('#trim-message').textContent.includes('4〜16'));
  await page.waitForFunction(() => document.querySelector('#seriesSw').checked &&
    document.querySelector('#shortMode fluent-radio[value="with"]').checked);
  await selectScope('economy');
  await page.locator('#gen').click();
  await page.waitForURL('**/#/job/j-scope');
  const combinedJob = writes.filter(w => w.path.endsWith('/jobs')).at(-1);
  assert.deepEqual(combinedJob.body.preset_ids, [preset.id, shortPreset.id]);
  assert.ok(combinedJob.body.options.parts || combinedJob.body.options.part_minutes);
  assert.equal(combinedJob.body.options.short_count, 7, 'the count also reaches a short made with a main pattern');
  assert.equal(project.body_trim.start, 4, 'generating both does not clear trim');
  await page.goto(`${base}/#/p/p-trim`);
  await page.locator('#seriesSw').waitFor();
  assert.equal(await page.locator('#seriesSw').evaluate(el => el.checked), true, 'saved trim does not reset series on reload');
  await page.waitForFunction(async () => {
    for (let frame = 0; frame < 3; frame++) {
      await new Promise(requestAnimationFrame);
      if (document.querySelector('#shortMode')?.value !== 'with' ||
        !document.querySelector('#shortMode fluent-radio[value="with"]')?.checked) return false;
    }
    return true;
  });
  assert.equal(await page.locator('#shortMode fluent-radio[value="with"]').evaluate(el => el.checked), true, 'saved trim does not reset shorts on reload');
  await setSeries(false);
  await page.locator('#trim-reset').click();
  await page.waitForFunction(() => document.querySelector('#trim-message').textContent.includes('削除を解除'));
  await page.locator('#gen').click();
  await page.waitForURL('**/#/job/j-scope');
  const scopeJob = writes.filter(w => w.path.endsWith('/jobs')).at(-1);
  assert.equal(scopeJob.body.options.scope, 'economy', 'generation uses the saved scope after series is off');
  assert.equal(scopeJob.body.options.parts, null);
  assert.equal(scopeJob.body.options.part_minutes, null);
  await page.goto(`${base}/#/p/p-trim`);
  await page.locator('#trim-analyze').waitFor();

  const settingsTitles = { en: '3. Edit settings', ko: '3. 편집 설정', 'zh-CN': '3. 编辑设置', ja: '3. 編集設定' };
  const shortCountLabels = { en: 'Create up to 7 candidates', ko: '후보 최대 7개 만들기', 'zh-CN': '最多制作 7 条候选短视频', ja: '候補を最大7本つくる' };
  await page.locator('#shortMode fluent-radio[value="only"]').click();
  await page.waitForFunction(() => document.querySelector('#settingsSaveMsg')?.textContent.includes('保存しました'));
  for (const locale of ['en', 'ko', 'zh-CN', 'ja']) {
    await page.locator(`#ui-language [data-language="${locale}"]`).click();
    await page.waitForFunction(({ locale: l, title }) => document.documentElement.lang === l &&
      document.querySelector('#h-gen')?.textContent.trim() === title && !document.querySelector('#trim-analyze')?.disabled,
    { locale, title: settingsTitles[locale] });
    assert.equal(await page.locator('#h-gen').innerText(), settingsTitles[locale]);
    assert.equal(await page.locator('#gen').innerText(), shortCountLabels[locale]);
    assert.equal(await page.locator('#seriesSw').evaluate(el => el.disabled), true);
    assert.equal(await panel('settings').locator('#trim-title').count(), 1);
    assert.ok(await page.locator('#trim-title').innerText());
  }

  // Generation explains missing prerequisites and reveals the relevant control even when media is minimized.
  for (const missing of ['rights', 'asset']) {
    assets = missing === 'asset' ? [] : [asset];
    rights = [];
    await page.reload();
    await toggle('source').waitFor();
    await toggle('source').click();
    await page.locator('#gen').click();
    assert.equal(await toggle('source').getAttribute('aria-expanded'), 'true', `${missing}: media reopened`);
    await page.waitForFunction(selector => document.activeElement?.matches(selector), missing === 'asset' ? '#pick' : '.rights');
  }
  assets = [asset];
  rights = [{ asset_id: asset.id }];
  await page.reload();
  await page.locator('#trim-analyze').waitFor();
  // A late result must not overwrite a different route.
  let release;
  slowResolve = new Promise(resolve => { release = resolve; });
  await page.locator('#trim-analyze').click();
  await page.evaluate(() => { location.hash = '#/'; });
  await page.locator('#new').waitFor();
  release();
  await page.waitForTimeout(300);
  assert.equal(await page.locator('#trim-analysis').count(), 0);
  assert.deepEqual(errors, []);
  console.log('PASS: collapsible, accessible, responsive project columns; trim in editing settings; settings and trim behavior in four languages.');
} finally {
  await browser.close();
  await new Promise(resolve => server.close(resolve));
}
