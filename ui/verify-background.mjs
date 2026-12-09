import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { chromium } from 'playwright';

// Background running (UX-05): the header shows the work still running on the PC on every page (one SSE, /api/activity/events),
// a page opened while it runs picks it up, and it disappears when the work ends. Settings › "Running in the background" shows the
// sign-in start switch with the state the API reports; it is toggled (and turned back off) only when it starts off, so a real
// registration is never replaced. Needs a running app with an empty data dir and tools/ffmpeg.
const base = process.argv[2] ?? 'http://127.0.0.1:18779';
const headers = { 'X-VideoCreator': '1', 'Content-Type': 'application/json' };
const ffmpeg = resolve('tools/ffmpeg/bin', process.platform === 'win32' ? 'ffmpeg.exe' : 'ffmpeg');
assert.ok(existsSync(ffmpeg), 'run scripts/get-tools first (tools/ffmpeg)');
const call = async (method, path, body) => {
  const r = await fetch(base + path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  if (!r.ok) assert.fail(`${method} ${path}: ${r.status} ${await r.text()}`);
  return r.json();
};

const dir = mkdtempSync(join(tmpdir(), 'vc-bg-ui-'));
const browser = await chromium.launch({ channel: 'msedge', headless: true });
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
    '-f', 'lavfi', '-i', 'sine=f=330:d=90,volume=0.3', '-c:v', 'libx264', '-preset', 'ultrafast', '-c:a', 'aac', '-shortest', video]);
  const project = await call('POST', '/api/projects', { name: `background-${Date.now()}` });
  const added = await call('POST', `/api/projects/${project.id}/assets`, { path: video });
  const assetId = added.asset?.id ?? added.id;
  await call('POST', `/api/projects/${project.id}/rights`, { asset_id: assetId, confirmed: true });

  // ---- header indicator ----
  const page = await newPage();
  await page.goto(base);
  const box = page.locator('#activity');
  assert.equal(await box.isHidden(), true, 'nothing running: no indicator');
  const job = await call('POST', `/api/projects/${project.id}/jobs`, { preset_ids: ['P8'], options: { bgm: 'none', sfx: false } });
  await box.waitFor({ state: 'visible', timeout: 15000 });
  const summary = await box.locator('summary').textContent();
  assert.match(summary, /1/, `summary counts the work: ${summary}`);
  await box.locator('summary').click();
  const item = box.locator('li[data-kind="job"]');
  await item.waitFor();
  assert.equal(await item.locator('a').getAttribute('href'), `#/p/${encodeURIComponent(project.id)}`, 'the item links to its project');
  assert.ok((await box.locator('.caption').last().textContent()).length > 0, 'the note says the work goes on after the browser is closed');
  await page.screenshot({ path: join(dir, 'activity.png'), clip: { x: 0, y: 0, width: 1440, height: 320 } });
  console.log(`indicator: "${summary.trim()}" → ${await item.textContent()}`);

  // a page opened while the work runs (as after reopening the browser) shows it too
  const later = await newPage();
  await later.goto(base + `/#/p/${encodeURIComponent(project.id)}`);
  await later.locator('#activity').waitFor({ state: 'visible', timeout: 15000 });
  await later.close();

  let status;
  for (let i = 0; i < 600 && !['ready', 'failed', 'cancelled'].includes(status); i++) {
    await page.waitForTimeout(500);
    ({ status } = await call('GET', `/api/jobs/${job.job_id}`));
  }
  assert.equal(status, 'ready', 'the job finishes');
  await box.waitFor({ state: 'hidden', timeout: 15000 });
  console.log('indicator hidden after the job finished');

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
