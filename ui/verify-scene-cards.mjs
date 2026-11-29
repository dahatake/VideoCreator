import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';

// Recreating scene-card images must update the thumbnails in place: no page re-render, so the scroll position,
// the chosen source / count and opened sections stay as the user left them.
const root = path.resolve(fileURLToPath(new URL('../src/VideoCreator.App/wwwroot/', import.meta.url)));
const preset = JSON.parse(await fs.readFile(new URL('../presets/P4.json', import.meta.url), 'utf8'));
const media = { duration: 600, width: 1920, height: 1080, fps: 30, audio_channels: 1, video_codec: 'h264' };
const assets = [
  { id: 'a-main', path: 'C:\\Videos\\talk.mp4', media, role: 'main', warnings: [] },
  { id: 'a-screen', path: 'C:\\Videos\\screen.mp4', media, role: 'screen', warnings: [] },
];
const image = (n, source) => ({ path: `C:\\Videos\\fixture\\scene-cards\\rev${n}\\card${n}.png`, source_t: 30 * n, ...source });
const project = { id: 'p-cards', name: 'Cards fixture', directory: 'C:\\Videos\\fixture', language: 'ja-JP', generation_settings: {},
  make_scene_card_images: true, scene_card_images: [1, 2, 3, 4].map(n => image(n, { asset_id: 'a-main' })) };
