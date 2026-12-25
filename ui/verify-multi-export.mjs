// UI fixtures only: one job with several videos — review each and export the approved ones together in step 3 (確認・修正); step 4 (成果物) only shows results.
// Approval binding, all-or-nothing batch validation and the export queue are tested by the .NET tests.
import assert from 'node:assert/strict';
import { chromium } from 'playwright';

const base = process.argv[2] ?? 'http://127.0.0.1:18768';
const browser = await chromium.launch({ channel: 'msedge', headless: true });
const page = await browser.newPage({ locale: 'ja-JP', viewport: { width: 1440, height: 1100 } });
const errors = [], approvals = [], workflow = [];
let exportBody = null, polls = 0, count = 0, refused = false;
let sfxEnabled = false;
let progressive = false, previewsReady = 0, generation = 'previewing';
const stages = ['done', 'rendering'];
let publishFirst;
const firstPreview = new Promise(resolve => { publishFirst = resolve; });
page.on('pageerror', e => errors.push(e.message));
await page.addInitScript(() => localStorage.setItem('vc.help.tourSeen', '1')); // the first-run tour would send the page home
const check = (ok, name) => { assert.ok(ok, name); count++; console.log(`PASS ${name}`); };
const ids = [1, 2, 3];
const approved = new Map();
const plan = (n) => ({
  editplan_id: `ep-${n}`, project_id: 'p-m', preset: { id: 'P4', version: '1.0' },
  timeline: [{ clip_id: 'c', asset_id: 'a', src_in: 0, src_out: 30, speed: 1, role: 'body', reframe: {} }],
  audio: { master: 'a', sfx_enabled: sfxEnabled, sfx: [] }, inserts: [],
  telops: [{ id: 't', type: 'caption', start: 1, end: 3, text: `動画${n}の字幕`, enabled: true, approved: true, source_word_ids: [] }],
  provenance: { job_id: 'job-m', candidate_id: `c-${n}` },
});
const approvalOf = (n) => approved.get(n) ? { at: '2026-11-10T00:00:00Z', by: 'UI fixture', stale: false } : null;
const exportOf = (n) => {
  if (progressive) return stages[n - 1] ? { render_id: `r-${n}`, state: stages[n - 1], progress: 0.5 } : null;
  if (!exportBody?.candidate_ids.includes(`c-${n}`)) return null;
  return polls < 2 ? { render_id: `r-${n}`, state: 'rendering', progress: 0.5, step: '映像' } : { render_id: `r-${n}`, state: 'done', progress: 1 };
};
const item = (n) => ({
  candidate: { id: `c-${n}`, rank: n, edit_plan_id: `ep-${n}`, headline: `見出し${n}`, hook_text: '', reason: 'UI fixture', notes: [],
    segments: [{ t0: n * 100, t1: n * 100 + 30 }], scores: { hook: 5, standalone: 5, payoff: 5, emotion: 5, signal: 5, final: 5 },
    series: progressive ? { label: `第${n}話`, part: n, parts: 3, requested_parts: 3, target_sec: 60, body: { t0: n * 100, t1: n * 100 + 30 } } : null },
  review_available: !progressive || n <= previewsReady,
  preview: !progressive || n <= previewsReady ? { duration: 30, qa: [] } : null, preview_stale: false,
  preview_url: progressive && n <= previewsReady ? `/api/media/preview-${n}` : null,
  approval: approvalOf(n), export: exportOf(n),
  final_render_id: exportOf(n)?.state === 'done' ? `r-${n}` : null, final_render_stale: false,
});
try {
  await page.route('**/api/**', async route => {
    const request = route.request(), path = new URL(request.url()).pathname;
    const job = { id: 'job-m', project_id: 'p-m', status: progressive ? generation : 'ready', warnings: [],
      first_preview_id: progressive && previewsReady ? 'preview-1' : null, preset_ids: ['P4'] };
    if (path === '/api/jobs/job-m') return route.fulfill({ json: job });
    if (path === '/api/projects/p-m/patterns') return route.fulfill({ json: [{ job, preset_names: ['P4'],
      candidates: 3, reviewable_candidates: progressive ? previewsReady : 3, exported: progressive ? stages.filter(x => x === 'done').length : 0 }] });
    if (path === '/api/jobs/job-m/events') {
      await firstPreview;
      return route.fulfill({ contentType: 'text/event-stream', body: 'data: {"stage":"previewing","progress":0.75,"first_preview_id":"preview-1"}\n\n' });
    }
    if (path === '/api/jobs/job-m/candidates') { if (exportBody) polls++; return route.fulfill({ json: ids.map(item) }); }
    if (progressive && path === '/api/renders/r-2') return route.fulfill({ json: { state: 'rendering', progress: 0.5, project_id: 'p-m', editplan_id: 'ep-2', job_id: 'job-m' } });
    const artifact = path.match(/^\/api\/renders\/r-(\d)\/artifacts$/);
    if (progressive && artifact) return route.fulfill({ json: { path: `C:\\fixture-${artifact[1]}.mp4`, available: true, files: [] } });
    let m = path.match(/^\/api\/jobs\/job-m\/candidates\/c-(\d)\/approval$/);
    if (m) {
      const n = Number(m[1]), body = request.postDataJSON();
      approvals.push({ n, approved: body.approved });
      approved.set(n, body.approved);
      return route.fulfill({ json: { candidate_id: `c-${n}`, approval: approvalOf(n) } });
    }
    if (path === '/api/jobs/job-m/exports') {
      // first attempt: refused like the server does for a hard QA failure (nothing started, per-video code and failed checks)
      if (!refused) {
        refused = true;
        return route.fulfill({ status: 422, json: { error: { code: 'E-QA-HARDFAIL', message: '書き出せない候補があるため、どれも書き出していません',
          detail: [{ candidate_id: 'c-2', name: '#2', code: 'E-QA-HARDFAIL', reason: '自動チェックで不合格の項目があります',
            detail: [{ check_id: 'H-08', status: 'fail', message: '未承認テロップ', measured: '1', threshold: '0' }] }] } } });
      }
      exportBody = request.postDataJSON();
      return route.fulfill({ status: 202, json: { exports: exportBody.candidate_ids.map(c => ({ candidate_id: c, render_id: `r-${c.slice(2)}` })) } });
    }
    m = path.match(/^\/api\/editplans\/ep-(\d)$/);
    if (m) {
      const n = Number(m[1]);
      if (request.method() === 'PATCH') {
        const [op] = request.postDataJSON().ops;
        assert.equal(op.op, 'set_sfx');
        sfxEnabled = op.enabled;
      }
      return route.fulfill({ json: { plan: plan(n), plan_hash: `h${n}`, qa: [], approval: approvalOf(n), final_render_stale: false, preview_stale: false } });
    }
    if (path === '/api/projects/p-m') return route.fulfill({ json: { assets: [{ id: 'a', path: 'source.mp4' }] } });
    if (path === '/api/projects/p-m/workflow-state') { workflow.push(request.postDataJSON()); return route.fulfill({ json: {} }); }
    if (path === '/api/assets/a/transcript') return route.fulfill({ json: { words: [], sentences: [] } });
    if (path === '/api/bgm') return route.fulfill({ json: [] });
    return route.continue();
  });

  if (!process.argv.includes('--progressive-only')) await verifyReviewAndBatch();
  await verifyProgressive();
  check(errors.length === 0, `No browser errors: ${errors.join('; ')}`);
  console.log(`${count}/${count} UI checks passed (mock API fixtures; backend batch export tested separately)`);
} finally {
  await browser.close();
}

