// UI fixtures only: the review screen lists every editable AI analysis result and sends the matching edit / 「Copilotで最適化」 request.
// Plan edits and the optimizer's validation are tested by AnalysisEditTests and the QA tests.
import assert from 'node:assert/strict';
import { chromium } from 'playwright';

const base = process.argv[2] ?? 'http://127.0.0.1:18767';
const browser = await chromium.launch({ channel: 'msedge', headless: true });
const context = await browser.newContext({ locale: 'ja-JP', viewport: { width: 1600, height: 1100 } });
await context.addInitScript(() => localStorage.setItem('vc.help.tourSeen', '1'));
const page = await context.newPage();
const errors = [], patches = [], optimizes = [];
page.on('pageerror', e => errors.push(e.message));
let count = 0;
const check = (ok, name) => { assert.ok(ok, name); count++; console.log(`PASS ${name}`); };
const plan = {
  editplan_id: 'ep-o', project_id: 'p-o', preset: { id: 'P4', version: '1.0' },
  timeline: [
    { clip_id: 'c1', asset_id: 'a', src_in: 0, src_out: 10, speed: 1, role: 'body', reframe: { mode: 'blur_bg' }, transition_sec: 0 },
    { clip_id: 'c2', asset_id: 'a', src_in: 10, src_out: 20, speed: 1, role: 'body', reframe: { mode: 'face' }, transition_sec: 0.3, pip: { asset_id: 'a' } },
  ],
  audio: { master: 'a', sfx_enabled: true, sfx: [{ kind: 'pop', t: 2, gain_db: -3 }, { kind: 'whoosh', t: 12, gain_db: 0 }] },
  inserts: [], today_agenda: [{ start: 0, title: '導入' }, { start: 10, title: 'まとめ' }], scene_descriptions: null,
  program_name: '番組', proper_nouns: ['Copilot'],
  demo: { title: 'デモ', steps: [{ number: 1, start: 0, end: 10, title: '開く' }], fast: [], frames: [], overview_end: 0, summary_start: 20 },
  telops: [
    { id: 't1', type: 'emphasis', start: 1, end: 3, text: '強調', enabled: true, approved: true, source_word_ids: ['w'] },
    { id: 'h1', type: 'headline', start: 2, end: 10, text: '会場の移動に苦労しました。', enabled: true, approved: true, source_word_ids: [], summary_source: { t0: 0, t1: 10 } },
  ],
  provenance: { job_id: 'job-o', candidate_id: 'c-o' },
};
const view = () => ({ plan, plan_hash: 'h', qa: [], final_render_stale: false, preview_stale: false });
try {
  await page.route('**/api/**', async route => {
    const request = route.request(), path = new URL(request.url()).pathname;
    if (path === '/api/jobs/job-o') return route.fulfill({ json: { id: 'job-o', project_id: 'p-o', status: 'ready' } });
    if (path === '/api/jobs/job-o/candidates') return route.fulfill({ json: [{ candidate: { id: 'c-o', rank: 1, edit_plan_id: 'ep-o' } }] });
    if (path === '/api/projects/p-o') return route.fulfill({ json: { assets: [{ id: 'a', path: 'source.mp4' }] } });
    if (path === '/api/projects/p-o/workflow-state') return route.fulfill({ json: {} });
    if (path === '/api/assets/a/transcript') return route.fulfill({ json: { words: [{ id: 'w', speaker: 0, text: '強調', t0: 1, t1: 3 }], sentences: [] } });
    if (path === '/api/bgm' || path === '/api/presets') return route.fulfill({ json: [] });
    if (path === '/api/health' || path === '/api/settings') return route.fulfill({ json: {} });
    if (path === '/api/editplans/ep-o/optimize') {
      optimizes.push(request.postDataJSON());
      plan.timeline[1].transition_sec = 0.5;
      return route.fulfill({ json: { repair: { repair_id: 'qr_1', changes: [{ check_id: 'scenes', target: 'c2', kind: 'scene', method: 'ai', before: '0.3', after: '0.5', needs_approval: false }],
        skipped: [{ check_id: 'sfx', target: '1', reason: '自動チェック S-15 が悪化するため採用しませんでした' }], llm: 'x', fixed_count: 1 }, result: { ...view(), preview_stale: true } } });
    }
    if (path === '/api/editplans/ep-o/qa/repair/qr_1/undo') { plan.timeline[1].transition_sec = 0.3; return route.fulfill({ json: view() }); }
    if (path === '/api/editplans/ep-o') {
      if (request.method() === 'PATCH') patches.push(...request.postDataJSON().ops);
      return route.fulfill({ json: view() });
    }
    return route.continue();
  });
  await page.goto(`${base}/#/ep/ep-o`);
  await page.waitForSelector('.opt-panel');
  const text = await page.locator('.opt-panel').textContent();
  for (const label of ['場面と場面転換', '見出し・章', '番組名・固有名詞', '効果音', 'デモの構成']) check(text.includes(label), `Section "${label}" is listed`);
  check(await page.locator('[data-optimize]').count() === 7, 'Every section, the telops and "all" have a Copilot button');
  check(await page.locator('select.clip-tr').count() === 1, 'Only joins between scenes have a scene-change control');
  check(await page.locator('input.chapter-title').count() === 2 && !text.includes('シーンの説明') && !text.includes('章（前編・後編）')
    && await page.locator('input.sfx-gain').count() === 2 && await page.locator('input.demo-step').count() === 1, 'Only today’s topics are editable under headings and chapters');
  check(await page.locator('input.chapter-title').first().getAttribute('maxlength') === '72'
    && await page.locator('input.telop[data-id="h1"]').getAttribute('maxlength') === '72', 'Summary inputs accept longer half-width sentences');
  check((await page.locator('[data-evidence="h1"]').textContent()).includes('本編 0.0〜10.0 秒')
    && await page.locator('select.evidence-select[data-id="h1"]').count() === 0, 'Summary evidence displays the source interval, not a quotation selector');

  await page.locator('select.clip-tr').selectOption('0.6');
  await page.waitForFunction(() => true);
  await page.locator('input.chapter-title[data-target="agenda:1"]').fill('結論');
  await page.locator('input.chapter-title[data-target="agenda:1"]').press('Tab');
  await page.locator('#properNouns').fill('Copilot\nAzure');
  await page.locator('#properNouns').press('Tab');
  await page.locator('input.sfx-gain[data-id="0"]').fill('-6');
  await page.locator('input.sfx-gain[data-id="0"]').press('Tab');
  await page.locator('[data-sfx-del="1"]').click();
  await page.locator('input.demo-step[data-id="1"]').fill('開く操作');
  await page.locator('input.demo-step[data-id="1"]').press('Tab');
  await page.locator('input.telop-time[data-id="t1"][data-edge="end"]').fill('3.5');
  await page.locator('input.telop-time[data-id="t1"][data-edge="end"]').press('Tab');
  await page.waitForFunction(() => document.querySelector('.opt-panel'));
  const ops = Object.fromEntries(patches.map(p => [p.op + (p.target ? `:${p.target}` : ''), p]));
  check(ops['set_clip_transition:c2']?.value === 0.6, 'Scene change edit sends set_clip_transition');
  check(ops['set_chapter_title:agenda:1']?.text === '結論', 'Chapter edit sends set_chapter_title');
  check(ops.set_proper_nouns?.text === 'Copilot\nAzure', 'Proper nouns edit sends set_proper_nouns');
  check(ops['set_sfx_event:0']?.value === -6 && ops['delete_sfx_event:1'], 'Sound effect level and delete are sent');
  check(ops['set_demo_step:1']?.text === '開く操作', 'Demo step edit sends set_demo_step');
  check(ops['set_telop_time:t1']?.value === 1 && ops['set_telop_time:t1']?.value2 === 3.5, 'Telop time edit sends start and end');

  await page.locator('[data-optimize="scenes"]').click();
  await page.waitForSelector('#optMsg .qa-result');
  check(optimizes[0].section === 'scenes', 'Section button requests that section only');
  const result = await page.locator('#optMsg').textContent();
  check(result.includes('1 件を最適化しました') && result.includes('0.3') && result.includes('0.5'), 'Result shows the applied change as a diff');
  check(result.includes('1 件は採用しませんでした'), 'Rejected proposals are counted');
  await page.locator('#optUndo').click();
  await page.waitForFunction(() => !document.querySelector('#optMsg .qa-result'));
  check(await page.locator('select.clip-tr').inputValue() === '0.3', 'Undo restores the previous plan');
  await page.locator('[data-optimize="all"]').click();
  await page.waitForSelector('#optMsg .qa-result');
  check(optimizes[1].section === 'all', 'The top button optimizes every section');
  check(errors.length === 0, `No browser errors: ${errors.join('; ')}`);
  console.log(`${count}/${count} UI checks passed (mock API fixtures)`);
} finally {
  await browser.close();
}