const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
const writes = [], errors = [];
let projectLoads = 0, failNext = false;
const json = (res, value, status = 200) => { res.writeHead(status, { 'Content-Type': 'application/json' }); res.end(JSON.stringify(value)); };
const server = createServer(async (req, res) => {
  const url = new URL(req.url, 'http://fixture');
  if (url.pathname.startsWith('/api/')) {
    let body = {};
    if (req.method !== 'GET') {
      let raw = ''; for await (const chunk of req) raw += chunk;
      body = raw ? JSON.parse(raw) : {};
      writes.push({ path: url.pathname, body });
    }
    if (/\/scene-cards\/\d+$/.test(url.pathname)) { res.writeHead(200, { 'Content-Type': 'image/png' }); return res.end(png); }
    if (url.pathname === '/api/projects/p-cards/scene-cards' && req.method === 'POST') {
      await new Promise(resolve => setTimeout(resolve, 200));
      if (failNext) { failNext = false; return json(res, { error: { code: 'E-CARD-IMAGES', message: 'Fixture failure' } }, 500); }
      const images = Array.from({ length: body.count }, (_, i) => image(10 + i, { asset_id: body.asset_id }));
      project.scene_card_images = images;
      return json(res, { images, message: `${images.length} 枚を作成しました` }, 201);
    }
    if (url.pathname.endsWith('/generation-settings')) { project.generation_settings = body; return json(res, body); }
    if (url.pathname === '/api/projects/p-cards') projectLoads++;
    const fixtures = {
      '/api/health': { version: 'test', presets: 1, llm_provider: 'none', asr: 'none', local_only: true },
      '/api/settings': { local_only: true, llm_provider: 'none', asr_configured: false, transmission: { llm_disabled: true } },
      '/api/projects': [],
      '/api/projects/p-cards': { project, assets, rights: assets.map(a => ({ asset_id: a.id })), rights_statement: '', jobs: [], resume_state: { step: 'project' } },
      '/api/projects/p-cards/estimate': { duration: 600, scopes: ['economy', 'balanced', 'full'].map(scope => ({ scope, share: 1, cost: { estimated_jpy: 0, asr_minutes: 0 } })) },
      '/api/presets': [preset],
      '/api/bgm': [], '/api/bgm/shared': [],
      '/api/brandkit': { registered: false, opening: null, closing: null },
      '/api/projects/p-cards/layouts': [],
      '/api/projects/p-cards/patterns': [],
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
  const page = await browser.newPage({ viewport: { width: 1540, height: 800 } });
  page.on('pageerror', e => errors.push(e.message));
  page.on('dialog', d => d.accept());
  await page.addInitScript(() => {
    localStorage.setItem('vc.help.tourSeen', '1');
    localStorage.setItem('vc.genGroups', JSON.stringify({ pack: true }));
  });
  await page.goto(`http://127.0.0.1:${server.address().port}/#/p/p-cards`);
  await page.locator('#makeCards').waitFor();
  assert.equal(await page.locator('#makeCards').innerText(), '画像を作り直す');
  assert.equal(await page.locator('#cardMakeBody figure').count(), 4);

  // the user's in-progress state: another source, another count, an opened help section and a scrolled column
  await page.locator('#cardSource').selectOption('asset:a-screen');
  await page.locator('#cardCount').fill('3');
  const help = page.locator('[data-group="pack"] details.help').first();
  await help.locator('summary').click();
  const column = page.locator('.col-body', { has: page.locator('#makeCards') });
  await page.locator('#makeCards').scrollIntoViewIfNeeded();
  const scrollBefore = await column.evaluate(el => el.scrollTop);
  assert.ok(scrollBefore > 0, 'the settings column is scrolled down to the card section');
  await page.evaluate(() => { document.querySelector('#cardMakeBody').dataset.sameNode = '1'; });
  const loadsBefore = projectLoads;

  await page.locator('#makeCards').click();
  await page.waitForFunction(() => document.querySelector('#cardImageMsg')?.textContent.includes('3 枚を作成しました'));
  await page.waitForTimeout(100);
  assert.equal(await column.evaluate(el => el.scrollTop), scrollBefore, 'scroll position is kept');
  assert.equal(await page.locator('#cardMakeBody').getAttribute('data-same-node'), '1', 'the panel is not re-rendered');
  assert.equal(projectLoads, loadsBefore, 'the project is not reloaded');
  assert.equal(await page.locator('#cardSource').inputValue(), 'asset:a-screen', 'chosen source is kept');
  assert.equal(await page.locator('#cardCount').inputValue(), '3', 'chosen count is kept');
  assert.equal(await help.evaluate(el => el.open), true, 'opened sections stay open');
  assert.equal(await page.locator('#cardMakeBody figure').count(), 3, 'thumbnails show the new images');
  assert.match(await page.locator('#cardMakeBody').innerText(), /screen\.mp4/);
  assert.match(await page.locator('#cardMakeBody img').first().getAttribute('src'), /v=rev10$/, 'new images bypass the browser cache');
  assert.equal(await page.locator('#makeCards').evaluate(el => el.disabled), false, 'the button is usable again');
  assert.equal(await page.locator('#cardsSw').evaluate(el => el.checked), true, 'scene cards are switched on');
  const post = writes.filter(w => w.path === '/api/projects/p-cards/scene-cards').at(-1);
  assert.deepEqual(post.body, { asset_id: 'a-screen', count: 3, replace: true });

  // a second recreation right away still treats the images as existing (replace) and a failure keeps everything
  failNext = true;
  await page.locator('#makeCards').click();
  await page.waitForFunction(() => document.querySelector('#cardImageMsg')?.textContent.includes('Fixture failure'));
  assert.equal(await column.evaluate(el => el.scrollTop), scrollBefore);
  assert.equal(await page.locator('#cardMakeBody figure').count(), 3, 'a failure keeps the current images');
  assert.equal(writes.filter(w => w.path === '/api/projects/p-cards/scene-cards').at(-1).body.replace, true);

  // reloading shows the same images the server now holds
  await page.reload();
  await page.locator('#makeCards').waitFor();
  assert.equal(await page.locator('#cardMakeBody figure').count(), 3);
  assert.equal(await page.locator('#cardSource').inputValue(), 'asset:a-screen');
  assert.deepEqual(errors, []);
  console.log('PASS: recreating scene-card images keeps scroll position, inputs and opened sections, and updates thumbnails in place.');
} finally {
  await browser.close();
  await new Promise(resolve => server.close(resolve));
}