async function verifyReviewAndBatch() {
  // step 3 (確認・修正): the list shows per-video progress, the batch export, and a way into step 4
  await page.goto(`${base}/#/job/job-m`);
  await page.waitForSelector('#workProgress');
  check((await page.locator('#workProgress').textContent()).includes('承認 0 / 3'), 'The review list shows how many videos are approved');
  check(await page.locator('#nextReview').getAttribute('href') === '#/ep/ep-1', 'Next-to-review points at the first unapproved video');
  check(await page.locator('#steps .step').count() === 4, 'The step bar has four steps');
  check((await page.locator('#steps [aria-current="step"]').textContent()).includes('確認・修正'), 'The video list belongs to step 3 (確認・修正)');
  check(await page.locator('#steps a[href="#/job/job-m/exports"]').count() === 1, 'Step 4 (成果物) is reachable from the step bar');
  check(await page.locator('#batchExport').count() === 1, 'Batch export lives in 確認・修正');

  // video 1: approve and go straight to the next video
  await page.goto(`${base}/#/ep/ep-1`);
  await page.waitForSelector('#approveNext');
  check(await page.locator('#videoSel option').count() === 3, 'Review has a menu to switch between the videos of the job');
  check((await page.locator('.video-nav').textContent()).includes('動画 1 / 3'), 'Review shows which video is being reviewed');
  check((await page.locator('#approveNext').textContent()).includes('候補 #2'), 'Primary action names the next video to review');
  check((await page.locator('#export').textContent()).includes('この1本だけ'), 'Immediate single export is a secondary action');

  const approvalCard = page.getByRole('region', { name: '承認・書き出し' });
  const inspector = page.locator('#inspector');
  check(await approvalCard.locator('#approveNext, #approveBack, #export').count() === 3,
    'All three approval and export actions are in one separate, named card');
  const panels = page.locator('.cols-review > details');
  for (const width of [1440, 1045, 390]) {
    await page.setViewportSize({ width, height: 900 });
    const actions = await approvalCard.boundingBox(), insp = await inspector.boundingBox();
    check(actions.y + actions.height <= insp.y && Math.abs(actions.x - insp.x) < 1 && Math.abs(actions.width - insp.width) < 1,
      `Approval card is directly above and aligned with the inspector at ${width}px`);
    const boxes = await panels.evaluateAll(els => els.map(el => {
      const { x, y, width, bottom, right } = el.getBoundingClientRect();
      return { x, y, width, bottom, right };
    }));
    check(boxes.length === 3 && boxes.every(b => Math.abs(b.width - boxes[0].width) < 1 && b.right <= width),
      `All three panel widths match within 1px and fit at ${width}px`);
    check(boxes.slice(1).every((b, i) => width > 900 ? b.x > boxes[i].right && Math.abs(b.y - boxes[i].y) < 1 : b.y > boxes[i].bottom),
      `The detail panels are side by side on desktop and stacked at narrow widths (${width}px)`);
  }
  await page.setViewportSize({ width: 1440, height: 900 });
  const audio = page.locator('.audio-panel'), qa = page.locator('.qa-panel'), telops = page.locator('.telop-panel');
  const openStates = () => panels.evaluateAll(els => els.map(el => el.open));
  const qaToggle = qa.locator(':scope > summary'), telopToggle = telops.locator(':scope > summary');
  const expandedQa = await qa.boundingBox();
  const chevron = () => qaToggle.evaluate(el => getComputedStyle(el, '::before').transform);
  const expandedChevron = await chevron();
  await qaToggle.focus();
  await page.keyboard.press('Enter');
  const collapsedQa = await qa.boundingBox();
  assert.deepEqual(await openStates(), [true, false, true], 'Enter collapses only the focused panel');
  check(collapsedQa.height < expandedQa.height && collapsedQa.width === expandedQa.width
    && !(await qa.locator('#qaApproveAll').isVisible()) && await qaToggle.isVisible(),
    'Collapsed QA keeps its width and header but hides its actions');
  check(expandedChevron !== 'none' && await chevron() !== expandedChevron, 'The chevron changes with the panel state');
  await page.keyboard.press('Space');
  assert.deepEqual(await openStates(), [true, true, true], 'Space restores the focused panel');

  const query = telops.locator('#telopFind');
  await query.fill('動画1');
  await telopToggle.click();
  await qaToggle.click();
  const oldAudio = await audio.elementHandle();
  await audio.locator('#sfxSw').click();
  await page.waitForFunction(el => !el.isConnected, oldAudio);
  await oldAudio.dispose();
  assert.deepEqual(await openStates(), [true, false, false], 'An edit redraw preserves both collapsed panels');
  await audio.locator(':scope > summary').click();
  assert.deepEqual(await openStates(), [false, false, false], 'All three panels can be minimized independently');
  await audio.locator(':scope > summary').click();
  check(await audio.locator('#sfxSw').getAttribute('checked') !== null, 'Restoring audio keeps the edited setting');
  await page.locator('.tl-item[data-key="telop:t"]').click();
  await inspector.locator('#inspRow').click();
  assert.deepEqual(await openStates(), [true, false, true], 'Show in the list reopens the telop panel only');
  check(await telops.locator('tr.qa-hit[data-telop="t"]').isVisible() && await query.inputValue() === '動画1',
    'Restoring telops reveals the selected row and keeps the search input');

  await page.locator('#approveNext').click();
  await page.waitForURL(/#\/ep\/ep-2$/);
  check(approvals.length === 1 && approvals[0].n === 1 && approvals[0].approved, 'Approve-and-next approves only the reviewed video');
  await page.waitForSelector('#prevVideo');
  check((await page.locator('#videoSel option').first().textContent()).includes('承認済み'), 'Video menu shows each video status');

  // video 2: approve and return to the list
  await page.locator('#approveBack').click();
  await page.waitForURL(/#\/job\/job-m$/);
  await page.waitForSelector('#workProgress');
  check((await page.locator('#workProgress').textContent()).includes('承認 2 / 3'), 'Back on the list the progress reflects the approvals');
  check(await page.locator('#nextReview').getAttribute('href') === '#/ep/ep-3', 'Next-to-review skips approved videos');

  // revisiting an approved video and returning does not re-approve it
  await page.goto(`${base}/#/ep/ep-1`);
  await page.waitForSelector('#approveBack');
  await page.locator('#approveBack').click();
  await page.waitForURL(/#\/job\/job-m$/);
  await page.waitForSelector('#workProgress');
  check(approvals.length === 2, 'An up-to-date approval is not stamped again');

  // the queue is re-read on click: video 3 approved elsewhere after this screen opened -> the list, not video 3
  await page.goto(`${base}/#/ep/ep-2`);
  await page.waitForFunction(() => document.querySelector('#approveNext')?.textContent.includes('候補 #3'));
  approved.set(3, true);
  await page.locator('#approveNext').click();
  await page.waitForURL(/#\/job\/job-m$/);
  await page.waitForSelector('#workProgress');
  check(approvals.length === 2, 'A stale review queue does not send the user back to an already-approved video');
  approved.delete(3);

  // video 3 (last one left): the primary action leads back to the list to export
  await page.goto(`${base}/#/ep/ep-3`);
  await page.waitForFunction(() => document.querySelector('.video-nav')?.textContent.includes('動画 3 / 3') && document.querySelector('#approveNext'));
  check((await page.locator('#approveNext').textContent()).includes('一覧で書き出す'), 'When every video is approved the primary action is to export from the list');
  await page.locator('#approveNext').click();
  await page.waitForURL(/#\/job\/job-m$/);

  // the approved videos are preselected and exported in one go, still in 確認・修正
  await page.waitForFunction(() => document.querySelector('#batchExport')?.textContent.includes('3 本'));
  check(true, 'Approved, not-yet-exported videos are preselected');
  await page.locator('#batchExport').click();
  await page.waitForFunction(() => document.querySelector('#batchMsg')?.textContent.includes('E-QA-HARDFAIL'));
  const refusal = await page.locator('#batchMsg').textContent();
  check(refusal.includes('#2') && refusal.includes('H-08') && refusal.includes('不合格'), 'A refused batch lists each video with its failed hard checks (same code as single export)');
  check(exportBody === null, 'Nothing is exported when the batch is refused');
  await page.waitForFunction(() => document.querySelector('#batchExport')?.textContent.includes('3 本') && !document.querySelector('#batchExport').disabled);
  await page.locator('#batchExport').click();
  await page.waitForFunction(() => document.querySelector('#batchLabel')?.textContent.includes('3 / 3'), null, { timeout: 10000 });
  check(exportBody.candidate_ids.join() === 'c-1,c-2,c-3', 'One batch request exports all selected videos');
  await page.waitForFunction(() => document.querySelector('#workProgress')?.textContent.includes('書き出し済み 3 / 3'), null, { timeout: 10000 });
  check(await page.locator('.exp-text a[href="#/render/r-2"]').count() === 1, 'Each exported video links to its result');
  check((await page.locator('#toExports').textContent()).includes('成果物を見る'), 'The list offers the way to the deliverables');

  // step 4 (成果物): results only, no approval or export controls
  await page.locator('#toExports').click();
  await page.waitForURL(/#\/job\/job-m\/exports$/);
  await page.waitForSelector('.export-item');
  check(await page.locator('.export-item').count() === 3, 'Deliverables list every video of the job');
  check(await page.locator('#batchExport, #pickAll, .appr-btn, .exp-pick').count() === 0, 'Deliverables never offer approving or exporting');
  check(workflow.some(w => w.step === 'exports' && w.job_id === 'job-m'), 'Deliverables are saved as the resume point');
  check((await page.locator('#steps [aria-current="step"]').textContent()).includes('成果物'), 'Step bar marks 成果物 as current');

  await page.route('**/api/editplans/ep-1/render', route => route.fulfill({
    status: 500, json: { error: { code: 'E-TEST-RENDER', message: 'Fixture render failed' } },
  }));
  await page.goto(`${base}/#/ep/ep-1`);
  await approvalCard.locator('#export').click();
  await approvalCard.getByText(/E-TEST-RENDER/).waitFor();
  check(await approvalCard.locator('#export').getAttribute('disabled') === null && approvals.length === 3,
    'Immediate export errors appear next to the re-enabled action without duplicating approval');
}

async function verifyProgressive() {
  progressive = true;
  approved.clear();
  await page.goto(`${base}/#/job/job-m`);
  await page.locator('#jobPct').waitFor();
  check(!await page.locator('#jobReview').isVisible(), 'Step 2 does not offer review before the first preview');
  previewsReady = 1;
  publishFirst();
  await page.locator('#jobReview').waitFor();
  await page.locator('#steps a[href="#/job/job-m"]').click();
  await page.locator('#workProgress').getByText(/プレビュー完成 1 \/ 3/).waitFor();
  const episodes = page.locator('.cols-cands article');
  check(await episodes.nth(0).locator('video').isVisible() && !await episodes.nth(1).locator('[data-review-link]').isVisible(),
    'Step 3 opens from the step bar during analysis and only completed previews can be reviewed');
  await episodes.nth(0).locator('[data-review-link]').click();
  await page.locator('#telopFind').fill('未保存の入力');
  const firstPlayer = await page.locator('#pv video').elementHandle();
  check(await page.locator('#videoSel option[value="ep-2"]').isDisabled(), 'The editor does not offer unfinished episodes');
  previewsReady = 2;
  await page.locator('#nextVideo[href="#/ep/ep-2"]').waitFor();
  check(await page.locator('#telopFind').inputValue() === '未保存の入力' && await firstPlayer.evaluate(el => el.isConnected)
    && page.url().endsWith('#/ep/ep-1'), 'The next episode unlocks without replacing the current player or draft');
  await firstPlayer.dispose();

  await page.goto(`${base}/#/render/r-2`);
  await page.locator('#expBar').waitFor();
  await page.locator('main fluent-anchor-button[href="#/job/job-m/exports"]').click();
  const results = page.locator('.export-item .export-result');
  await results.nth(0).locator('video').waitFor();
  check(await results.nth(1).locator('video').count() === 0, 'Step 4 shows completed files while another export is still running');
  const exportedPlayer = await results.nth(0).locator('video').elementHandle();
  stages[1] = 'done';
  generation = 'failed';
  await results.nth(1).locator('video').waitFor();
  await page.locator('.export-item').nth(2).getByText('未完成のプレビューはエラーで停止しました').waitFor();
  check(await exportedPlayer.evaluate(el => el.isConnected) && page.url().endsWith('#/job/job-m/exports'),
    'Later results appear in place and an unfinished episode’s failure does not remove completed files');
  await exportedPlayer.dispose();
}
