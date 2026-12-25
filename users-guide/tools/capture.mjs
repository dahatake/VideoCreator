// Captures the screen figures of the user guide from a real, isolated app instance (see verification.md).
// Usage: node users-guide/tools/capture.mjs [baseUrl] [--lang ja|en|ko|zh-CN]
// Each figure is a PNG embedded in an SVG with numbered callouts. The numbers match the tables in screens.md.
import { chromium } from '../../ui/node_modules/playwright/index.mjs';
import { execFileSync } from 'node:child_process';
import { mkdirSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const args = process.argv.slice(2);
const langIndex = args.indexOf('--lang');
const lang = langIndex >= 0 ? args.splice(langIndex, 2)[1] : 'ja';
const base = args[0] ?? 'http://127.0.0.1:18765';
const languages = { ja: 'ja-JP', en: 'en-US', ko: 'ko-KR', 'zh-CN': 'zh-CN' };
if (!languages[lang]) throw new Error(`Unknown --lang ${lang}`);
if (!['127.0.0.1', 'localhost'].includes(new URL(base).hostname))
  throw new Error('Capture URL must be loopback.');
const here = dirname(fileURLToPath(import.meta.url));
const repo = resolve(here, '../..');
const output = resolve(here, lang === 'ja' ? '../images' : `../${lang}/images`);
mkdirSync(output, { recursive: true });

const L = (ja, en, ko, zh) => ({ ja, en, ko, 'zh-CN': zh })[lang];
const titles = {
  'screen-home': L('プロジェクト一覧', 'Project list', '프로젝트 목록', '项目列表'),
  'screen-settings': L('設定：ハイライトを選ぶ AI と AI の接続', 'Settings: highlight AI and AI connection', '설정: 하이라이트 AI와 AI 연결', '设置：选择精彩片段的 AI 与 AI 连接'),
  'screen-settings-storage': L('設定：保存先・常駐・ヘルプ表示・環境情報（個人パスは灰色で非表示）', 'Settings: storage, background startup, help and environment (personal paths greyed out)', '설정: 저장 위치·백그라운드 시작·도움말·환경 정보(개인 경로는 회색으로 숨김)', '设置：保存位置、后台启动、帮助显示与环境信息（个人路径以灰色隐藏）'),
  'screen-project': L('手順 1 編集設定：3 列の画面', 'Step 1 Edit settings: the three columns', '1단계 편집 설정: 3열 화면', '步骤 1 编辑设置：三栏界面'),
  'screen-assets': L('1. 素材を選ぶ', '1. Choose videos', '1. 소재 선택', '1. 选择素材'),
  'screen-patterns': L('2. パターンを選ぶ（上部）', '2. Choose patterns (top)', '2. 패턴 선택(위쪽)', '2. 选择模板（上部）'),
  'screen-patterns-short': L('2. パターンを選ぶ（下部：ショート動画）', '2. Choose patterns (bottom: short video)', '2. 패턴 선택(아래쪽: 쇼츠 영상)', '2. 选择模板（下部：短视频）'),
  'screen-generation': L('3. 編集設定（グループの一覧と生成ボタン）', '3. Edit settings (groups and the generate button)', '3. 편집 설정(그룹 목록과 생성 버튼)', '3. 编辑设置（分组与生成按钮）'),
  'screen-generation-extras': L('3. 編集設定：音・登壇者紹介・オープニング／クロージング・場面転換', '3. Edit settings: sound, speakers, opening/closing, transitions', '3. 편집 설정: 소리·발표자 소개·오프닝/클로징·장면 전환', '3. 编辑设置：声音、演讲者介绍、片头/片尾与场景转换'),
  'screen-series-options': L('3. 編集設定：シリーズに分ける', '3. Edit settings: split into a series', '3. 편집 설정: 시리즈로 나누기', '3. 编辑设置：分成系列'),
  'screen-progress': L('手順 2 自動編集の分析（進み具合）', 'Step 2 Automatic edit analysis (progress)', '2단계 자동 편집 분석(진행 상황)', '步骤 2 自动编辑分析（进度）'),
  'screen-first-preview': L('1本目の先行プレビュー', 'Early preview of the first video', '첫 영상 미리 보기', '第一段视频的抢先预览'),
  'screen-candidates': L('手順 3 確認・修正：候補の一覧', 'Step 3 Review and edit: candidate list', '3단계 확인·수정: 후보 목록', '步骤 3 检查与修改：候选列表'),
  'screen-series': L('シリーズの候補（前編・後編）', 'Series candidates (part 1 and part 2)', '시리즈 후보(전편·후편)', '系列候选（上篇与下篇）'),
  'screen-review': L('確認・修正：プレビュー・承認・インスペクター・タイムライン', 'Review: preview, approval, inspector and timeline', '확인·수정: 미리 보기·승인·인스펙터·타임라인', '检查与修改：预览、批准、检查器与时间线'),
  'screen-review-panels': L('確認・修正：タイムライン下の3つのパネル', 'Review: three panels below the timeline', '확인·수정: 타임라인 아래의 세 패널', '检查与修改：时间线下方的三个面板'),
  'screen-telops': L('確認・修正：テロップ・場面転換の表', 'Review: telop and scene-change table', '확인·수정: 자막·장면 전환 표', '检查与修改：字幕与场景转换表'),
  'screen-review-ai': L('確認・修正：AI の分析結果', 'Review: AI analysis results', '확인·수정: AI 분석 결과', '检查与修改：AI 分析结果'),
  'screen-export': L('手順 4 成果物：書き出しの完了画面', 'Step 4 Deliverables: export finished', '4단계 결과물: 내보내기 완료 화면', '步骤 4 成果：导出完成画面'),
  'screen-deliverables': L('手順 4 成果物：成果物の一覧', 'Step 4 Deliverables: deliverables list', '4단계 결과물: 결과물 목록', '步骤 4 成果：成果列表'),
};
const descBase = L(
  '実アプリの画面キャプチャ。合成動画とテスト用の日本語書き起こしを使用し、LLM を使わない設定で生成。画面内の費用は計算値で課金実績ではありません。赤い枠と番号は説明用に重ねたもので、番号は本文の表に対応します。',
  'Screen capture of the real app, using a synthetic video, a Japanese test transcript and the no-LLM setting. Costs shown are calculated values, not charges. The red frames and numbers are overlays for this guide and match the table in the text.',
  '실제 앱 화면 캡처. 합성 동영상과 테스트용 일본어 받아쓰기를 사용하고 LLM을 쓰지 않는 설정으로 생성. 화면의 비용은 계산값이며 실제 청구가 아닙니다. 빨간 테두리와 번호는 설명용으로 겹친 것이며 본문 표의 번호와 같습니다.',
  '真实应用的界面截图。使用合成视频、日语测试转写，并以不使用 LLM 的设置生成。界面中的费用为计算值，不是实际计费。红框和编号是为本指南叠加的说明，与正文表格的编号对应。');

const browser = await chromium.launch({ channel: 'msedge', headless: true });
const page = await browser.newPage({ viewport: { width: 1440, height: 1000 }, deviceScaleFactor: 1, locale: languages[lang] });
await page.addInitScript(language => {
  localStorage.setItem('vc.help.tourSeen', '1');
  localStorage.setItem('vc.uiLanguage', language);
  localStorage.setItem('vc.uiTheme', 'light');
}, lang);
const errors = [];
page.on('pageerror', error => errors.push(error.message));
const xml = value => String(value).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&apos;' }[c]));
const api = async (path, body) => {
  const response = await page.request.fetch(base + path, {
    method: body ? 'POST' : 'GET',
    headers: { 'X-VideoCreator': '1' },
    ...(body ? { data: body } : {}),
  });
  if (!response.ok()) throw new Error(`${path}: ${response.status()} ${await response.text()}`);
  return response.json();
};
const waitCandidates = async () => {
  await page.waitForSelector('article.card, #main fluent-message-bar[intent="error"]', { timeout: 600000 });
  const error = page.locator('#main fluent-message-bar[intent="error"]');
  if (await error.count()) throw new Error(`Generation failed: ${await error.innerText()}`);
};
const settle = async () => {
  await page.evaluate(() => document.fonts.ready);
  await page.waitForTimeout(600);
};
const expand = () => page.evaluate(() => document.body.classList.remove('fit'));

// Greys out personal paths and the approval account on the capture PC.
const needles = [repo, homedir()].map(p => p.toLowerCase());
const markPersonal = () => page.evaluate(list => {
  document.querySelectorAll('[data-vc-mask]').forEach(e => e.removeAttribute('data-vc-mask'));
  const hit = s => list.some(n => (s ?? '').toLowerCase().includes(n));
  const mask = el => { if (el.checkVisibility()) el.setAttribute('data-vc-mask', ''); };
  for (const el of document.querySelectorAll('textarea, input')) if (hit(el.value)) mask(el);
  document.querySelectorAll('.appr-badge > span.caption').forEach(mask);
  const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  for (let n = walker.nextNode(); n; n = walker.nextNode()) if (hit(n.nodeValue)) mask(n.parentElement);
}, needles);

// Measures callout boxes in document coordinates (or viewport coordinates for top-layer dialogs).
const measure = (selectors, viewport) => page.evaluate(({ selectors, viewport }) => selectors.map(sel => {
  const el = document.querySelector(sel);
  if (!el) return { sel, missing: true };
  const r = el.getBoundingClientRect();
  if (!r.width || !r.height) return { sel, missing: true };
  const safe = el.cloneNode(true);
  safe.querySelectorAll('[data-vc-mask]').forEach(node => node.remove());
  const label = (safe.hasAttribute('data-vc-mask') ? '' : safe.getAttribute('aria-label') || safe.querySelector('h2,h3,b,label')?.textContent || safe.textContent || '')
    .trim().replace(/\s+/g, ' ').slice(0, 32);
  return { sel, label, x: r.x + (viewport ? 0 : scrollX), y: r.y + (viewport ? 0 : scrollY), w: r.width, h: r.height };
}), { selectors, viewport });

const shot = async (name, callouts, { clip, viewport = false } = {}) => {
  await settle();
  if (!viewport) await page.evaluate(() => scrollTo(0, 0));
  await markPersonal();
  const boxes = await measure(callouts, viewport);
  const missing = boxes.filter(b => b.missing).map(b => b.sel);
  if (missing.length) throw new Error(`${name}: callout target not found: ${missing.join(', ')}`);
  const png = await page.screenshot({
    ...(viewport ? {} : { fullPage: true }),
    ...(clip ? { clip } : {}),
    mask: [page.locator('[data-vc-mask]')],
    maskColor: '#c8c8c8',
    animations: 'disabled',
    caret: 'hide',
  });
  const width = png.readUInt32BE(16), height = png.readUInt32BE(20), top = 48;
  const ox = clip?.x ?? 0, oy = clip?.y ?? 0;
  const placed = [];
  const marks = boxes.map((b, i) => {
    const x = Math.max(2, b.x - ox - 3), y = Math.max(2, b.y - oy - 3);
    const w = Math.min(width - x - 2, b.w + 6), h = Math.min(height - y - 2, b.h + 6);
    if (w < 4 || h < 4 || x > width || y > height) throw new Error(`${name}: callout ${i + 1} (${b.sel}) is outside the capture.`);
    // Keep each badge touching its own box: try the left edge, then the corners, then the right edge.
    const fit = ([px, py]) => [Math.min(width - 15, Math.max(15, px)), Math.min(top + height - 15, Math.max(top + 15, py))];
    const free = ([px, py]) => !placed.some(p => Math.abs(p[0] - px) < 30 && Math.abs(p[1] - py) < 30);
    const options = [...(b.h < 48 && x >= 34 ? [[x - 17, top + y + h / 2]] : []), [x, top + y], [x + w, top + y], [x + w + 17, top + y + h / 2],
      [x, top + y + h], [x + w, top + y + h]].map(fit);
    let [cx, cy] = options.find(free) ?? options[0];
    for (let n = 0; n < 40 && !free([cx, cy]); n++) cy = Math.min(top + height - 15, cy + 30);
    placed.push([cx, cy]);
    return `<rect x="${x}" y="${top + y}" width="${w}" height="${h}" rx="6" fill="none" stroke="#c50f1f" stroke-width="3"/>` +
      `<circle cx="${cx}" cy="${cy}" r="14" fill="#c50f1f" stroke="#fff" stroke-width="2"/>` +
      `<text x="${cx}" y="${cy + 5}" text-anchor="middle" font-family="Segoe UI, sans-serif" font-size="15" font-weight="700" fill="#fff">${i + 1}</text>`;
  }).join('');
  const legend = boxes.map((b, i) => `${i + 1} ${b.label || '—'}`).join(' / ');
  const title = titles[name];
  writeFileSync(resolve(output, `${name}.svg`),
    `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${width} ${height + top}" width="${width}" height="${height + top}" role="img" aria-labelledby="title desc">` +
    `<title id="title">${xml(title)}</title><desc id="desc">${xml(`${descBase} ${legend}`)}</desc>` +
    `<rect width="100%" height="100%" fill="#f5f5f5"/><text x="16" y="31" font-family="Segoe UI, Yu Gothic UI, Malgun Gothic, Microsoft YaHei UI, sans-serif" font-size="17" font-weight="600" fill="#242424">${xml(title)}</text>` +
    `<image x="0" y="${top}" width="${width}" height="${height}" href="data:image/png;base64,${png.toString('base64')}"/>${marks}</svg>\n`);
  console.log(`Captured ${lang}/${name}: ${width}x${height}, ${boxes.length} callouts`);
};
const docBox = sel => page.evaluate(sel => {
  const r = document.querySelector(sel).getBoundingClientRect();
  return { x: r.x + scrollX, y: r.y + scrollY, width: r.width, height: r.height, bottom: r.bottom + scrollY };
}, sel);
const span = async (topSel, bottomSel, pad = 12, left = 0, width = 1440) => {
  const a = await docBox(topSel), b = await docBox(bottomSel);
  return { x: left, y: Math.max(0, a.y - pad), width, height: b.bottom - a.y + pad * 2 };
};

try {
  await page.goto(base);
  const settings = await api('/api/settings');
  const projects = await api('/api/projects');
  if (projects.length !== 1 || projects[0].id !== 'guide-demo' ||
      !settings.local_only || settings.transmission?.asr_endpoint !== 'http://127.0.0.1:1')
    throw new Error('Capture requires the isolated guide-demo seed, LocalOnly=true and ASR endpoint http://127.0.0.1:1/.');
  await page.waitForSelector('.project-card');
  await page.waitForSelector('#provider');
  await shot('screen-home', ['.brand', '#provider', '#settings-btn', '#theme-toggle', '#ui-language', '#name',
    '#new-video-language', '#new fluent-button', '.project-card', '.project-card .del'], { viewport: true });

  await page.locator('#settings-btn').click();
  await page.waitForSelector('#pdirPath');
  await shot('screen-settings', ['#llm-label + *', '#llm', '#aiFoundry', '#aiCopilot', '#pdirLabel', '#settings-close'], { viewport: true });
  await page.locator('#help-settings').scrollIntoViewIfNeeded();
  await page.locator('#settings-dialog').evaluate(element => {
    const dialog = element.shadowRoot.querySelector('dialog');
    dialog.scrollTop = dialog.scrollHeight;
  });
  await shot('screen-settings-storage', ['#pdirNow', '#pdirRestore', '#pdirPath', '#pdirBrowse', '#pdirMove', '#pdirCheck',
    '#helpTips', '#helpTour', '#replay-tour', '#settings-body > dl.facts', '#bg-settings'], { viewport: true });
  await page.locator('#settings-close').click();

  await page.goto(base + '/#/p/guide-demo/settings');
  await page.waitForSelector('.rights');
  if (await page.locator('.rights:not([disabled])').count()) await page.locator('.rights:not([disabled])').click();
  await page.waitForSelector('.rights[disabled]');
  await page.locator('#orientation fluent-radio[value="portrait"]').click();
  await page.waitForFunction(() => document.querySelector('#orientation fluent-radio[value="portrait"]')?.checked);
  await page.waitForTimeout(1200);
  await shot('screen-project', ['#steps', '#rename', '#project-video-language', 'section:has(#h-src)', 'section:has(#h-pat)',
    'section:has(#h-gen)', '#h-gen .step-toggle-icon', '#gen']);

  await expand();
  await shot('screen-assets', ['#drop', '#pick', '#meetingNew', 'section:has(#h-src) details', '.asset', '.rights'],
    { clip: await span('section:has(#h-src)', 'section:has(#h-src) .rights', 16, 16, 420) });
  await shot('screen-patterns', ['#presets', '.preset-radio[data-id="P4"]', '.preset-radio[data-id="P4"] .badges',
    '.preset-radio[data-id="P4"] dl.facts', '.preset:has(.preset-radio[data-id="P4"]) > .caption'],
    { clip: await span('section:has(#h-pat)', '.preset:has(.preset-radio[data-id="P4"])', 16, 400, 520) });
  await shot('screen-patterns-short', ['.preset-radio[data-id="P14"]', '#shortMode', '#shortMode fluent-radio[value="with"]', '#short-help'],
    { clip: await span('.preset:has(.preset-radio[data-id="P14"])', 'section:has(#short-title)', 16, 400, 520) });
  const gen = await docBox('section:has(#h-gen)');
  await shot('screen-generation', ['[data-group="trim"]',
    '#orientation', '#peopleFocus', '[data-group="series"]', '[data-group="scope"]', '[data-group="sound"]', '[data-group="speaker"]', '[data-group="engage"]',
    '[data-group="pack"]', '[data-group="analysis"]', '#transmission', '#costInfo', '#gen'],
    { clip: { x: gen.x - 16, y: gen.y - 16, width: gen.width + 32, height: gen.height + 32 } });
  await page.locator('[data-group="engage"]').evaluate(d => { d.open = false; });
  for (const g of ['sound', 'speaker', 'pack']) {
    const toggle = page.locator(`[data-group="${g}"] > :first-child`).first();
    if (!(await page.locator(`[data-group="${g}"]`).evaluate(e => e.open ?? e.querySelector('[aria-expanded]')?.getAttribute('aria-expanded') === 'true')))
      await toggle.click();
  }
  await page.waitForTimeout(500);
  await shot('screen-generation-extras', ['#bgm', '#sfx', '#maskWords', '#useSharedBgm', '#speakerEnabled', '#openingSw', '#closingSw',
    '#cardsSw', '#sceneDescriptionsSw', '#todayAgendaSw', '#tsukkomi', '#kitForm', '#cardMake'],
    { clip: await span('[data-group="sound"]', '[data-group="pack"]', 16, gen.x - 16, gen.width + 32) });

  await page.goto(base + '/#/p/guide-demo/settings');
  await page.waitForSelector('#gen');
  await page.locator('#gen').click();
  await page.waitForURL(/#\/job\//);
  await page.waitForSelector('#stages .stage[aria-current="step"]');
  await shot('screen-progress', ['.job-progress-head', '#jobBar', '#elapsed', '#stages', '#cancel', 'section.card:has(#stages) + section.card']);
  const jobId = page.url().split('/').pop();
  await page.waitForSelector('#firstSeriesPlayer video', { timeout: 600000 });
  await shot('screen-first-preview', ['#jobReview', '#firstSeriesHint', '#firstSeriesPlayer video'],
    { clip: await span('#jobReview', '#firstSeriesPreview', 16, 12, 720) });
  if (!await page.locator('#stages .stage[aria-current="step"]').count())
    throw new Error('The first preview was not captured while generation was still running.');
  await page.locator('#jobReview').click();
  await waitCandidates();
  await page.waitForSelector('article.card .appr-btn', { timeout: 600000 });
  await page.waitForSelector('#workProgress > p[role="status"]', { state: 'detached', timeout: 600000 });
  const candidates = await api(`/api/jobs/${jobId}/candidates`);
  if (!candidates.length || candidates.some(c => c.preview.qa.some(q => q.check_id.startsWith('H-') && q.status === 'fail')))
    throw new Error('No usable preview candidates.');
  await page.locator('.safe-toggle').click();
  await shot('screen-candidates', ['#steps', '#patternBar', '.safe-toggle', '#main fluent-anchor-button[href*="/settings"]', '#workProgress',
    'article.card .badges', 'article.card .phone', 'article.card .scores', 'article.card details', 'article.card fluent-anchor-button',
    'article.card .appr-btn', 'article.card .exp-pick', '#batchBox', '#chips', '#instr', '#regen']);

  await page.locator('article.card fluent-anchor-button').first().click();
  await page.waitForSelector('input.telop');
  await page.locator('#pv video').evaluate(async video => {
    if (video.readyState < 1) await new Promise(resolve => video.addEventListener('loadedmetadata', resolve, { once: true }));
    video.currentTime = 2;
    await new Promise(resolve => video.addEventListener('seeked', resolve, { once: true }));
  });
  await page.locator('.tl-lane.tl-t1 .tl-item').first().click();
  await page.waitForTimeout(800);
  const timeline = await docBox('section.nle-timeline');
  await shot('screen-review', ['#videoSel', '#nextVideo', '.safe-toggle', '#pv', '.tl-transport', '#repreview', '#inspector',
    '.tl-tools', '.tl-heads', '.tl-lane.tl-t1', '.tl-lane.tl-v1', '.tl-navigation', '.nle-approval'],
    { clip: { x: 0, y: 160, width: 1440, height: timeline.bottom - 160 + 16 } });
  const left = await docBox('.audio-panel'), qa = await docBox('.qa-panel');
  await shot('screen-review-panels', ['.audio-panel > summary', '#bgmSel', '#sfxSw', '.audio-panel > .stack > details:nth-of-type(2)',
    '[data-adj]', '.audio-panel > .stack > details:first-of-type', '.qa-panel > summary', '#qaApproveAll', '#qaRepair, .qa-panel p.pass',
    '.qa-panel .qa-passed', '.telop-panel > summary'],
    { clip: { x: 0, y: left.y - 16, width: 1440, height: Math.max(left.bottom, qa.bottom) - left.y + 32 } });
  const telop = await docBox('.telop-panel'), opt = await docBox('section.opt-panel');
  await shot('screen-telops', ['.telop-panel .telop-bulk', '.telop-panel table.list thead', '.telop-panel table.list tbody tr fluent-switch',
    '.telop-panel table.list tbody tr input[type="number"]', 'input.telop', '.evidence-select', '.telop-panel .telop-search'],
    { clip: { x: telop.x - 16, y: telop.y - 16, width: telop.width + 32, height: Math.min(opt.y - telop.y + 8, 1100) } });
  await shot('screen-review-ai', ['#opt-title', 'section.opt-panel > * fluent-button, section.opt-panel fluent-button', '#opt-scenes', '.clip-tr', '#opt-names', '#properNouns', '#opt-sfx'],
    { clip: { x: opt.x - 16, y: opt.y - 16, width: opt.width + 32, height: opt.height + 32 } });

  await page.locator('#export').click();
  await page.waitForURL(/#\/render\//);
  await page.waitForSelector('.folder-open', { timeout: 600000 });
  const renderId = page.url().split('/').pop();
  const result = await api(`/api/renders/${renderId}`);
  if (!result.render.qa.filter(q => q.check_id.startsWith('H-')).every(q => q.status === 'pass'))
    throw new Error('Final hard QA failed.');
  const outputs = new Map();
  for (const key of ['mp4', 'srt', 'ass', 'editplan', 'metadata', 'thumb1', 'thumb2', 'thumb3']) {
    if (!result.render.outputs[key]) throw new Error(`Missing ${key}`);
    const response = await page.request.get(`${base}/api/renders/${renderId}/files/${key}`);
    const body = await response.body();
    if (!response.ok() || !body.length) throw new Error(`Unreadable ${key}`);
    outputs.set(key, body);
  }
  const plan = JSON.parse(outputs.get('editplan').toString('utf8'));
  if (plan.canvas.width !== 1080 || plan.canvas.height !== 1920 || !plan.timeline.length)
    throw new Error('Unexpected editplan output shape.');
  if (!/\d\d:\d\d:\d\d,\d{3} --> \d\d:\d\d:\d\d,\d{3}/.test(outputs.get('srt').toString('utf8')) ||
      !outputs.get('ass').toString('utf8').includes('[Events]'))
    throw new Error('Invalid subtitle output.');
  for (const key of ['thumb1', 'thumb2', 'thumb3'])
    if (outputs.get(key).subarray(0, 8).toString('hex') !== '89504e470d0a1a0a') throw new Error(`Invalid PNG: ${key}`);
  const probe = JSON.parse(execFileSync(resolve(repo, 'tools/ffmpeg/bin/ffprobe.exe'), [
    '-v', 'error', '-show_entries', 'stream=codec_name,width,height,sample_rate,channels:format=duration', '-of', 'json', result.render.path,
  ], { encoding: 'utf8' }));
  if (!probe.streams.some(s => s.codec_name === 'h264' && s.width === 1080 && s.height === 1920) ||
      !probe.streams.some(s => s.codec_name === 'aac' && s.sample_rate === '48000' && s.channels === 2) ||
      Number(probe.format.duration) < 25 || Number(probe.format.duration) > 35)
    throw new Error('Final MP4 does not meet the documented P4 format.');
  await page.waitForTimeout(1500);
  const artifact = await docBox('section.artifact-body');
  await shot('screen-export', ['#main > div.row:first-child > div.row', '#main > fluent-message-bar', '.artifact-video .phone', '.artifact-path',
    '.path-copy', '.folder-open', '.artifact-post .post-block', '.artifact-post .post-block + .post-block', '.post-again',
    'details.artifact-files', '.artifact-reload'], { clip: { x: 0, y: 0, width: 1440, height: artifact.bottom + 16 } });
  await page.goto(`${base}/#/job/${jobId}/exports`);
  await page.waitForSelector('article.export-item');
  await page.waitForTimeout(2500);
  const second = await docBox('article.export-item:nth-child(2)');
  await shot('screen-deliverables', ['#main > div.row:first-child fluent-anchor-button', '#workProgress', '#nextReview', '#workProgress ol.video-status',
    'article.export-item .approval', 'article.export-item fluent-anchor-button', 'article.export-item .export-result', 'article.export-item:nth-child(2)'],
    { clip: { x: 0, y: 0, width: 1440, height: second.bottom + 16 } });

  await page.goto(base + '/#/p/guide-demo/settings');
  await page.waitForSelector('#seriesSw');
  await page.locator('#seriesSw').click();
  await page.waitForFunction(() => /2/.test(document.querySelector('#gen').textContent));
  await expand();
  const seriesBox = await docBox('[data-group="series"]');
  await shot('screen-series-options', ['[data-group="series"] > summary', '#seriesSw', '#partCount', '#partMin', '#seriesInfo'],
    { clip: { x: gen.x - 16, y: seriesBox.y - 16, width: gen.width + 32, height: seriesBox.height + 32 } });
  // Series chapters get AI-written heading summaries, so without an AI connection generation must stop with E-TELOP-SUMMARY.
  await page.goto(base + '/#/p/guide-demo/settings');
  await page.waitForSelector('#gen');
  await page.locator('#gen').click();
  await page.waitForURL(/#\/job\//);
  const seriesJobId = page.url().split('/').pop();
  let seriesJob;
  for (let i = 0; i < 600 && !['failed', 'done', 'ready', 'cancelled'].includes((seriesJob = await api(`/api/jobs/${seriesJobId}`)).status); i++)
    await page.waitForTimeout(1000);
  if (!JSON.stringify(seriesJob).includes('E-TELOP-SUMMARY'))
    throw new Error(`Series without AI did not stop with E-TELOP-SUMMARY: ${seriesJob.status}`);
  if (errors.length) throw new Error(errors.join('\n'));
  console.log(`PASS (${lang}): real local generation, preview, final hard QA, 8 output keys, series without AI stops with E-TELOP-SUMMARY, no browser errors. Job=${jobId}; Render=${renderId}; Series=${seriesJobId}`);
} finally {
  await browser.close();
}
