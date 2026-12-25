import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { chromium } from 'playwright';

// Background running (UX-05): the header's 実行中のジョブ button shows the work running on the PC on every page (one SSE,
// /api/activity/events). Analyses and exports are paused, resumed and cancelled from its panel (cancel asks first), a paused job stays
// paused with no page open, and a resumed one runs to the end after the browser is closed. Settings › "Running in the background" shows the
// sign-in start switch with the state the API reports; it is toggled (and turned back off) only when it starts off, so a real
// registration is never replaced. Needs a running app with an empty data dir and tools/ffmpeg.
const base = process.argv[2] ?? 'http://127.0.0.1:18779';
const headers = { 'X-VideoCreator': '1', 'Content-Type': 'application/json' };
const ffmpeg = resolve('tools/ffmpeg/bin', process.platform === 'win32' ? 'ffmpeg.exe' : 'ffmpeg');
assert.ok(existsSync(ffmpeg), 'run scripts/get-tools first (tools/ffmpeg)');
const call = async (method, path, body) => {
  const r = await fetch(base + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  if (!r.ok) assert.fail(`${method} ${path}: ${r.status} ${await r.text()}`);
  const text = await r.text();
  return text ? JSON.parse(text) : null;
};

const dir = mkdtempSync(join(tmpdir(), 'vc-bg-ui-'));
let browser = await chromium.launch({ channel: 'msedge', headless: true });
const errors = [];
let passed = false;
const newPage = async () => {
  const page = await browser.newPage({ locale: 'ja-JP', viewport: { width: 1440, height: 1000 } });
  await page.addInitScript(() => localStorage.setItem('vc.help.tourSeen', '1'));
  page.on('pageerror', e => errors.push(e.message));
  return page;
};
try {
  const video = join(dir, 'src.mp4');
  execFileSync(ffmpeg, ['-hide_banner', '-loglevel', 'error', '-nostdin', '-y', '-f', 'lavfi', '-i', 'testsrc2=s=1280x720:r=30:d=90',
    '-f', 'lavfi', '-i', `sine=f=${200 + Math.floor(Math.random() * 600)}:d=90,volume=0.3`, '-c:v', 'libx264', '-preset', 'ultrafast', '-c:a', 'aac', '-shortest', video]);
  const project = await call('POST', '/api/projects', { name: `background-${Date.now()}` });
  const added = await call('POST', `/api/projects/${project.id}/assets`, { path: video });
  const assetId = added.asset?.id ?? added.id;
  await call('POST', `/api/projects/${project.id}/rights`, { asset_id: assetId, confirmed: true });

  // ---- header: 実行中のジョブ ----
  let page = await newPage();
  await page.goto(base);
  const box = page.locator('#activity'), btn = page.locator('#activity-btn'), panel = page.locator('#activity-panel');
  await btn.waitFor();
  // adding the video starts its analysis: wait until the PC is idle
  await page.waitForFunction(() => document.querySelector('#activity')?.dataset.state === 'idle', null, { timeout: 180000 });
  assert.equal(await btn.locator('.activity-count').isHidden(), true, 'nothing running: no count');
  await btn.click();
  await panel.waitFor();
  assert.equal(await panel.locator('.act-empty').isVisible(), true, 'the empty panel says so');
  await page.keyboard.press('Escape');
  await panel.waitFor({ state: 'hidden' });
  assert.ok(await btn.evaluate(e => e === document.activeElement), 'Escape closes the panel and returns focus to the button');

  const job = await call('POST', `/api/projects/${project.id}/jobs`, { preset_ids: ['P8'], options: { bgm: 'none', sfx: false } });
  const jobId = job.job_id;
  await page.waitForFunction(() => document.querySelector('#activity')?.dataset.state === 'busy', null, { timeout: 15000 });
  assert.equal((await btn.locator('.activity-count').textContent()).trim(), '1', 'the button counts the running work');
  await btn.click();
  const item = panel.locator('.act-jobs li[data-kind="job"]');
  await item.waitFor();
  assert.equal(await item.locator('.act-kind').getAttribute('href'), `#/job/${encodeURIComponent(jobId)}/analysis`, 'the item opens its progress page');
  assert.equal(await item.locator('.act-sub a').first().getAttribute('href'), `#/p/${encodeURIComponent(project.id)}`, 'the item links to its project');
  assert.ok((await panel.locator('.caption').last().textContent()).length > 0, 'the note says the work goes on after the browser is closed');
  await page.screenshot({ path: join(dir, 'activity-running.png'), clip: { x: 0, y: 0, width: 800, height: 520 } });
  console.log(`running: "${await btn.getAttribute('aria-label')}" → ${(await item.textContent()).replace(/\s+/g, ' ').trim()}`);

  // pause from the panel: it stops at the next safe point and stays paused; the keyboard stays on the swapped button
  await item.locator('button[data-act="pause"]').click();
  await page.waitForFunction(() => document.querySelector('.act-jobs li[data-kind="job"]')?.dataset.state === 'paused', null, { timeout: 60000 });
  assert.equal((await call('GET', `/api/jobs/${jobId}`)).status, 'paused');
  assert.equal(await box.getAttribute('data-state'), 'paused');
  assert.equal(await page.evaluate(() => document.activeElement?.dataset.act), 'resume', 'focus moves to Resume');
  await page.screenshot({ path: join(dir, 'activity-paused.png'), clip: { x: 0, y: 0, width: 800, height: 520 } });
  console.log('paused from the panel');

  // the job page shows it paused, with Resume instead of Pause
  const jobPage = await newPage();
  await jobPage.goto(base + `/#/job/${encodeURIComponent(jobId)}`);
  await jobPage.locator('#resume').waitFor({ state: 'visible', timeout: 15000 });
  assert.equal(await jobPage.locator('#pause').isHidden(), true);
  assert.match(await jobPage.locator('#stages').textContent(), /一時停止中/, 'the stage where it stopped is marked paused');
  await jobPage.screenshot({ path: join(dir, 'job-paused.png') });
  await jobPage.close();

  // a paused job stays paused with no page open
  await page.close();
  await new Promise(r => setTimeout(r, 2500));
  assert.equal((await call('GET', `/api/jobs/${jobId}`)).status, 'paused', 'paused while no page is open');

  // resume from a new page, then close the browser: the work goes on on the PC
  page = await newPage();
  await page.goto(base);
  await page.locator('#activity-btn').click();
  await page.locator('.act-jobs li[data-kind="job"] button[data-act="resume"]').click();
  await page.waitForFunction(() => ['running', 'queued'].includes(document.querySelector('.act-jobs li[data-kind="job"]')?.dataset.state), null, { timeout: 15000 });
  await browser.close();
  const seen = [];
  let status;
  for (let i = 0; i < 1200 && !['ready', 'failed', 'cancelled'].includes(status); i++) {
    await new Promise(r => setTimeout(r, 500));
    const a = await call('GET', '/api/activity');
    const it = a.items.find(x => x.kind === 'job' && x.target === jobId);
    if (typeof it?.progress === 'number') seen.push(it.progress);
    ({ status } = await call('GET', `/api/jobs/${jobId}`));
  }
  assert.equal(status, 'ready', 'the resumed job finishes with the browser closed');
  assert.ok(seen.length >= 2 && seen.at(-1) > seen[0], `progress advanced with no browser: ${seen[0]} → ${seen.at(-1)}`);
  console.log(`browser closed: progress ${seen[0]} → ${seen.at(-1)}, job ready`);

  browser = await chromium.launch({ channel: 'msedge', headless: true });
  page = await newPage();
  await page.goto(base);
  await page.waitForFunction(() => document.querySelector('#activity')?.dataset.state === 'idle', null, { timeout: 15000 });

  // cancelling asks first; "keep it" (or Escape) keeps the job, confirming withdraws it
  const job2 = (await call('POST', `/api/projects/${project.id}/jobs`, { preset_ids: ['P8'], options: { bgm: 'none', sfx: false } })).job_id;
  await call('POST', `/api/jobs/${job2}/pause`);
  await page.locator('#activity-btn').click();
  const item2 = page.locator('.act-jobs li[data-kind="job"]');
  await page.waitForFunction(() => document.querySelector('.act-jobs li[data-kind="job"]')?.dataset.state === 'paused', null, { timeout: 60000 });
  await item2.locator('button[data-act="cancel"]').click();
  assert.equal(await page.evaluate(() => document.activeElement?.dataset.confirm), 'no', 'the confirmation focuses "keep it"');
  await page.keyboard.press('Escape');
  assert.equal(await item2.locator('.act-confirm').count(), 0, 'Escape closes the confirmation');
  assert.equal(await page.locator('#activity-panel').isVisible(), true, '…but not the panel');
  assert.equal((await call('GET', `/api/jobs/${job2}`)).status, 'paused');
  await item2.locator('button[data-act="cancel"]').click();
  await item2.locator('[data-confirm="yes"]').click();
  await item2.waitFor({ state: 'detached', timeout: 15000 });
  assert.ok(await page.locator('#activity-btn').evaluate(e => e === document.activeElement), 'the keyboard focus goes back to the header button, not lost');
  assert.equal((await call('GET', `/api/jobs/${job2}`)).status, 'cancelled', 'confirmed cancel withdraws the job');
  console.log('cancel asks first and withdraws a paused job');
  await page.keyboard.press('Escape');

  // an export: pause it from the panel, resume and cancel it from its page; nothing is published
  const cand = (await call('GET', `/api/jobs/${jobId}/candidates`))[0];
  const cid = cand.candidate_id ?? cand.id ?? cand.candidate.id;
  await call('PUT', `/api/jobs/${jobId}/candidates/${cid}/approval`, { approved: true });
  const rid = (await call('POST', `/api/jobs/${jobId}/exports`, { candidate_ids: [cid] })).exports[0].render_id;
  await page.locator('#activity-btn').click();
  const exp = page.locator('.act-jobs li[data-kind^="export"]');
  await exp.waitFor({ timeout: 15000 });
  await exp.locator('button[data-act="pause"]').click();
  await page.waitForFunction(() => document.querySelector('.act-jobs li[data-kind^="export"]')?.dataset.state === 'paused', null, { timeout: 60000 });
  assert.equal((await call('GET', `/api/renders/${rid}`)).state, 'paused');
  await page.screenshot({ path: join(dir, 'export-paused.png'), clip: { x: 0, y: 0, width: 800, height: 520 } });
  await page.goto(base + `/#/render/${rid}`);
  const ctl = page.locator('#expCtl');
  await ctl.locator('button[data-act="resume"]').waitFor({ timeout: 15000 });
  await ctl.locator('button[data-act="resume"]').click();
  await ctl.locator('button[data-act="pause"]').waitFor({ timeout: 15000 });
  await ctl.locator('button[data-act="cancel"]').click();
  await ctl.locator('[data-confirm="yes"]').click();
  let rs;
  for (let i = 0; i < 240 && !['cancelled', 'done', 'failed'].includes(rs); i++) { await page.waitForTimeout(250); ({ state: rs } = await call('GET', `/api/renders/${rid}`)); }
  assert.equal(rs, 'cancelled', 'the export was withdrawn');
  const gone = await fetch(base + `/api/renders/${rid}/post`, { headers });
  assert.notEqual(gone.status, 200, 'a cancelled export has no published result');
  console.log('export paused, resumed and cancelled');

  // ---- settings ----
  const bg = await call('GET', '/api/settings/background');
  await page.locator('#settings-btn').click();
  const section = page.locator('#bg-settings');
  await section.waitFor();
  assert.ok((await section.locator('#bg-title').textContent()).length > 0);
  if (bg.log_dir) assert.equal(await section.locator('code').textContent(), bg.log_dir, 'the log folder is shown');
  if (bg.autostart.supported) {
    const sw = section.locator('#bgAutostart');
    assert.equal(await sw.evaluate(e => !!e.checked), bg.autostart.enabled, 'the switch shows the registered state');
    await section.screenshot({ path: join(dir, 'settings.png') });
    if (!bg.autostart.enabled) {
      for (const want of [true, false]) {
        await sw.click();
        await page.waitForFunction(w => { const e = document.querySelector('#bgAutostart'); return !e.disabled && e.checked === w; }, want);
        assert.equal((await call('GET', '/api/settings/background')).autostart.enabled, want, `toggled ${want ? 'on' : 'off'}`);
      }
      console.log('sign-in start toggled on and back off');
    } else console.log('sign-in start is on: not toggled');
  } else console.log('sign-in start not supported here');

  assert.deepEqual(errors, [], 'no page errors');
  console.log(`PASS (screenshots in ${dir})`);
  passed = true;
} finally {
  await browser.close();
  if (!passed) console.log(`kept ${dir}`);
  else if (!process.argv.includes('--keep')) rmSync(dir, { recursive: true, force: true });
}
