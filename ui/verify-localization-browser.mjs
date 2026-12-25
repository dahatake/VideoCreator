// Deterministic UI integration test: real Fluent components and installed Edge, isolated API fixtures.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';
import { catalogs } from '../src/VideoCreator.App/wwwroot/js/i18n.js';
import { presetDisplays } from '../src/VideoCreator.App/wwwroot/js/server-resources.js';

const root = fileURLToPath(new URL('../src/VideoCreator.App/wwwroot/', import.meta.url));
const output = process.argv[2] ? path.resolve(process.argv[2]) : fileURLToPath(new URL('./localization-artifacts/', import.meta.url));
await fs.mkdir(output, { recursive: true });
const presetFiles = (await fs.readdir(new URL('../presets/', import.meta.url))).filter(name => /^P\d+\.json$/.test(name)).sort((a, b) => Number(a.slice(1, -5)) - Number(b.slice(1, -5)));
const presets = await Promise.all(presetFiles.map(name => fs.readFile(new URL(`../presets/${name}`, import.meta.url), 'utf8').then(text => ({ examples: [], ...JSON.parse(text) }))));
const writes = [];
let busyLanguageChange = false;
let delayProjectRead = false;
let failSettingsSave = false;
let failJobCancel = false;
let delayJobCancel = false;
let includeRunningPattern = false;
let includeReadyPattern = true;
let exportState = null;
const project = { id: 'p1', name: 'USER 日本語 <name>', directory: 'C:\\Videos\\fixture', language: 'ja-JP', proper_nouns: [], created_at: '2026-11-11T00:00:00Z' };
const assets = [{ id: 'a1', path: 'C:\\Media\\USER 日本語.mp4', media: { duration: 300, width: 1920, height: 1080, fps: 30, audio_channels: 2, video_codec: 'h264' }, role: 'main', warnings: [] }];
const sharedBgm = [];
const qa = [
  { check_id: 'H-07', status: 'fail', message: 'テロップの未出現語（内容の忠実性は別途確認）', measured: '3', threshold: '0 ungrounded claims', stage: 'plan', items: [
    { target: 't1', kind: 'telop', detail: '「MEDIA 日本語」が発話にありません', start: 0, end: 2, repair: 'ai' },
    { target: 't4', kind: 'telop', detail: '「Innovation」「Hub」が発話にありません', start: 12, end: 14, repair: 'ai' },
  ], advice: { repair: 'ai', fixable: 2, recommendation: '発話に出てこない数字・固有名詞をテロップから外し、発話どおりの表現にします。' } },
];
const job = { id: 'j1', project_id: 'p1', status: 'ready', message: '1 件の候補ができました', preset_ids: ['P4'], created_at: '2026-11-11T00:00:00Z', options: {}, warnings: ['このパターンは基準の素材（最初に選んだ動画）だけを使います'], llm_model: 'fixture', stage_seconds: {}, cost: { estimated_jpy: 0 } };
const runningJob = { ...job, id: 'jrun', status: 'analyzing', message: 'ショット・音量・無音を解析しています' };
const jobStreams = new Set();
const activityStreams = new Set();
let activity = { version: 1, busy: 0, items: [] };
const activityEvent = () => `data: ${JSON.stringify(activity)}\n\n`;
const publishActivity = items => {
  activity = { version: activity.version + 1, busy: items.length, items };
  for (const stream of activityStreams) stream.write(activityEvent());
};
const sendJobUpdate = update => {
  for (const stream of jobStreams) stream.write(`data: ${JSON.stringify(update)}\n\n`);
};
const finishJobCancellation = () => {
  runningJob.status = 'cancelled'; runningJob.message = 'キャンセルしました';
  sendJobUpdate({ stage: 'cancelled', progress: 0.4, message: runningJob.message });
  for (const stream of jobStreams) stream.end();
};
const candidate = { id: 'c1', rank: 1, edit_plan_id: 'ep1', headline: 'MEDIA 日本語 <headline>', hook_text: '', reason: 'GENERATED 日本語 <reason>', segments: [{ t0: 0, t1: 30 }], scores: { hook: 8, standalone: 8, payoff: 7, emotion: 6, signal: 5, final: 7 }, notes: [] };
const candidates = [{ candidate, preview: { qa, duration: 30 }, preview_url: '', approval: null }];
const plan = {
  editplan_id: 'ep1', project_id: 'p1', language: 'ja-JP', preset: { id: 'P4' }, provenance: { job_id: 'j1' },
  canvas: { width: 1080, height: 1920 }, audio: { master: 'a1', bgm: null, sfx: [], bgm_cues: [] },
  timeline: [{ clip_id: 'clip1', asset_id: 'a1', src_in: 0, src_out: 30, audio_in: 0, speed: 1, role: 'body' }],
  inserts: [], telops: [
    { id: 't1', type: 'caption', text: 'MEDIA 日本語 <caption>', start: 0, end: 3, enabled: true, approved: true, source_word_ids: ['w1'] },
    { id: 't2', type: 'caption', text: 'MEDIA 日本語 <caption>', start: 4, end: 7, enabled: true, approved: true, source_word_ids: ['w1'] },
    { id: 't3', type: 'caption', text: 'MEDIA 日本語 <caption>', start: 8, end: 11, enabled: true, approved: true, source_word_ids: ['w1'] },
    { id: 't4', type: 'emphasis', text: 'Innovation Hub', start: 12, end: 14, enabled: true, approved: true, source_word_ids: [] },
  ],
};
const settings = { local_only: true, llm_provider: 'none', azure_deployment: 'fixture', asr_configured: false, transmission: { llm_disabled: true, asr_endpoint: null } };
const json = (response, value, status = 200) => { response.writeHead(status, { 'Content-Type': 'application/json' }); response.end(JSON.stringify(value)); };
const server = createServer(async (request, response) => {
  const url = new URL(request.url, 'http://fixture.test');
  if (url.pathname.startsWith('/api/')) {
    let body;
    if (request.method !== 'GET') {
      let raw = ''; for await (const chunk of request) raw += chunk;
      body = raw ? JSON.parse(raw) : {};
      writes.push({ path: url.pathname, method: request.method, body });
    }
    if (url.pathname === '/api/projects' && request.method === 'POST') {
      project.language = body.language; project.name = body.name;
      return json(response, project);
    }
    if (url.pathname === '/api/projects/p1' && request.method === 'PATCH') {
      if (body.language && busyLanguageChange) return json(response, { error: { code: 'E-PROJECT-BUSY', message: '生成または書き出しの終了後に動画の言語を変更してください' } }, 409);
      Object.assign(project, body); return json(response, project);
    }
    if (url.pathname === '/api/projects/p1/proper-nouns' && request.method === 'PUT') {
      project.proper_nouns = body.proper_nouns;
      return json(response, project);
    }
    if (url.pathname === '/api/projects/p1/generation-settings' && request.method === 'PUT') {
      if (failSettingsSave) {
        failSettingsSave = false;
        await new Promise(resolve => setTimeout(resolve, 150));
        return json(response, { error: { code: 'E-TEST', message: 'fixture save failed' } }, 500);
      }
      project.generation_settings = body;
      return json(response, body);
    }
    if (url.pathname === '/api/jobs/jrun/cancel' && request.method === 'POST') {
      if (delayJobCancel) await new Promise(resolve => setTimeout(resolve, 300));
      if (failJobCancel) return json(response, { error: { code: 'E-TEST', message: 'fixture cancel failed' } }, 500);
      response.writeHead(202); return response.end();
    }
    if (url.pathname === '/api/editplans/ep1' && request.method === 'PATCH') {
      await new Promise(resolve => setTimeout(resolve, 150));
      for (const op of body.ops) if (op.op === 'replace_text') plan.telops.find(t => t.id === op.target).text = op.text;
      return json(response, { plan, qa, plan_hash: 'hash-edited', approval: null });
    }
    if (url.pathname === '/api/editplans/ep1/proper-nouns' && request.method === 'POST') {
      project.proper_nouns.push({ display_text: body.display_text, reading: '', variants: [], type: 'other' });
      plan.proper_nouns = [...(plan.proper_nouns ?? []), body.display_text];
      qa[0].items = [
        qa[0].items.find(item => item.target === 't1'),
        { target: 't4', kind: 'telop', detail: '「Hub」が発話にありません', start: 12, end: 14, repair: 'ai' },
      ];
      return json(response, { plan, qa, plan_hash: 'hash-noun', approval: null, preview_stale: true, qa_stale: false, final_render_stale: false });
    }
    if (url.pathname === '/api/projects/p1' && request.method === 'GET' && delayProjectRead) {
      delayProjectRead = false;
      await new Promise(resolve => setTimeout(resolve, 200));
    }
    const fixtures = {
      '/api/health': { version: 'test', informational_version: 'fixture', ffmpeg: 'available', missing_filters: [], presets: presets.length, llm_provider: 'none', asr: 'none', local_only: true },
      '/api/settings': settings,
      '/api/settings/projects-dir': { source: 'default', path: 'C:\\Videos', projects: 1 },
      '/api/projects': [{ ...project, assets: 0, last_job: job }],
      '/api/projects/p1': { project, assets, rights: [], rights_statement: 'この素材の著作権・肖像権などの権利を自分が持っている、または権利者から利用の許諾を得ています。', jobs: [job], resume_state: { step: 'project' } },
      '/api/projects/empty': { project: { ...project, id: 'empty', name: 'Empty project' }, assets: [], rights: [], jobs: [], resume_state: { step: 'settings' } },
      '/api/projects/empty/layouts': [],
      '/api/projects/empty/patterns': [],
      '/api/projects/p1/estimate': { duration: 300, scopes: ['economy', 'balanced', 'full'].map(scope => ({ scope, share: 1, cost: { estimated_jpy: 2.5, asr_minutes: 5, llm_input_tokens: 1200, basis: 'Azure Retail Prices API (JPY, japaneast, 2026:11-07)' } })) },
      '/api/presets': presets,
      '/api/bgm': [{ id: 'upbeat', name: 'アップテンポ（120 BPM）', source: 'library', bpm: 120 }],
      '/api/bgm/shared': sharedBgm,
      '/api/projects/p1/layouts': [],
      '/api/assets/a2/pip-scenes': [{ t0: 2, t1: 8, kind: 'slide', suggested: true }],
      '/api/brandkit': { registered: false, opening: null, closing: null, card_images: 0 },
      '/api/projects/p1/patterns': [
        ...(includeReadyPattern ? [{ job, preset_names: ['切り抜き（長尺→30秒）'], candidates: 1, approved: 0, exported: Number(exportState === 'done'), busy: exportState === 'queued' }] : []),
        ...(includeRunningPattern ? [{ job: runningJob, preset_names: ['切り抜き（長尺→30秒）'], candidates: 0, approved: 0, exported: 0 }] : []),
      ],
      '/api/jobs/j1': job,
      '/api/jobs/j1/candidates': exportState ? candidates.map(x => ({
        ...x, export: { render_id: 'r1', state: exportState }, final_render_id: exportState === 'done' ? 'r1' : null,
      })) : candidates,
      '/api/jobs/jrun': runningJob,
      '/api/editplans/ep1': { plan, qa, plan_hash: 'hash', approval: null },
      '/api/assets/a1/transcript': { words: [{ id: 'w1', text: 'MEDIA 日本語', t0: 0, t1: 3, speaker: 1 }], sentences: [] },
      '/api/renders/r1': { state: exportState ?? 'done', project_id: 'p1', editplan_id: 'ep1', render: { qa } },
      '/api/renders/r1/artifacts': { available: exportState === 'done', path: 'C:\\Videos\\fixture\\output.mp4', files: [{ key: 'post', available: true, path: 'C:\\Videos\\post.json', preview_type: 'text' }] },
      '/api/renders/r1/post': { source: 'ai', youtube: 'MEDIA 日本語 <YouTube>', engage: 'MEDIA 日本語 <Engage>', chapters: null, notes: [] },
    };
    if (url.pathname === '/api/activity/events') {
      response.writeHead(200, { 'Content-Type': 'text/event-stream' });
      activityStreams.add(response);
      response.on('close', () => activityStreams.delete(response));
      return response.write(activityEvent());
    }
    if (url.pathname.endsWith('/events')) {
      response.writeHead(200, { 'Content-Type': 'text/event-stream' });
      if (url.pathname === '/api/jobs/jrun/events' && runningJob.status === 'cancelled') {
        response.write(`data: ${JSON.stringify({ stage: 'cancelled', progress: 0.4, message: runningJob.message })}\n\n`);
        return response.end();
      }
      response.write(`data: ${JSON.stringify({ stage: 'analyzing', progress: 0.4, message: 'ショット・音量・無音を解析しています', step: 'ショットの切り替わり検出', step_progress: 0.5 })}\n\n`);
      if (url.pathname === '/api/jobs/jrun/events') {
        jobStreams.add(response);
        response.on('close', () => jobStreams.delete(response));
      }
      return;
    }
    return json(response, fixtures[url.pathname] ?? {});
  }
  try {
    const relative = url.pathname === '/' ? 'index.html' : decodeURIComponent(url.pathname.slice(1));
    const file = path.resolve(root, relative);
    if (!file.startsWith(root)) { response.writeHead(403); return response.end(); }
    const data = await fs.readFile(file);
    const mime = { '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml', '.html': 'text/html' }[path.extname(file)] ?? 'application/octet-stream';
    response.writeHead(200, { 'Content-Type': mime }); response.end(data);
  } catch { response.writeHead(404); response.end(); }
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = `http://127.0.0.1:${server.address().port}`;
const browser = await chromium.launch({ channel: 'msedge', headless: true });
const context = await browser.newContext({ viewport: { width: 1540, height: 1100 } });
const page = await context.newPage();
const errors = [];
page.on('pageerror', error => errors.push(error.message));
const screenshot = async name => {
  assert.ok(!(await page.locator('body').innerText()).includes('NaN'), `${name}: valid numeric displays`);
  await page.screenshot({ path: path.join(output, `${name}.png`), fullPage: true, animations: 'disabled' });
};
const route = async (hash, selector) => {
  await page.goto(`${base}/${hash}`);
  await page.locator(selector).first().waitFor();
};
const switchLocale = async locale => {
  const button = page.locator(`#ui-language [data-language="${locale}"]`);
  await button.click();
  await page.waitForFunction(value => document.documentElement.lang === value && [...document.querySelectorAll('#ui-language [data-language]')].every(button => !button.disabled), locale);
  assert.equal(await button.getAttribute('aria-checked'), 'true', `${locale}: selected language toggle`);
  assert.equal(await page.locator('#ui-language [aria-checked="true"]').count(), 1, `${locale}: one selected language`);
};
try {
  await route('#/', '#new');
  await page.locator('#vc-tour-next').click();
  await page.locator('#vc-tour-next').click();
  assert.ok((await page.locator('#vc-tour-body').textContent()).includes('編集設定 → 自動編集の分析 → 確認・修正 → 成果物'), 'tour matches the Japanese step label');
  await page.locator('#vc-tour-skip').click();
  assert.equal(await page.locator('html').getAttribute('lang'), 'ja');
  await page.locator('#name').evaluate(el => { el.value = 'UNSAVED 日本語'; });
  await switchLocale('en');
  assert.equal(await page.locator('#name').evaluate(el => el.value), 'UNSAVED 日本語');
  await page.locator('#new-video-language').selectOption('zh-CN');
  await page.locator('#new fluent-button').click();
  await page.locator('#project-video-language').waitFor();
  assert.equal(writes.find(w => w.method === 'POST' && w.path === '/api/projects').body.language, 'zh-CN');
  assert.equal(await page.locator('#project-video-language').inputValue(), 'zh-CN');
  await page.locator('#project-video-language').selectOption('en-US');
  await page.waitForFunction(() => !document.querySelector('#project-video-language').disabled);
  assert.equal(project.language, 'en-US');
  assert.equal(project.name, 'UNSAVED 日本語');
  busyLanguageChange = true;
  await page.locator('#project-video-language').selectOption('ko-KR');
  await page.waitForFunction(() => !document.querySelector('#project-video-language').disabled);
  assert.equal(await page.locator('#project-video-language').inputValue(), 'en-US', 'busy API rejection restores selection');
  assert.ok((await page.locator('#video-language-message').textContent()).includes('Wait for generation'));
  busyLanguageChange = false;

  const sound = page.locator('[data-group="sound"]'), pack = page.locator('[data-group="pack"]');
  const speaker = page.locator('[data-group="speaker"]');
  assert.equal(await sound.locator('#tsukkomi, #tsukkomiStyleBox').count(), 0, 'reaction controls are not in Audio');
  assert.equal(await pack.locator('#tsukkomi').count(), 1, 'reaction toggle is in Opening/closing/transitions');
  assert.equal(await pack.locator('#tsukkomiStyleBox').count(), 1, 'reaction presentation accompanies the toggle');
  assert.equal(await pack.evaluate(el => el.open), false, 'packaging starts collapsed');
  assert.ok((await page.locator('#sum-pack').textContent()).includes(catalogs.en.m327), 'collapsed summary includes disabled reactions');
  assert.ok(!(await page.locator('#sum-sound').textContent()).includes(catalogs.en.m327), 'audio summary excludes reactions');
  await pack.locator('summary').first().click();
  assert.equal(await page.locator('#tsukkomiStyleBox').isHidden(), true);
  assert.equal(await page.locator('#tsukkomiStyle').evaluate(el => el.disabled), true);

  const settingsSaved = (enabled, style) => page.waitForResponse(response => {
    const request = response.request();
    if (request.method() !== 'PUT' || new URL(response.url()).pathname !== '/api/projects/p1/generation-settings') return false;
    const body = request.postDataJSON();
    return response.ok() && body.tsukkomi === enabled && body.tsukkomi_style === style;
  });
  let savedSettings = settingsSaved(true, 'auto');
  await page.locator('#tsukkomi').press('Space');
  await savedSettings;
  assert.equal(await page.locator('#tsukkomiStyleBox').isVisible(), true);
  assert.equal(await page.locator('#tsukkomiStyle').evaluate(el => el.disabled), false);
  savedSettings = settingsSaved(true, 'card');
  await page.locator('#tsukkomiStyle fluent-radio[value="auto"]').focus();
  await page.keyboard.press('End');
  await savedSettings;
  assert.equal(await page.locator('#tsukkomiStyle fluent-radio[value="card"]').evaluate(el => el.checked), true);
  assert.ok((await page.locator('#sum-pack').textContent()).includes(catalogs.en.m326.replace('{0}', catalogs.en.m325)));
  await page.reload(); await page.locator('#gen').waitFor();
  assert.equal(await page.locator('#tsukkomi').evaluate(el => el.checked), true, 'enabled reaction survives reload');
  assert.equal(await page.locator('#tsukkomiStyle fluent-radio[value="card"]').evaluate(el => el.checked), true, 'presentation survives reload');
  savedSettings = settingsSaved(false, 'card');
  await page.locator('#tsukkomi').press('Space');
  await savedSettings;
  assert.equal(await page.locator('#tsukkomiStyleBox').isHidden(), true);
  assert.equal(await page.locator('#tsukkomiStyle').evaluate(el => el.disabled), true);
  await page.reload(); await page.locator('#gen').waitFor();
  assert.equal(await page.locator('#tsukkomi').evaluate(el => el.checked), false, 'disabled reaction survives reload');
  savedSettings = settingsSaved(true, 'card');
  await page.locator('#tsukkomi').press('Space');
  await savedSettings;
  assert.equal(await page.locator('#tsukkomiStyle fluent-radio[value="card"]').evaluate(el => el.checked), true, 'reenabling retains the presentation');
  assert.equal(project.generation_settings.bgm, 'auto', 'changing reactions preserves BGM');
  assert.equal(project.generation_settings.sfx, true, 'changing reactions preserves sound effects');

  const languageWriteCount = writes.filter(w => w.path === '/api/projects/p1' && w.body.language).length;
  for (const locale of ['ja', 'en', 'zh-CN', 'ko']) {
    await switchLocale(locale);
    assert.equal((await page.locator('#steps .step').nth(1).textContent()).slice(1), catalogs[locale].m006, `${locale}: analysis step label`);
    assert.equal(await page.locator('#project-video-language').inputValue(), 'en-US', `${locale}: UI independent of video`);
    assert.equal(await page.locator('#pname').textContent(), 'UNSAVED 日本語', `${locale}: user name untouched`);
    assert.equal(await pack.locator('#tsukkomi').count(), 1, `${locale}: reaction toggle in packaging`);
    assert.equal(await sound.locator('#tsukkomi, #tsukkomiStyleBox').count(), 0, `${locale}: reaction controls absent from audio`);
    assert.equal(await speaker.locator('summary h3').textContent(), catalogs[locale]['speaker.sectionTitle'], `${locale}: speaker section title`);
    assert.equal(await page.locator('#sum-speaker').textContent(), catalogs[locale].m323, `${locale}: speaker section summary`);
    assert.equal(await pack.locator('#tsukkomi').locator('..').locator('[slot="label"]').textContent(), catalogs[locale].m203);
    assert.equal(await pack.locator('#tsukkomiStyleLabel').textContent(), catalogs[locale].m218);
    await page.waitForFunction(() => document.querySelector('#tsukkomi')?.hasAttribute('aria-labelledby'));
    const cdp = await page.context().newCDPSession(page);
    const dom = await cdp.send('DOM.getDocument');
    for (const [selector, role, name] of [['#tsukkomi', 'switch', catalogs[locale].m203], ['#tsukkomiStyle', 'radiogroup', catalogs[locale].m218]]) {
      const { nodeId } = await cdp.send('DOM.querySelector', { nodeId: dom.root.nodeId, selector });
      const { nodes } = await cdp.send('Accessibility.getPartialAXTree', { nodeId, fetchRelatives: false });
      assert.equal(nodes[0].ignored, false, `${locale}: ${selector} is exposed to accessibility APIs`);
      assert.equal(nodes[0].role?.value, role);
      assert.equal(nodes[0].name?.value, name, `${locale}: ${selector} has an accessible name`);
    }
    await cdp.detach();
    assert.ok((await page.locator('#sum-pack').textContent()).includes(catalogs[locale].m326.replace('{0}', catalogs[locale].m325)), `${locale}: packaging summary includes reactions`);
    assert.ok(!(await page.locator('#sum-sound').textContent()).includes(catalogs[locale].m326.replace('{0}', catalogs[locale].m325)), `${locale}: audio summary excludes reactions`);
    assert.equal(await page.locator('#tsukkomiStyle fluent-radio[value="card"]').evaluate(el => el.checked), true, `${locale}: reaction presentation retained`);
    if (locale === 'ja') {
      await page.locator('#tsukkomiStyle').scrollIntoViewIfNeeded();
      await pack.locator('summary').first().scrollIntoViewIfNeeded();
      await page.locator('[data-panel="settings"]').screenshot({ path: path.join(output, 'ja-reactions-settings.png'), animations: 'disabled' });

      const pattern = page.locator('#patternList [data-job="j1"].pattern');
      const remove = pattern.locator('.rm');
      const confirmation = pattern.locator('.rm-confirm');
      for (const width of [1540, 360]) {
        await page.setViewportSize({ width, height: 1100 });
        await remove.click();
        const bounds = await confirmation.evaluate(panel => ({
          panel: panel.getBoundingClientRect().toJSON(),
          confirm: panel.querySelector('.rm-ok').getBoundingClientRect().toJSON(),
          cancel: panel.querySelector('.rm-cancel').getBoundingClientRect().toJSON(),
        }));
        assert.ok(Math.abs(bounds.cancel.right - bounds.panel.right) <= 1, `delete actions are right-aligned at ${width}px`);
        assert.ok(bounds.confirm.left >= bounds.panel.left - 1 && bounds.cancel.right <= width, `delete actions fit at ${width}px`);
        await confirmation.locator('.rm-cancel').click();
        assert.equal(await confirmation.isHidden(), true, 'cancelling closes the confirmation');
      }
      await page.setViewportSize({ width: 1540, height: 1100 });
    }
    await screenshot(`${locale}-project`);
    assert.ok((await page.locator('.asset').textContent()).includes('USER 日本語.mp4'), 'uploaded filename preserved');
    if (locale !== 'ja') assert.ok(!(await page.locator('.asset').textContent()).includes('肖像権'), 'rights statement translated');
    for (const preset of presets.filter(preset => !preset.short)) {
      const expected = locale === 'ja' ? preset.name : presetDisplays[preset.id][locale][0];
      assert.equal(await page.locator(`[data-id="${preset.id}"] b`).textContent(), expected, `${locale}: ${preset.id} display name`);
    }
    const newsPattern = page.locator('#presets [role=checkbox][data-id="P13"]');
    if (await newsPattern.getAttribute('aria-checked') !== 'true') await newsPattern.click();
    assert.equal(await newsPattern.getAttribute('aria-checked'), 'true', `${locale}: P13 selected`);
    await page.reload(); await page.locator('#gen').waitFor();
    assert.equal(await page.locator('html').getAttribute('lang'), locale, 'persisted UI language');
    await page.locator('#settings-btn').click();
    await page.locator('#pdirPath').waitFor();
    await screenshot(`${locale}-settings`);
    await page.locator('#settings-close').click();
    await route('#/job/jrun', '#jobBar');
    await page.locator('#jobBar[aria-valuenow="40"]').waitFor();
    const overall = page.getByRole('progressbar', { name: catalogs[locale].m405 });
    assert.equal(await overall.getAttribute('aria-valuenow'), '40', `${locale}: accessible overall progress`);
    assert.equal(await page.locator('#jobPct').textContent(), '40%');
    assert.equal(await page.locator('#jobStage').textContent(), catalogs[locale].m012);
    assert.equal(await page.locator('#stages [aria-current="step"]').getAttribute('data-stage'), 'analyzing');
    assert.equal(await page.locator('#stepPct').textContent(), '50%', `${locale}: measured subtask is separate from overall progress`);
    assert.equal(await page.locator('#main h1').textContent(), { ja: '分析しています', en: 'Analyzing', 'zh-CN': '正在分析', ko: '분석 중' }[locale], `${locale}: analysis progress heading`);
    if (locale !== 'ja') assert.ok(!(await page.locator('#jobMsg').textContent()).includes('解析しています'));
    await screenshot(`${locale}-progress`);
    if (locale === 'ja') {
      const trackFill = () => overall.evaluate(track => {
        const segments = [...track.children];
        const width = el => el.getBoundingClientRect().width;
        const total = segments.reduce((sum, el) => sum + width(el), 0);
        return segments.map(el => ({ weight: width(el) / total, fill: width(el.firstElementChild) / total }));
      });
      const geometry = await trackFill();
      assert.deepEqual(geometry.map(s => Math.round(s.weight * 100)), [15, 20, 10, 15, 5, 35], 'the six segment widths follow pipeline milestones');
      assert.deepEqual(geometry.map(s => Math.round(s.fill * 100)), [15, 20, 5, 0, 0, 0], '40% fills two segments and half the current one');
      assert.match(await overall.locator('.active > span').evaluate(el => getComputedStyle(el).backgroundImage), /repeating-linear-gradient/);
      sendJobUpdate({ stage: 'selecting', progress: 0.45, message: '音声の盛り上がりから選んでいます' });
      await page.locator('#stages [data-stage="selecting"][aria-current="step"]').waitFor();
      assert.equal(await page.locator('#stepBar').getAttribute('value'), null, 'unmeasured subtasks do not show a made-up percentage');
      assert.equal(await page.locator('#stages .done').count(), 3);
      sendJobUpdate({ stage: 'analyzing', progress: 0.55, message: '顔の位置を解析しています' });
      await page.locator('#jobBar[aria-valuenow="55"]').waitFor();
      assert.equal(await page.locator('#stages [aria-current="step"]').getAttribute('data-stage'), 'analyzing');
      assert.equal(await page.locator('#stages [data-stage="selecting"] .stage-status').textContent(), catalogs.ja.m378, 'selection stays complete during face analysis');
      assert.deepEqual((await trackFill()).map(s => Math.round(s.fill * 100)), [15, 20, 10, 10, 0, 0], 'overall fill keeps advancing when the active stage revisits analysis');
      await page.setViewportSize({ width: 360, height: 780 });
      await page.emulateMedia({ reducedMotion: 'reduce', colorScheme: 'light' });
      await page.locator('#theme-toggle').click();
      assert.equal(await page.locator('html').getAttribute('data-ui-theme'), 'dark');
      assert.ok(await page.locator('.job-layout').evaluate(el => el.scrollWidth <= el.clientWidth), 'progress fits a 360px viewport');
      assert.equal(await overall.locator('.active > span').evaluate(el => getComputedStyle(el).animationName), 'none');
      await screenshot('ja-progress-dark-narrow');
      await page.locator('#theme-toggle').click();
      await page.emulateMedia({ reducedMotion: null, colorScheme: null });
      await page.setViewportSize({ width: 1540, height: 1100 });
    }
    await route('#/job/j1', '.cols-cands');
    assert.equal(await page.locator('.headline').textContent(), 'MEDIA 日本語 <headline>');
    assert.ok((await page.locator('.cols-cands').textContent()).includes('GENERATED 日本語 <reason>'));
    await screenshot(`${locale}-candidates`);
    await route('#/ep/ep1', 'input.telop');
    assert.equal(await page.locator('input.telop').first().inputValue(), 'MEDIA 日本語 <caption>');
    assert.equal(await page.locator('.qa-panel [data-register-target="t4"][data-register-proper-noun="Innovation"]').count(), 1);
    assert.equal(await page.locator('.qa-panel [data-register-target="t1"][data-register-proper-noun]').count(), 0, 'non-name claims do not get proper-noun actions');
    assert.equal(await page.getByRole('searchbox', { name: catalogs[locale]['textSearch.find'] }).getAttribute('id'), 'telopFind');
    assert.equal(await page.getByRole('textbox', { name: catalogs[locale]['textSearch.replaceWith'] }).getAttribute('id'), 'telopReplace');
    assert.equal(await page.locator('#telopReplaceAll').textContent(), catalogs[locale]['textSearch.replaceAll']);
    if (locale !== 'ja') assert.ok(!(await page.locator('.qa-panel').textContent()).includes('未出現語'));
    await screenshot(`${locale}-review`);
    await route('#/job/j1/exports', '.export-list');
    await screenshot(`${locale}-exports`);
    await route('#/render/r1', '.post-text');
    assert.equal(await page.locator('.post-text').first().inputValue(), 'MEDIA 日本語 <YouTube>');
    await screenshot(`${locale}-artifacts`);
    await route('#/', '#new');
    await screenshot(`${locale}-home`);
    await page.locator('.project-card .del').click();
    await page.locator('#delete-confirm').waitFor();
    await screenshot(`${locale}-delete`);
    await page.locator('#delete-cancel').click();
    await page.waitForFunction(() => !document.querySelector('#delete-dialog').dialog.open);
    await route('#/p/p1/settings', '#project-video-language');
  }
  await page.locator('#rename').click();
  await page.locator('#rename-input').evaluate(el => { el.value = 'DRAFT 日本語 rename'; });
  await switchLocale('en');
  assert.equal(await page.locator('#rename-input').evaluate(el => el.value), 'DRAFT 日本語 rename', 'unsubmitted rename preserved');
  assert.equal(await page.locator('#title-edit').evaluate(el => el.hidden), false);
  await page.locator('#rename-cancel').click();
  const nounEditor = page.locator('#settings-panel .col-body #properNounsDetails');
  await page.locator('#properNounsDetails').waitFor();
  assert.equal(await page.locator('#properNounsDetails').count(), 1, 'one project proper noun editor');
  assert.equal(await nounEditor.count(), 1, 'proper nouns are inside the edit settings scroll area');
  assert.equal(await nounEditor.evaluate(el => el.open), false, 'proper nouns start collapsed');
  await nounEditor.locator('summary').click();
  await page.locator('#addProperNoun').click();
  await page.locator('[data-proper-field="display_text"]').fill('DRAFT 日本語 noun');
  await switchLocale('zh-CN');
  assert.equal(await page.locator('[data-proper-field="display_text"]').inputValue(), 'DRAFT 日本語 noun', 'new proper noun draft preserved');
  assert.equal(await page.locator('#properNounsDetails').evaluate(el => el.open), true, 'expanded editor preserved');
  failSettingsSave = true;
  await page.locator('#ui-language [data-language="en"]').click();
  await page.waitForFunction(() => [...document.querySelectorAll('#ui-language [data-language]')].every(button => !button.disabled));
  assert.equal(await page.locator('html').getAttribute('lang'), 'zh-CN', 'failed pending save keeps the previous language');
  assert.equal(await page.locator('#ui-language [aria-checked="true"]').getAttribute('data-language'), 'zh-CN');
  assert.equal(await page.locator('#ui-language [tabindex="0"]').getAttribute('data-language'), 'zh-CN');
  assert.equal(await page.evaluate(() => document.activeElement?.dataset.language), 'zh-CN', 'failed language change restores focus to selection');
  assert.ok((await page.locator('#settingsSaveMsg').textContent()).includes('E-TEST'), 'failed save is reported');
  assert.equal(await page.locator('[data-proper-field="display_text"]').inputValue(), 'DRAFT 日本語 noun', 'failed change keeps the draft');

  for (const width of [1540, 760]) {
    await page.setViewportSize({ width, height: 1100 });
    const fits = await nounEditor.locator('fieldset').evaluate(row => {
      const column = row.closest('.col-body');
      return row.scrollWidth <= row.clientWidth &&
        row.getBoundingClientRect().right <= column.getBoundingClientRect().left + column.clientWidth;
    });
    assert.ok(fits, `proper noun fields fit within the settings column at ${width}px`);
  }
  const writeStart = writes.length;
  await page.locator('#addProperNoun').click();
  await nounEditor.locator('.removeProperNoun').last().click();
  assert.equal(await nounEditor.locator('fieldset').count(), 1);
  await nounEditor.locator('[data-proper-field="type"]').selectOption('product');
  await nounEditor.locator('[data-proper-field="reading"]').fill('テスト');
  await nounEditor.locator('[data-proper-field="variants"]').fill('Test, テスト製品');
  const nounsSaved = page.waitForResponse(response => response.request().method() === 'PUT' &&
    new URL(response.url()).pathname === '/api/projects/p1/proper-nouns' && response.ok());
  await page.locator('#saveProperNouns').click();
  await nounsSaved;
  await page.locator('#properNounsMsg fluent-message-bar[intent="success"]').waitFor();
  assert.deepEqual(writes.slice(writeStart), [{
    path: '/api/projects/p1/proper-nouns', method: 'PUT',
    body: { proper_nouns: [{ display_text: 'DRAFT 日本語 noun', reading: 'テスト', variants: ['Test', 'テスト製品'], type: 'product' }] },
  }], 'proper nouns use their own save without writing other edit settings');
  await page.reload();
  await nounEditor.waitFor();
  if (!(await nounEditor.evaluate(el => el.open))) await nounEditor.locator('summary').click();
  assert.equal(await nounEditor.locator('[data-proper-field="display_text"]').inputValue(), 'DRAFT 日本語 noun', 'saved noun survives reload');
  assert.equal(await nounEditor.locator('[data-proper-field="variants"]').inputValue(), 'Test、テスト製品');
  await page.setViewportSize({ width: 1540, height: 1100 });
  await route('#/ep/ep1', 'input.telop');
  const properNounSaved = page.waitForResponse(response => response.request().method() === 'POST' &&
    new URL(response.url()).pathname === '/api/editplans/ep1/proper-nouns' && response.ok());
  await page.locator('.qa-panel [data-register-target="t4"][data-register-proper-noun="Innovation"]').click();
  await properNounSaved;
  await page.locator('#qaRepairMsg fluent-message-bar[intent="success"]').waitFor();
  assert.deepEqual(plan.proper_nouns, ['Innovation'], 'registration applies the name to the current edit plan');
  assert.equal(qa[0].items.find(item => item.target === 't4').detail, '「Hub」が発話にありません', 'the registered claim is cleared and other claims remain');
  const searchLocale = await page.locator('html').getAttribute('lang');
  await page.locator('#telopFind').fill('MEDIA 日本語');
  await page.locator('#telopFindNext').click();
  assert.equal(await page.locator('#telopSearchStatus').textContent(), catalogs[searchLocale]['textSearch.position'].replace('{0}', '1').replace('{1}', '3'));
  assert.deepEqual(await page.locator('input.telop').first().evaluate(el => [el.selectionStart, el.selectionEnd]), [0, 'MEDIA 日本語'.length], 'find selects the first literal match');
  await page.locator('#telopReplace').fill('REPLACED');
  const replaceOneResponse = page.waitForResponse(response => response.request().method() === 'PATCH' && new URL(response.url()).pathname === '/api/editplans/ep1');
  await page.locator('#telopReplaceOne').click();
  await replaceOneResponse;
  assert.equal(plan.telops[0].text, 'REPLACED <caption>', 'replace updates the selected telop');
  assert.equal(plan.telops[1].text, 'MEDIA 日本語 <caption>', 'replace changes only the selected occurrence');
  await page.locator('#telopFind').fill('日本語');
  await page.locator('#telopReplace').fill('統一語');
  const replaceAllResponse = page.waitForResponse(response => response.request().method() === 'PATCH' && new URL(response.url()).pathname === '/api/editplans/ep1');
  await page.locator('#telopReplaceAll').click();
  await replaceAllResponse;
  assert.deepEqual(plan.telops.filter(t => t.type === 'caption').map(t => t.text), ['REPLACED <caption>', 'MEDIA 統一語 <caption>', 'MEDIA 統一語 <caption>'], 'replace all updates every remaining caption match');
  assert.equal(await page.locator('#telopSearchStatus').textContent(), catalogs[searchLocale]['textSearch.replaceResult'].replace('{0}', '2').replace('{1}', '0'));
  const patchCount = writes.filter(w => w.method === 'PATCH' && w.path === '/api/editplans/ep1').length;
  await page.locator('#telopFind').fill('not present');
  assert.equal(await page.locator('#telopSearchStatus').textContent(), catalogs[searchLocale]['textSearch.noMatches']);
  await page.locator('#telopReplaceAll').click();
  assert.equal(writes.filter(w => w.method === 'PATCH' && w.path === '/api/editplans/ep1').length, patchCount, 'no-match replace does not submit an edit');
  await route('#/ep/ep1', 'input.telop');
  await page.locator('input.telop').first().fill('EDIT 日本語 <caption>');
  await page.locator('input.telop').first().dispatchEvent('change');
  await switchLocale('en');
  assert.equal(await page.locator('input.telop').first().inputValue(), 'EDIT 日本語 <caption>', 'in-flight review edits committed before language rerender');
  assert.equal(plan.telops[0].text, 'EDIT 日本語 <caption>');
  delayProjectRead = true;
  const projectRead = page.waitForRequest(r => new URL(r.url()).pathname === '/api/projects/p1');
  await page.evaluate(() => { location.hash = '#/p/p1/settings'; });
  await projectRead;
  await page.evaluate(() => { location.hash = '#/'; });
  await page.locator('#new').waitFor();
  await page.waitForTimeout(300);
  assert.equal(await page.locator('#new').count(), 1, 'stale project response cannot overwrite newer route');
  const restricted = await context.newPage();
  restricted.on('pageerror', error => errors.push(error.message));
  await restricted.addInitScript(() => Object.defineProperty(window, 'localStorage', { get() { throw new DOMException('Storage denied', 'SecurityError'); } }));
  await restricted.goto(`${base}/#/`);
  await restricted.locator('#vc-tour-skip').click();
  await restricted.evaluate(() => { location.hash = '#/p/p1/settings'; });
  await restricted.locator('#gen').waitFor();
  assert.equal(await restricted.locator('html').getAttribute('lang'), 'ja');
  await restricted.locator('#ui-language [data-language="en"]').click();
  await restricted.waitForFunction(() => document.documentElement.lang === 'en' && [...document.querySelectorAll('#ui-language [data-language]')].every(button => !button.disabled));
  assert.equal(await restricted.locator('#gen').count(), 1, 'language switching works when storage is denied');
  await restricted.close();
  assets.push({ ...assets[0], id: 'a2', path: 'C:\\Media\\資料 USER.mp4', role: 'screen', sync_method: 'audio-map', sync_map: [{ d: 0.1 }, { d: 0.2 }] });
  sharedBgm.push({ id: 'shared1', name: 'USER 共通曲.mp3', source: 'shared' });
  for (const locale of ['ja', 'en', 'zh-CN', 'ko']) {
    await route('#/p/p1/settings', '#project-video-language');
    await switchLocale(locale);
    const pipPattern = page.locator('#presets [role=checkbox][data-id="P11"]');
    if (await pipPattern.getAttribute('aria-checked') !== 'true') await pipPattern.click();
    assert.equal(await pipPattern.getAttribute('aria-checked'), 'true');
    assert.equal(await page.locator('.pip-scenes').textContent(), catalogs[locale]['pip.scenes']);
    assert.ok((await page.locator('.deck-box').textContent()).includes(catalogs[locale]['deck.help']), `${locale}: presentation guidance`);
    const sound = page.locator('[data-group="sound"]');
    assert.ok((await sound.textContent()).includes(catalogs[locale]['bgm.sharedHelp']), `${locale}: app-wide BGM guidance`);
    assert.ok((await sound.textContent()).includes('USER 共通曲.mp3'), 'shared filenames are preserved');
    for (const selector of ['#bgmFile', '#sharedBgmFile', '.deck-file']) {
      const input = page.locator(selector);
      const picker = input.locator('..');
      assert.equal(await picker.locator('.file-picker-button').textContent(), catalogs[locale].m284);
      assert.equal(await picker.locator('.file-picker-name').textContent(), catalogs[locale]['file.none']);
      assert.equal(await input.evaluate(el => getComputedStyle(el).opacity), '0', 'native browser-language text is not visible');
      assert.ok(await input.getAttribute('aria-label'), 'file picker has an accessible name');
    }
    const bgmFiles = page.locator('#bgmFile');
    await bgmFiles.evaluate(el => { el.closest('details').open = true; });
    await bgmFiles.focus();
    assert.equal(await bgmFiles.evaluate(el => document.activeElement === el), true, 'file picker is keyboard focusable');
    const chooserOpened = page.waitForEvent('filechooser');
    await bgmFiles.press('Space');
    const chooser = await chooserOpened;
    assert.equal(chooser.isMultiple(), true, 'keyboard activation retains multiple-file selection');
    await chooser.setFiles([
      { name: 'USER 日本語 <one>.mp3', mimeType: 'audio/mpeg', buffer: Buffer.from('fixture') },
      { name: 'USER 두번째.mp3', mimeType: 'audio/mpeg', buffer: Buffer.from('fixture') },
    ]);
    assert.equal(await bgmFiles.locator('..').locator('.file-picker-name').textContent(), 'USER 日本語 <one>.mp3, USER 두번째.mp3', 'selected filenames remain verbatim');
    await bgmFiles.setInputFiles([]);
    assert.equal(await bgmFiles.locator('..').locator('.file-picker-name').textContent(), catalogs[locale]['file.none'], 'cleared selection is localized');
    await page.locator('.pip-scenes').click();
    await page.locator('.pip-save').waitFor();
    assert.equal(await page.locator('.pip-save').textContent(), catalogs[locale]['pip.save']);
    assert.ok((await page.locator('.pip-scene-list').textContent()).includes(catalogs[locale]['pip.kind.slide']));
    await screenshot(`${locale}-pip-scenes`);
  }
  await switchLocale('ja');
  includeRunningPattern = true;
  includeReadyPattern = false;
  const analysisActivity = { key: 'job:jrun', kind: 'job', target: 'jrun', project_id: 'p1', state: 'running' };
  const exportActivity = { key: 'export:r1', kind: 'export-queued', target: 'r1', project_id: 'p1', state: 'queued' };
  publishActivity([analysisActivity]);
  const step = n => page.locator('#steps .step').nth(n - 1);
  const settingsStep = page.locator('#steps a[href="#/p/p1/settings"]');
  await route('#/job/jrun', '#jobBar');
  await settingsStep.click();
  await page.waitForFunction(() => document.querySelector('#patternCount')?.textContent === '1');
  assert.equal(await step(2).getAttribute('href'), '#/job/jrun/analysis', 'Returning to settings keeps the active analysis reachable');
  assert.equal(await step(3).getAttribute('href'), null, 'No review link before a candidate exists');
  assert.equal(await step(4).getAttribute('href'), null, 'No deliverables link for an analysis without candidates');
  await step(2).press('Enter');
  await page.waitForURL(/#\/job\/jrun\/analysis$/);
  await page.locator('#jobBar[aria-valuenow="40"]').waitFor();
  assert.equal(await step(2).getAttribute('aria-current'), 'step');
  await settingsStep.click();
  await page.locator('#gen').waitFor();
  includeReadyPattern = true;
  exportState = 'queued';
  publishActivity([analysisActivity, exportActivity]);
  await page.locator('#steps a[href="#/job/j1/exports"]').waitFor();
  assert.equal(await step(3).getAttribute('href'), '#/job/j1', 'A running analysis cannot be the review destination');
  await step(3).click();
  await page.locator('.cols-cands .headline').waitFor();
  assert.equal(await step(3).getAttribute('aria-current'), 'step');
  await page.locator('#patternBar .off').waitFor();
  await route('#/render/r1', '#expBar');
  await settingsStep.click();
  await step(4).click();
  await page.waitForURL(/#\/job\/j1\/exports$/);
  await page.locator('.export-item .exp-row:visible').waitFor();
  assert.equal(await step(4).getAttribute('aria-current'), 'step');
  await step(2).click();
  await page.waitForURL(/#\/job\/j1\/analysis$/);
  await page.locator('#jobBar[aria-valuenow="100"]').waitFor();
  assert.equal(await step(2).getAttribute('aria-current'), 'step', 'Completed analysis opens as step 2 rather than review');
  assert.equal(await page.locator('#pause, #cancel, #resume').count(), 0, 'Completed analysis is read-only');
  await page.locator('#patternBar a[href="#/job/jrun/analysis"]').click();
  await page.locator('#jobBar[aria-valuenow="40"]').waitFor();
  assert.equal(await step(2).getAttribute('aria-current'), 'step', 'Another pattern opens at the same step');

  await route('#/p/empty/settings', '#pname');
  await page.waitForFunction(() => document.querySelector('#patternCount')?.textContent === '0');
  assert.equal(await page.locator('#steps a').count(), 0, 'Another project’s running jobs never unlock the empty project');
  includeRunningPattern = false;
  exportState = 'done';
  publishActivity([]);
  await route('#/p/p1/settings', '#gen');
  await page.reload();
  await page.locator('#steps a[href="#/job/j1/exports"]').click();
  await page.locator('.export-item .artifact-path').waitFor();
  assert.equal(await page.locator('.export-item video').getAttribute('src'), '/api/media/r1', 'The exported video is shown on the deliverables screen');
  assert.equal(await page.locator('.export-item .artifact-path').inputValue(), 'C:\\Videos\\fixture\\output.mp4', 'Saved artifact is accessible after reloading settings with no active jobs');
  assert.ok(!writes.some(w => w.method === 'POST' && /\/(jobs|exports|regenerate|render)$/.test(w.path)), 'Step navigation never starts processing');
  console.log('PASS: project step navigation for active analysis, queued export, persisted artifacts, pattern switching and an empty project');

  exportState = null;
  includeRunningPattern = true;
  failJobCancel = true;
  await route('#/job/jrun', '#cancel');
  await page.locator('#cancel').click();
  await page.waitForFunction(() => document.querySelector('#cancelMsg')?.textContent.includes('fixture cancel failed'));
  assert.equal(await page.locator('#cancel').evaluate(el => el.disabled), false, 'a failed cancellation is shown and can be retried');
  delayJobCancel = true;
  const delayedCancel = page.waitForRequest(r => new URL(r.url()).pathname === '/api/jobs/jrun/cancel' && r.method() === 'POST');
  await page.locator('#cancel').click();
  await delayedCancel;
  await route('#/', '#new');
  await page.waitForTimeout(400);
  assert.equal(await page.locator('#new').count(), 1, 'a late cancellation failure cannot overwrite the next route');
  delayJobCancel = false;
  failJobCancel = false;
  await route('#/job/jrun', '#cancel');
  await page.locator('#cancel').click();
  await page.waitForFunction(() => document.querySelector('#cancelMsg')?.textContent.includes('キャンセルしています'));
  assert.equal(await page.locator('#cancel').evaluate(el => el.disabled), true, 'accepted cancellation stays pending until the job stops');
  finishJobCancellation();
  await page.waitForFunction(() => document.querySelector('#main h1')?.textContent === '中止');
  await page.waitForFunction(() => document.querySelector('#patternBar .cur')?.textContent.includes('中止'));
  assert.equal(await page.locator('#cancel').count(), 0, 'cancelled job no longer offers cancellation');
  assert.equal(await page.locator('#jobBar, #stages [aria-current]').count(), 0, 'cancelled job no longer shows live progress');
  assert.equal(await page.locator('#stages .stopped .stage-status').textContent(), catalogs.ja.m380, 'last stage is marked cancelled');
  assert.ok((await page.locator('#main').textContent()).includes('キャンセルしました'));
  await route('#/job/jrun', '#main h1');
  await page.waitForFunction(() => document.querySelector('#main h1')?.textContent === '中止');
  assert.equal(writes.filter(w => w.path === '/api/projects/p1' && w.body.language).length, languageWriteCount, 'UI switching never writes video language');
  assert.deepEqual(errors, [], 'browser JS errors');
  console.log(`PASS: 4 languages × home, project, settings, progress, candidates, review, exports, artifacts, delete, P11 scenes and shared BGM; ${presets.filter(preset => !preset.short).length} main presets, language contract/rollback, persistence, draft/media preservation, in-flight saves, stale routes and blocked storage. Screenshots: ${output}`);
} catch (error) {
  console.error('Browser errors:', errors, '\nPage:', await page.locator('body').innerText());
  await screenshot('failure');
  throw error;
} finally {
  await browser.close();
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
}
