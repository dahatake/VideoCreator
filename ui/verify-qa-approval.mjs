// UI fixtures only; persistence, concurrency validation and export gates are tested by QaApprovalTests.
import assert from 'node:assert/strict';
import { chromium } from 'playwright';

const base = process.argv[2] ?? 'http://127.0.0.1:18767';
const browser = await chromium.launch({ channel: 'msedge', headless: true });
const page = await browser.newPage({ locale: 'ja-JP', viewport: { width: 1440, height: 1100 } });
await page.addInitScript(() => localStorage.setItem('vc.help.tourSeen', '1'));
const errors = [], calls = [];
page.on('pageerror', e => errors.push(e.message));
let count = 0, rejectNext = false, revision = 1;
let candidateApproval = { at: '2026-11-10T00:00:00Z', by: 'UI fixture', stale: true };
const check = (ok, name) => { assert.ok(ok, name); count++; console.log(`PASS ${name}`); };
const plan = {
  editplan_id: 'ep-qa', project_id: 'p-qa', preset: { id: 'P4', version: '1.0' },
  timeline: [{ clip_id: 'c', asset_id: 'a', src_in: 0, src_out: 30, speed: 1, role: 'body', reframe: {} }],
  audio: { master: 'a', sfx_enabled: false, sfx: [] }, inserts: [],
  telops: [{ id: 't', type: 'caption', start: 1, end: 1.1, text: 'これは長い字幕です', enabled: true, approved: false, source_word_ids: [] }],
  provenance: { job_id: 'job-qa', candidate_id: 'c-qa' },
};
const longEvidence = `${'長い根拠発話'.repeat(18)}${'UnbrokenText'.repeat(16)}`;
plan.telops.push({ id: 'em', type: 'emphasis', start: 1.2, end: 1.8, text: '強調', enabled: true, approved: true, source_word_ids: ['w'] });
plan.telops.push(...Array.from({ length: 28 }, (_, n) => ({
  ...plan.telops[0], id: `row-${n}`, type: n === 0 ? 'tsukkomi' : 'caption', start: n + 3, end: n + 3.9, approved: n !== 0,
})));
plan.inserts.push({ id: 'card', kind: 'card', at: 2, duration: 2, text: '場面転換', path: `${'longfilename'.repeat(16)}.png`, enabled: true, approved: false });
plan.inserts.push({ id: 'later-card', kind: 'card', at: 23, duration: 2, text: 'まとめ', enabled: true, approved: true });
plan.ticker = { items: [{ id: 'news', text: '速報', source_url: 'https://example.test/news', enabled: true, approved: false }] };
const results = [
  { check_id: 'H-08', status: 'fail', message: '未承認テロップ', measured: '1', threshold: '0',
    items: [{ target: 't', kind: 'telop', detail: '未承認', start: 1, end: 1.1 }], advice: { repair: 'manual', recommendation: '内容を確認してください' } },
  { check_id: 'H-09', status: 'fail', message: '権利確認', measured: '未確認', threshold: '確認済み' },
  { check_id: 'S-01', status: 'warn', message: '字幕速度', measured: '100cps', threshold: '6cps' },
  { check_id: 'H-01', status: 'pass', message: '尺', measured: '30', threshold: 'range' },
  { check_id: 'H-02', status: 'not_run', message: '解像度', measured: '未実施', threshold: '1080x1920' },
].map(q => ({ ...q, review_hash: `${q.check_id}-result` }));
const refreshH08 = () => {
  const q = results.find(q => q.check_id === 'H-08');
  q.items = [
    ...plan.telops.filter(t => t.enabled && !t.approved).map(t => ({ target: t.id, kind: 'telop', detail: '未承認', start: t.start, end: t.end })),
    ...plan.inserts.filter(i => i.enabled && i.kind === 'card' && i.text && !i.approved).map(i => ({ target: i.id, kind: 'insert', detail: '未承認' })),
    ...plan.ticker.items.filter(i => i.enabled && !i.approved).map(i => ({ target: i.id, kind: 'ticker', detail: '未承認' })),
  ];
  q.status = q.items.length || candidateApproval?.stale ? 'fail' : 'pass';
  q.measured = candidateApproval?.stale ? '候補の承認は編集後に失効しています' : String(q.items.length);
  q.review_hash = `H-08-${revision}-${q.status}-${q.items.map(i => i.target).join('-')}`;
};
const changed = () => {
  revision++;
  results.forEach(q => delete q.review_approval);
  if (candidateApproval) candidateApproval = { ...candidateApproval, stale: true };
  refreshH08();
};
refreshH08();
const view = (previewStale = false) => ({ plan, plan_hash: `plan-${revision}`, qa: results,
  approval: candidateApproval, final_render_stale: false, preview_stale: previewStale });
