// Checks that committing a setting on the project page (Patterns step) does not scroll: the control the user operated must stay
// where it was on screen, both with all step panels open and with "1. sources" / "2. patterns" collapsed.
// Usage: node ui/verify-scroll-keep.mjs [baseUrl] [video] [more videos...]   (against an isolated running app; with 2+ different videos
// the source role pick, which redraws the page and changes the notes above it, is checked too)
import { chromium } from 'playwright';
import path from 'node:path';

const base = process.argv[2] ?? 'http://127.0.0.1:8799';
const video = path.resolve(process.argv[3] ?? 'spikes/media/talk.mp4');
const more = process.argv.slice(4).map(v => path.resolve(v));
const H = { 'X-VideoCreator': '1', 'Content-Type': 'application/json' };
const api = async (p, body) => {
  const r = await fetch(base + p, { method: body ? 'POST' : 'GET', headers: H, body: body ? JSON.stringify(body) : undefined });
  const t = await r.text(); if (!r.ok) throw new Error(`${p} → ${r.status} ${t}`);
  return t ? JSON.parse(t) : null;
};
const check = (ok, msg) => { console.log(`[${ok ? 'PASS' : 'FAIL'}] ${msg}`); if (!ok) process.exitCode = 1; };

const project = await api('/api/projects', { name: `Scroll keep ${Date.now()}` });
const asset = await api(`/api/projects/${project.id}/assets`, { path: video });
await api(`/api/projects/${project.id}/rights`, { asset_id: asset.id, confirmed: true });

const browser = await chromium.launch({ channel: 'msedge' });
const page = await browser.newPage({ viewport: { width: 1500, height: 820 } });
await page.addInitScript(() => localStorage.setItem('vc.help.tourSeen', '1'));
const open = async () => {
  await page.goto(`${base}/#/p/${project.id}`);
  await page.waitForSelector('#useSharedBgm');
  await page.evaluate(() => document.querySelectorAll('.setgroup').forEach(g => { g.open = true; }));
};
// put the control in the middle of the settings column, operate it, then report how far it moved on screen once everything settled
const measure = async (selector, act) => {
  await page.evaluate((sel) => {
    const el = document.querySelector(sel), col = el.closest('.col-body');
    col.scrollTop += el.getBoundingClientRect().top - (col.getBoundingClientRect().top + col.clientHeight / 2);
  }, selector);
  await page.waitForTimeout(200);
  const before = await page.evaluate((sel) => document.querySelector(sel).getBoundingClientRect().top, selector);
  await act();
  await page.waitForLoadState('networkidle');
  await page.waitForTimeout(1200);
  const after = await page.evaluate((sel) => document.querySelector(sel)?.getBoundingClientRect().top ?? NaN, selector);
  return { before, after, moved: Math.abs(after - before) };
};
const cases = [
  ['#sfx', 'sound effects switch'],
  ['#cardsSw', 'scene card switch'],
  ['#sceneDescriptionsSw', 'scene description switch'],
  ['#todayAgendaSw', 'agenda switch'],
  ['#tsukkomi', 'tsukkomi switch'],
  ['#seriesSw', 'series switch'],
  ['#useSharedBgm', 'app-wide BGM switch (re-renders the page)'],
];
for (const layout of ['all panels open', 'sources and patterns collapsed']) {
  await open();
  if (layout !== 'all panels open') {
    for (const p of ['source', 'pattern']) await page.click(`.step-col[data-panel="${p}"] .step-toggle`);
    await page.waitForTimeout(200);
  }
  for (const [sel, name] of cases) {
    for (const round of [1, 2]) {
      const r = await measure(sel, () => page.click(sel));
      check(r.moved <= 2, `${layout}: ${name} (${round === 1 ? 'on/off' : 'back'}) stays in place (moved ${r.moved.toFixed(1)}px)`);
    }
  }
  const firstPreset = '#presets [role=checkbox][aria-disabled="false"]';
  if (layout === 'all panels open' && await page.locator(firstPreset).count()) {
    const r = await measure(firstPreset, () => page.click(firstPreset));
    check(r.moved <= 2, `${layout}: choosing a pattern stays in place (moved ${r.moved.toFixed(1)}px)`);
  }
}
if (more.length) {
  const multi = await api('/api/projects', { name: `Scroll keep roles ${Date.now()}` });
  for (const v of [video, ...more]) {
    const a = await api(`/api/projects/${multi.id}/assets`, { path: v });
    await api(`/api/projects/${multi.id}/rights`, { asset_id: a.id, confirmed: true });
  }
  await page.goto(`${base}/#/p/${multi.id}`);
  await page.waitForSelector('.step-col[data-panel="source"] .step-toggle');
  if (await page.getAttribute('.step-col[data-panel="source"] .step-toggle', 'aria-expanded') !== 'true') await page.click('.step-col[data-panel="source"] .step-toggle');
  await page.waitForSelector('.role-pick');
  for (const round of [1, 2, 3]) {
    const sel = await page.evaluate(() => {
      const g = [...document.querySelectorAll('.role-pick')].at(-1), r = g.querySelector('[role=radio][aria-checked="false"]');
      return `.role-pick[data-asset="${g.dataset.asset}"] [data-role="${r.dataset.role}"]`;
    });
    const r = await measure(sel, () => page.click(sel));
    check(r.moved <= 2, `source role pick ${round} stays in place (moved ${r.moved.toFixed(1)}px)`);
  }
  const aref = await page.evaluate(() => { const i = [...document.querySelectorAll('input.aref:not([disabled])')].at(-1); return i ? `input.aref[data-asset="${i.dataset.asset}"]` : null; });
  if (aref) {
    const r = await measure(aref, () => page.click(aref));
    check(r.moved <= 2, `"audio reference" checkbox stays in place (moved ${r.moved.toFixed(1)}px)`);
  }
}
await browser.close();