try {
  await page.route('**/api/**', async route => {
    const request = route.request(), path = new URL(request.url()).pathname;
    if (path === '/api/jobs/job-qa') return route.fulfill({ json: { id: 'job-qa', project_id: 'p-qa', status: 'ready' } });
    if (path === '/api/jobs/job-qa/candidates') return route.fulfill({ json: [{
      candidate: { id: 'c-qa', rank: 1, edit_plan_id: 'ep-qa' },
    }] });
    if (path === '/api/projects/p-qa') return route.fulfill({ json: { assets: [{ id: 'a', path: 'source.mp4' }] } });
    if (path === '/api/projects/p-qa/workflow-state') return route.fulfill({ json: {} });
    if (path === '/api/assets/a/transcript') return route.fulfill({ json: {
      words: [{ id: 'w', speaker: 0, text: longEvidence, t0: 1.2, t1: 1.8 }],
      sentences: [{ speaker: 0, text: longEvidence, t0: 1.2, t1: 1.8, first_word: 0, last_word: 0 }],
    } });
    if (path === '/api/bgm' || path === '/api/presets' || path === '/api/health' || path === '/api/settings') {
      return route.fulfill({ json: ['/api/bgm', '/api/presets'].includes(path) ? [] : {} });
    }
    if (path === '/api/editplans/ep-qa/qa/approval') {
      const body = request.postDataJSON();
      calls.push(body);
      assert.equal(request.headers()['x-videocreator'], '1');
      assert.equal(request.method(), 'PUT');
      assert.equal(body.plan_hash, `plan-${revision}`);
      if (rejectNext) {
        rejectNext = false;
        return route.fulfill({ status: 409, json: { error: { code: 'E-QA-STALE', message: 'チェック結果が変更されています。再読み込みしてください' } } });
      }
      for (const target of body.checks) {
        const q = results.find(q => q.check_id === target.check_id);
        assert.ok(q && q.status !== 'not_run');
        assert.equal(q.review_hash, target.result_hash);
      }
      let previewStale = false;
      if (body.approve_all) {
        assert.equal(body.approved, true);
        assert.equal(body.checks.length, results.filter(q => q.status !== 'not_run').length);
        previewStale = plan.telops.some(t => !t.approved) || plan.inserts.some(i => i.kind === 'card' && !i.approved)
          || plan.ticker.items.some(i => !i.approved);
        plan.telops.forEach(t => { t.approved = true; });
        plan.inserts.filter(i => i.kind === 'card').forEach(i => { i.approved = true; });
        plan.ticker.items.forEach(i => { i.approved = true; });
        if (previewStale) changed();
        if (candidateApproval) candidateApproval = { ...candidateApproval, stale: false };
        refreshH08();
        results.filter(q => q.status !== 'not_run').forEach(q => { q.review_approval = { at: '2026-11-10T00:00:00Z', by: 'UI fixture' }; });
      } else {
        for (const target of body.checks) {
          const q = results.find(q => q.check_id === target.check_id);
          if (body.approved) q.review_approval = { at: '2026-11-10T00:00:00Z', by: 'UI fixture' };
          else delete q.review_approval;
        }
      }
      return route.fulfill({ json: view(previewStale) });
    }
    if (path === '/api/editplans/ep-qa') {
      if (request.method() === 'PATCH') {
        const [op] = request.postDataJSON().ops;
        if (op.op === 'replace_text' || op.op === 'replace_card_text') {
          const items = op.op === 'replace_text' ? plan.telops : plan.inserts;
          Object.assign(items.find(i => i.id === op.target), { text: op.text, approved: true });
        } else if (op.op === 'approve' && op.target === 't') {
          plan.telops[0].approved = true;
        } else if (op.op === 'approve_card' && op.target === 'card') {
          plan.inserts[0].approved = true;
        } else if (op.op === 'approve_all_tsukkomi') {
          plan.telops.find(t => t.id === 'row-0').approved = true;
        } else {
          assert.fail(`Unexpected edit: ${JSON.stringify(op)}`);
        }
        changed();
      }
      return route.fulfill({ json: view() });
    }
    return route.continue();
  });
  await page.goto(`${base}/#/ep/ep-qa`);
  await page.waitForSelector('#qaApproveAll');
  check((await page.locator('#qaApprovalCount').textContent()).includes('0 / 4'), 'Only executed checks count toward approvals');
  check((await page.locator('.qa-review').textContent()).includes('テロップ・カード・速報も承認'), 'Bulk content approval is explicit');
  await page.locator('[data-qa-approve="S-01"]').click();
  await page.waitForFunction(() => document.querySelector('#qaApprovalCount')?.textContent.includes('1 / 4'));
  check(calls[0].checks.length === 1 && calls[0].checks[0].check_id === 'S-01', 'Individual approval submits only the selected check');
  check(!calls[0].approve_all && await page.locator('[data-approve="t"]').count() === 1, 'Individual approval leaves content unapproved');
  check((await page.locator('[data-check="S-01"]').textContent()).includes('承認済み'), 'Approved warning stays visible with approval state');
  check((await page.locator('[data-check="S-01"] .qa-status').textContent()) === '警告', 'Approval does not turn a warning into a pass');
  await page.reload();
  await page.waitForFunction(() => document.querySelector('#qaApprovalCount')?.textContent.includes('1 / 4'));
  check((await page.locator('[data-qa-approve="S-01"]').textContent()).includes('取り消す'), 'Reload restores the saved approval control');
  await page.locator('[data-qa-approve="S-01"]').click();
  await page.waitForFunction(() => document.querySelector('#qaApprovalCount')?.textContent.includes('0 / 4'));
  check(calls.at(-1).approved === false, 'Approval can be withdrawn');
  await page.locator('#qaApproveAll').click();
  await page.waitForFunction(() => document.querySelector('#qaApprovalCount')?.textContent.includes('4 / 4'));
  check(calls.at(-1).approve_all && calls.at(-1).checks.length === 4 && !calls.at(-1).checks.some(q => q.check_id === 'H-02'), 'Bulk approval includes all performed checks and excludes unrun checks');
  check(await page.locator('#qaApproveAll').getAttribute('disabled') !== null, 'Bulk approval is disabled when no checks remain');
  check(await page.locator('#export').getAttribute('disabled') !== null && (await page.locator('[data-check="H-09"] .qa-status').textContent()) === '不合格', 'Unrelated hard failures still block export');
  check(await page.locator('[data-approve="t"], [data-approve-card="card"], [data-approve-ticker="news"]').count() === 0, 'Bulk approval updates captions, cards and ticker items');
  check(results.find(q => q.check_id === 'H-08').status === 'pass' && !candidateApproval.stale, 'Bulk approval clears H-08 and refreshes the candidate');
  check((await page.locator('main').textContent()).includes('プレビューが古くなっています'), 'Content approval marks the preview stale');
  await page.reload();
  await page.waitForFunction(() => document.querySelector('#qaApprovalCount')?.textContent.includes('4 / 4'));
  check(await page.locator('[data-approve="t"], [data-approve-card="card"], [data-approve-ticker="news"]').count() === 0, 'Bulk approval persists across reload');
  await page.locator('.qa-passed summary').click();
  check(await page.locator('[data-qa-approve="H-01"]').isVisible(), 'Passed checks have individual approval controls');
  check(await page.locator('[data-qa-approve="H-02"]').count() === 0, 'Unrun checks cannot be approved');
  rejectNext = true;
  await page.locator('[data-qa-approve="S-01"]').click();
  await page.waitForFunction(() => document.querySelector('#qaApprovalMsg')?.textContent.includes('チェック結果が変更'));
  check((await page.locator('#qaApprovalCount').textContent()).includes('4 / 4'), 'Failed requests show errors without fake success');
  await page.locator('input.telop[data-id="t"]').fill('変更された字幕です');
  await page.locator('input.telop[data-id="t"]').press('Tab');
  await page.waitForFunction(() => document.querySelector('#qaApprovalCount')?.textContent.includes('0 / 4'));
  const editedRevision = revision;
  await page.locator('#qaApproveAll').click();
  await page.waitForFunction(() => document.querySelector('#qaApprovalCount')?.textContent.includes('4 / 4'));
  check(calls.at(-1).plan_hash === `plan-${editedRevision}` && !candidateApproval.stale, 'Approval after editing uses the new content hash');
  plan.telops[0].approved = false;
  changed();
  results.filter(q => q.status !== 'not_run').forEach(q => { q.review_approval = { at: '2026-11-10T00:00:00Z', by: 'UI fixture' }; });
  await page.reload();
  await page.waitForFunction(() => document.querySelector('#qaApprovalCount')?.textContent.includes('4 / 4'));
  check(await page.locator('#qaApproveAll').getAttribute('disabled') === null, 'Bulk approval remains available when checks are reviewed but content is unapproved');
  await page.locator('#qaApproveAll').click();
  await page.waitForFunction(() => document.querySelector('[data-approve="t"]') === null);
  check(calls.at(-1).checks.length === 4 && plan.telops[0].approved, 'Bulk approval rechecks every performed result after content changes');
  plan.telops[0].approved = false;
  plan.telops.find(t => t.id === 'row-0').approved = false;
  plan.inserts[0].approved = false;
  changed();
  await page.reload();
  await page.waitForSelector('[data-approve="t"]');
  const list = page.locator('.cols-review .scroll:has(input.telop)');
  const panel = list.locator('..');
  for (const width of [1440, 991, 800, 360]) {
    await page.setViewportSize({ width, height: 900 });
    const sizes = await list.evaluate(e => ({
      width: e.clientWidth, contentWidth: e.scrollWidth, height: e.clientHeight, contentHeight: e.scrollHeight,
    }));
    console.log(`Viewport ${width}: ${JSON.stringify(sizes)}`);
    check(sizes.contentWidth === sizes.width && sizes.contentHeight > sizes.height, `Telop list scrolls vertically only at ${width}px`);
    const panelBox = await panel.boundingBox();
    check(panelBox.x + panelBox.width <= width, `Telop panel fits the viewport at ${width}px`);
    const qa = await page.locator('.qa-panel').boundingBox();
    check(width > 900 ? qa.x < panelBox.x : qa.y < panelBox.y, `QA actions precede the telop panel at ${width}px`);
    const bulkBox = await panel.locator('#approveAll').boundingBox();
    const tableBox = await list.boundingBox();
    check(Math.abs(bulkBox.x - tableBox.x) < 2, `Bulk actions start at the left edge at ${width}px`);
    const time = list.locator('input.telop-time').first();
    check(await time.evaluate(input => {
      const style = getComputedStyle(input);
      const canvas = document.createElement('canvas').getContext('2d');
      canvas.font = `${style.fontSize} ${style.fontFamily}`;
      const padding = parseFloat(style.paddingLeft) + parseFloat(style.paddingRight);
      return input.clientWidth - padding >= canvas.measureText('12.34').width;
    }), `Time fields have room to display seconds and hundredths at ${width}px`);
    for (const [action, input] of [['[data-approve="t"]', 'input.telop[data-id="t"]'], ['[data-approve-card="card"]', 'input.card-text[data-id="card"]']]) {
      const button = list.locator(action);
      check((await button.boundingBox()).x < (await list.locator(input).boundingBox()).x, `Row action ${action} is left of the editor at ${width}px`);
      await button.click({ trial: true });
    }
    check(await list.evaluate(e => { e.scrollTop = e.scrollHeight; return e.scrollTop > 0 && e.scrollLeft === 0; }), `Last rows can be reached without horizontal scrolling at ${width}px`);
  }
  await page.locator('#approveAll').focus();
  await page.keyboard.press('Tab');
  check(await page.locator('#approveCards').evaluate(e => e.matches(':focus-within')), 'Bulk approval buttons are consecutive in keyboard order');
  for (const [action, pending] of [
    ['[data-approve="t"]', '[data-approve="t"]'],
    ['[data-approve-card="card"]', '[data-approve-card="card"]'],
    ['#approveAll', '[data-approve="row-0"]'],
  ]) {
    const button = page.locator(action);
    await button.click();
    await page.locator(pending).waitFor({ state: 'detached' });
    check(await button.count() === 0, `${action} updates the approval state at a narrow width`);
  }
  for (const [width, selector, text] of [
    [1440, 'input.telop[data-id="row-19"]', '修正した字幕'],
    [800, 'input.card-text[data-id="later-card"]', '修正したカード'],
  ]) {
    await page.setViewportSize({ width, height: 900 });
    const editor = list.locator(selector);
    await editor.evaluate(el => el.scrollIntoView({ block: 'center' }));
    await editor.fill(text);
    const scrollPosition = () => list.evaluate(el => ({ pageTop: window.scrollY, listTop: el.scrollTop }));
    const before = await scrollPosition();
    assert.ok(before.pageTop > 100 && before.listTop > 100, `The page and list are both scrolled: ${JSON.stringify(before)}`);
    await editor.press('Tab');
    // The rendered value attribute changes only after the server response, unlike the input's live value.
    await page.waitForFunction(({ selector, text }) => document.querySelector(selector)?.defaultValue === text, { selector, text });
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    const after = await scrollPosition();
    check(Math.abs(after.pageTop - before.pageTop) <= 2 && Math.abs(after.listTop - before.listTop) <= 2,
      `${selector} at ${width}px saves without moving the page or list (${JSON.stringify(before)} -> ${JSON.stringify(after)})`);
  }
  check(errors.length === 0, `No browser errors: ${errors.join('; ')}`);
  console.log(`${count}/${count} UI checks passed (mock API fixtures; backend persistence tested separately)`);
} finally {
  await browser.close();
}
