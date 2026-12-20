// Review timeline (確認・修正) on mock API fixtures: positions on the rendered-file time axis, playhead ↔ video sync,
// selection → inspector, telop trimming by drag/keyboard (set_telop_time) and layout. Needs tools/ffmpeg (scripts/get-tools.ps1).
// Expected times are worked out by hand from Planning.InsertMap (enabled inserts push later content back), independently of review-timeline.js.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';

const base = process.argv[2] ?? 'http://127.0.0.1:18767';
const ffmpeg = fileURLToPath(new URL(`../tools/ffmpeg/bin/ffmpeg${process.platform === 'win32' ? '.exe' : ''}`, import.meta.url));
const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'vc-verify-timeline-'));
const videoFile = path.join(tempDir, 'preview.mp4');
execFileSync(ffmpeg, ['-hide_banner', '-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'testsrc2=duration=35:size=320x180:rate=30',
  '-c:v', 'libx264', '-pix_fmt', 'yuv420p', '-g', '15', '-movflags', '+faststart', videoFile]);
const video = fs.readFileSync(videoFile);

let count = 0;
const check = (ok, name) => { assert.ok(ok, name); count++; console.log(`PASS ${name}`); };
const near = (a, b, tol = 0.02) => Math.abs(a - b) <= tol;

// body 30 s = c1 0–10 | c2 10–20 (0.5 s cross-fade) | c3 20–30 (with an inset); opening 3 s at 0, card 2 s at 10, a disabled card at 20 → file 35 s
const plan = {
  editplan_id: 'ep-tl', project_id: 'p-tl', preset: { id: 'P4', version: '1.0' }, canvas: { width: 1920, height: 1080, fps: 30 },
  timeline: [
    { clip_id: 'c1', asset_id: 'a', src_in: 0, src_out: 10, speed: 1, role: 'body', reframe: { mode: 'fit' } },
    { clip_id: 'c2', asset_id: 'a', src_in: 20, src_out: 30, speed: 1, role: 'body', reframe: { mode: 'fit' }, transition_sec: 0.5 },
    { clip_id: 'c3', asset_id: 'a', src_in: 40, src_out: 50, speed: 1, role: 'body', reframe: { mode: 'fit' }, pip: { asset_id: 'b', src_in: 0 } },
  ],
  inserts: [
    { id: 'op', kind: 'opening', at: 0, duration: 3, path: 'opening.mp4', enabled: true, approved: true },
    { id: 'card1', kind: 'card', at: 10, duration: 2, text: '場面転換', enabled: true, approved: false },
    { id: 'card2', kind: 'card', at: 20, duration: 2, text: '使わない', enabled: false, approved: true },
  ],
  telops: [
    { id: 't1', type: 'caption', start: 1, end: 2.5, text: 'はじめまして', enabled: true, approved: true, source_word_ids: [] },
    { id: 't2', type: 'caption', start: 2, end: 3, text: '重なる字幕', enabled: true, approved: true, source_word_ids: [] },
    { id: 't3', type: 'caption', start: 9, end: 10, text: 'カードの前', enabled: true, approved: true, source_word_ids: [] },
    { id: 't4', type: 'caption', start: 10, end: 11, text: 'カードの後', enabled: true, approved: true, source_word_ids: [] },
    { id: 't5', type: 'caption', start: 26, end: 27, text: '非表示の字幕', enabled: false, approved: true, source_word_ids: [] },
    { id: 'h1', type: 'headline', start: 8, end: 12, text: 'またぐ見出し', enabled: true, approved: true, source_word_ids: [] },
    { id: 'e1', type: 'emphasis', start: 21, end: 22, text: '強調', enabled: true, approved: false, source_word_ids: ['w5'] },
  ],
  audio: {
    master: 'a', bgm: 'lib1', sfx_enabled: true, sfx: [{ kind: 'pop', t: 21, gain_db: 0 }],
    bgm_cues: [{ id: 'q1', t0: 0, t1: 15, track: 'lib1', auto: true, trim_db: 0, scene_energy: 0.5 }, { id: 'q2', t0: 15, t1: 30, track: null, auto: true, trim_db: 0, scene_energy: 0.3 }],
    duck_spans: [{ t0: 1, t1: 2.4, local_db: 0, db: 6 }], bgm_speech_ld: 14, bgm_gap_lu: -8,
  },
  today_agenda: [{ title: 'Topic A', start: 0 }],
  provenance: { job_id: 'job-tl', candidate_id: 'c-tl' },
};
// what QaEngine reports: item times on the rendered file (InsertMap.ToFinal)
const qa = [
  { check_id: 'S-01', status: 'warn', message: '字幕速度', measured: '8cps', threshold: '6cps', items: [{ target: 't2', kind: 'telop', detail: 't2 8cps', start: 5, end: 6 }] },
  { check_id: 'H-08', status: 'fail', message: '未承認テロップ', measured: '2', threshold: '0',
    items: [{ target: 'e1', kind: 'telop', detail: '未承認', start: 26, end: 27 }, { target: 'card1', kind: 'insert', detail: '未承認' }] },
  { check_id: 'H-01', status: 'pass', message: '尺', measured: '35', threshold: 'range' },
].map(q => ({ ...q, review_hash: `${q.check_id}-r` }));
const words = [
  { id: 'w1', speaker: 0, text: 'はじめ', t0: 1, t1: 1.5 }, { id: 'w2', speaker: 0, text: 'まして', t0: 1.5, t1: 2.4 },
  { id: 'w4', speaker: 0, text: 'カット済み', t0: 15, t1: 16 }, { id: 'w3', speaker: 1, text: '次', t0: 25, t1: 26 },
  { id: 'w5', speaker: 1, text: '強調', t0: 41, t1: 42 },
];
const ops = [];
const view = () => ({ plan, plan_hash: `h${ops.length}`, qa, approval: null, final_render_stale: false, preview_stale: ops.length > 0 });

const browser = await chromium.launch({ channel: 'msedge', headless: true });
const page = await browser.newPage({ locale: 'ja-JP', viewport: { width: 1440, height: 1000 } });
await page.emulateMedia({ colorScheme: 'light' });
await page.addInitScript(() => {
  localStorage.setItem('vc.help.tourSeen', '1');
  if (!sessionStorage.getItem('vc.themeTestStarted')) {
    localStorage.removeItem('vc.uiTheme');
    sessionStorage.setItem('vc.themeTestStarted', '1');
  }
});
const errors = [];
page.on('pageerror', e => errors.push(e.message));
try {
  await page.route('**/preview/tl.mp4*', route => {
    const range = /bytes=(\d+)-(\d*)/.exec(route.request().headers().range ?? '');
    if (!range) return route.fulfill({ status: 200, body: video, headers: { 'Content-Type': 'video/mp4', 'Accept-Ranges': 'bytes' } });
    const from = Number(range[1]), to = range[2] ? Number(range[2]) : video.length - 1;
    return route.fulfill({ status: 206, body: video.subarray(from, to + 1), headers: { 'Content-Type': 'video/mp4', 'Accept-Ranges': 'bytes', 'Content-Range': `bytes ${from}-${to}/${video.length}` } });
  });
  await page.route('**/api/**', async route => {
    const request = route.request(), url = new URL(request.url()), p = url.pathname;
    if (p === '/api/jobs/job-tl') return route.fulfill({ json: { id: 'job-tl', project_id: 'p-tl', status: 'ready' } });
    if (p === '/api/jobs/job-tl/candidates') return route.fulfill({ json: [{ candidate: { id: 'c-tl', rank: 1, edit_plan_id: 'ep-tl' }, preview_url: '/preview/tl.mp4', preview_stale: false }] });
    if (p === '/api/projects/p-tl') return route.fulfill({ json: { assets: [{ id: 'a', path: 'C:\\rec\\talk.mp4' }, { id: 'b', path: 'C:\\rec\\face.mp4' }] } });
    if (p === '/api/projects/p-tl/workflow-state') return route.fulfill({ json: {} });
    if (p === '/api/assets/a/transcript') return route.fulfill({ json: { words, sentences: [] } });
    if (p === '/api/bgm') return route.fulfill({ json: [{ id: 'lib1', name: 'Upbeat', source: 'library', analysis: { energy: 0.6 } }] });
    if (['/api/presets', '/api/health', '/api/settings'].includes(p)) return route.fulfill({ json: p === '/api/presets' ? [] : {} });
    if (p === '/api/editplans/ep-tl') {
      if (request.method() === 'PATCH') {
        for (const op of request.postDataJSON().ops) {
          ops.push(op);
          if (op.op === 'set_telop_time') {
            const body = plan.timeline.reduce((s, c) => s + (c.src_out - c.src_in), 0);
            // PlanEditor.SetTelopTime validation
            if (op.value < 0 || op.value2 > body + 0.01 || op.value2 - op.value < 0.3) return route.fulfill({ status: 400, json: { error: { code: 'E-PLAN-INVALID', message: 'invalid time' } } });
            Object.assign(plan.telops.find(t => t.id === op.target), { start: op.value, end: op.value2 });
          } else if (op.op === 'replace_text') plan.telops.find(t => t.id === op.target).text = op.text;
          else if (op.op === 'approve') plan.telops.find(t => t.id === op.target).approved = true;
          else if (op.op === 'set_clip_transition') plan.timeline.find(c => c.clip_id === op.target).transition_sec = op.value;
        }
      }
      return route.fulfill({ json: view() });
    }
    return route.continue();
  });

  await page.goto(`${base}/#/ep/ep-tl`);
  await page.waitForSelector('.nle-timeline .tl-item');
  await page.waitForFunction(() => document.querySelector('#pv video')?.readyState >= 1);
  const themeToggle = page.getByRole('switch', { name: '画面テーマ' });
  const themeColors = () => page.evaluate(() => ({
    theme: document.documentElement.dataset.uiTheme,
    body: getComputedStyle(document.body).backgroundColor,
    monitor: getComputedStyle(document.querySelector('.nle-monitor')).backgroundColor,
    timeline: getComputedStyle(document.querySelector('.nle-timeline')).backgroundColor,
    ruler: getComputedStyle(document.querySelector('.tl-ruler')).backgroundColor,
    controlScheme: getComputedStyle(document.querySelector('#tlScale')).colorScheme,
  }));
  const contrastRatios = () => page.evaluate(() => {
    const luminance = color => {
      const rgb = color.match(/\d+/g).slice(0, 3).map(Number).map(value => value / 255)
        .map(value => value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4);
      return 0.2126 * rgb[0] + 0.7152 * rgb[1] + 0.0722 * rgb[2];
    };
    const pairs = [
      [document.body, document.body],
      [document.querySelector('.nle-monitor'), document.querySelector('.nle-monitor')],
      [document.querySelector('.nle-timeline'), document.querySelector('.nle-timeline')],
      [document.querySelector('.tl-tick:not(.minor)'), document.querySelector('.tl-ruler')],
      [document.querySelector('.theme-toggle'), document.querySelector('.theme-toggle')],
    ];
    return pairs.map(([text, surface]) => {
      const fg = luminance(getComputedStyle(text).color), bg = luminance(getComputedStyle(surface).backgroundColor);
      return (Math.max(fg, bg) + 0.05) / (Math.min(fg, bg) + 0.05);
    });
  });
  const initialColors = await themeColors();
  check(initialColors.theme === 'light', `first visit follows the light OS preference (${JSON.stringify(initialColors)})`);
  check((await themeToggle.getAttribute('aria-checked')) === 'false', 'theme switch exposes its light state accessibly');
  check(await themeToggle.evaluate(el => el.nextElementSibling?.id === 'ui-language'), 'theme switch is directly to the left of the language selector');
  const lightColors = await themeColors();
  check(lightColors.monitor === 'rgb(255, 255, 255)' && lightColors.timeline === 'rgb(255, 255, 255)' && lightColors.ruler === 'rgb(250, 250, 250)', `preview and timeline use light surfaces (${JSON.stringify(lightColors)})`);
  const lightContrast = await contrastRatios();
  check(lightContrast.every(ratio => ratio >= 4.5), `light-mode primary text meets WCAG AA contrast (${lightContrast.map(ratio => ratio.toFixed(2)).join(', ')})`);
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.evaluate(() => localStorage.removeItem('vc.uiTheme'));
  await page.reload();
  await page.waitForSelector('.nle-timeline .tl-item');
  check((await themeColors()).theme === 'dark', 'first visit follows the dark OS preference');
  await page.emulateMedia({ colorScheme: 'light' });
  await page.evaluate(() => localStorage.removeItem('vc.uiTheme'));
  await page.reload();
  await page.waitForSelector('.nle-timeline .tl-item');
  await themeToggle.click();
  const darkColors = await themeColors();
  check(darkColors.theme === 'dark' && darkColors.monitor === 'rgb(41, 41, 41)' && darkColors.timeline === 'rgb(41, 41, 41)' && darkColors.ruler === 'rgb(31, 31, 31)' && darkColors.controlScheme === 'dark', `dark mode updates app and timeline surfaces/native controls (${JSON.stringify(darkColors)})`);
  const darkContrast = await contrastRatios();
  check(darkContrast.every(ratio => ratio >= 4.5), `dark-mode primary text meets WCAG AA contrast (${darkContrast.map(ratio => ratio.toFixed(2)).join(', ')})`);
  check(await themeToggle.getAttribute('aria-checked') === 'true' && await page.evaluate(() => localStorage.getItem('vc.uiTheme')) === 'dark', 'theme switch announces and saves the dark state');
  await page.reload();
  await page.waitForSelector('.nle-timeline .tl-item');
  check((await themeColors()).theme === 'dark' && await themeToggle.getAttribute('aria-checked') === 'true', 'saved theme is restored after reload');
  await themeToggle.click();
  check((await themeColors()).theme === 'light' && await page.evaluate(() => localStorage.getItem('vc.uiTheme')) === 'light', 'switch returns to light mode and saves the selection');
  const geo = () => page.evaluate(() => {
    const content = document.querySelector('.tl-content'), pps = parseFloat(getComputedStyle(content).getPropertyValue('--pps')), left0 = content.getBoundingClientRect().left;
    const items = [...document.querySelectorAll('.tl-item')].map(el => {
      const r = el.getBoundingClientRect();
      return { key: el.dataset.key, lane: el.parentElement.className, cls: el.className, start: (r.left - left0) / pps, end: (r.right - left0) / pps, top: r.top, sel: el.classList.contains('selected') };
    });
    return { pps, items, t: parseFloat(getComputedStyle(content).getPropertyValue('--t')) };
  });
  const find = (g, key, lane) => g.items.filter(i => i.key === key && (!lane || i.lane.includes(lane)));
  // a PATCH after op count n has arrived and the page has been redrawn with its result
  const settle = async (n) => {
    for (let i = 0; i < 60 && ops.length <= n; i++) await page.waitForTimeout(50);
    await page.waitForTimeout(250);
  };

  // ---- layout: NLE order (monitor + inspector over the timeline, the detailed panels after) ----
  const box = async (sel) => page.locator(sel).first().boundingBox();
  const viewRange = () => page.locator('.tl-scroll').evaluate(el => {
    const pps = parseFloat(getComputedStyle(el.firstElementChild).getPropertyValue('--pps'));
    return { start: el.scrollLeft / pps, span: (el.clientWidth - 16) / pps, pps };
  });
  const noOverlaps = async (name) => {
    const violations = await page.evaluate(() => {
      const failures = [];
      const rect = el => el.getBoundingClientRect();
      const overlap = (a, b) => Math.min(a.right, b.right) - Math.max(a.left, b.left) > 0.5
        && Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top) > 0.5;
      const disjoint = (elements, label) => {
        const rs = [...elements].map(rect);
        for (let i = 0; i < rs.length; i++) for (let j = i + 1; j < rs.length; j++)
          if (overlap(rs[i], rs[j])) { failures.push(`${label}: ${i}/${j}`); return; }
      };
      document.querySelectorAll('.tl-lane').forEach(lane => {
        disjoint(lane.querySelectorAll('.tl-item'), lane.className);
        const r = rect(lane);
        if ([...lane.children].filter(el => el.matches('.tl-item')).some(el => {
          const b = rect(el); return b.top < r.top || b.bottom > r.bottom + 0.5;
        })) failures.push(`${lane.className}: block outside track`);
      });
      disjoint(document.querySelectorAll('.nle-top > *'), 'top panels');
      disjoint([...document.querySelectorAll('.tl-tick:not(.minor)')].filter(el => el.textContent), 'ruler labels');
      disjoint(document.querySelectorAll('.appbar > *'), 'app bar controls');
      disjoint(document.querySelectorAll('.tl-toolbar > *'), 'toolbar');
      disjoint(document.querySelectorAll('.tl-tools > *'), 'zoom controls');
      disjoint(document.querySelectorAll('.tl-navigation > *'), 'navigator');
      const navTimes = [...document.querySelectorAll('.tl-navigation .tl-nav-time')];
      disjoint([...navTimes, document.querySelector('.tl-overview')], 'navigator endpoint timecodes');
      const tl = rect(document.querySelector('.nle-timeline')), qa = rect(document.querySelector('.cols-review'));
      if (overlap(tl, qa)) failures.push('timeline/detail panels');
      const heads = [...document.querySelectorAll('.tl-head')];
      document.querySelectorAll('.tl-lane').forEach((el, n) => {
        const a = rect(el), b = rect(heads[n]);
        if (Math.abs(a.top - b.top) > 0.5 || Math.abs(a.height - b.height) > 0.5) failures.push('track header alignment');
      });
      return failures;
    });
    check(violations.length === 0, `${name}: no overlapping blocks, controls or panels; track headers aligned (${violations.join('; ')})`);
  };
  const [mon, actions, insp, tlb, qaPanel] = await Promise.all(['.nle-monitor', '.nle-approval', '#inspector', '.nle-timeline', '.qa-panel'].map(box));
  check(mon.x < actions.x && Math.abs(mon.y - actions.y) < 2 && actions.y + actions.height <= insp.y,
    'Approval and inspector are stacked beside the monitor');
  check(tlb.y > Math.max(mon.y + mon.height, insp.y + insp.height) - 1 && tlb.width > 1300,
    'The timeline spans the full width under the top panels');
  check(qaPanel.y > tlb.y + tlb.height - 1, 'The detailed panels follow the timeline');
  const heads = await page.locator('.tl-head b').allTextContents();
  check(JSON.stringify(heads) === JSON.stringify(['M', 'T2', 'T1', 'V2', 'V1', 'A1', 'A2', 'A3']), `Tracks in NLE order: ${heads.join(' ')}`);
  check(await page.locator('.qa-timeline, .bgm-strip').count() === 0, 'The separate QA and BGM strips are replaced by the timeline');

  // ---- positions on the rendered-file axis (hand-computed from InsertMap) ----
  let g = await geo();
  const expect = { 'telop:t1': [4, 5.5], 'telop:t2': [5, 6], 'telop:t3': [12, 13], 'telop:t4': [15, 16], 'telop:h1': [11, 17], 'telop:e1': [26, 27],
    'insert:op': [0, 3], 'insert:card1': [13, 15], 'sfx:0': [26, null], 'cue:q1': [0, 20], 'cue:q2': [20, 35] };
  for (const [key, [s, e]] of Object.entries(expect)) {
    const [it] = find(g, key);
    check(it && near(it.start, s) && (e == null || near(it.end, e)), `${key} is drawn at ${s}–${e ?? ''} s on the file timeline (got ${it?.start.toFixed(2)}–${it?.end.toFixed(2)})`);
  }
  const clips = find(g, 'clip:c2', 'tl-v1');
  check(clips.length === 1 && near(clips[0].start, 15) && near(clips[0].end, 25), 'Cut c2 (body 10–20) plays after the card, at 15–25 s');
  check(find(g, 'clip:c3', 'tl-v2').length === 1, 'The inset clip is on V2');
  check(near(find(g, 'insert:card2')[0].start, 25) && find(g, 'insert:card2')[0].cls.includes('notch'), 'A disabled card is a notch at its position, taking no time');
  const qaT2 = g.items.find(i => i.key === 'qa:S-01:0'), t2 = find(g, 'telop:t2')[0];
  check(near(qaT2.start, t2.start, 0.01), 'The server-reported finding time lines up with its telop block');
  check(find(g, 'telop:t1')[0].top !== t2.top, 'Overlapping captions are stacked in separate rows');
  check(find(g, 'telop:t5')[0].cls.includes(' off'), 'A hidden caption is drawn dimmed');
  check(find(g, 'telop:e1')[0].cls.includes('unapproved') && find(g, 'telop:e1')[0].cls.includes('has-fail'), 'Unapproved text and its failed check are visible on the block');
  const gap = await page.locator('.tl-item[data-key="telop:h1"] .tl-gap').evaluate(el => ({ w: el.getBoundingClientRect().width }));
  check(near(gap.w / g.pps, 2, 0.05), 'A headline across a card shows the card as a gap');
  check(near(await page.locator('.tl-item[data-key="clip:c2"] .tl-xfade').evaluate(el => el.getBoundingClientRect().width) / g.pps, 0.5, 0.05), 'The cross-fade length is shown on the cut');
  const wave = await page.locator('.tl-wave path').evaluateAll(ps => ps.map(p => p.getAttribute('d')));
  check(wave.join('').match(/M/g).length === 4 && wave[0].startsWith('M4.000') && wave.join('').includes('M20.000') && wave.join('').includes('M26.000'),
    'Speech lane shows only words in the used ranges at their file times');
  check(await page.locator('.tl-duck path').count() === 1, 'BGM ducking is drawn on the BGM track');

  // ---- playhead ↔ video ----
  const ruler = await box('.tl-ruler');
  await page.mouse.click(ruler.x + 10 * g.pps, ruler.y + 10);
  await page.waitForFunction(() => Math.abs(document.querySelector('#pv video').currentTime - 10) < 0.1);
  g = await geo();
  check(near(g.t, 10, 0.1), 'Clicking the ruler seeks the video and moves the playhead');
  check((await page.locator('#tlNow').textContent()).startsWith('00:00:10'), 'Timecode shows the playhead position');
  await page.locator('#tlPlay').click();
  await page.waitForTimeout(700);
  const playing = await page.evaluate(() => ({ v: document.querySelector('#pv video').currentTime, t: parseFloat(getComputedStyle(document.querySelector('.tl-content')).getPropertyValue('--t')) }));
  await page.locator('#tlPlay').click();
  check(playing.v > 10.2 && Math.abs(playing.v - playing.t) < 0.2, `The playhead follows playback (video ${playing.v.toFixed(2)} / playhead ${playing.t.toFixed(2)})`);
  await page.locator('.tl-ruler').focus();
  await page.keyboard.press('Home');
  await page.keyboard.press('ArrowDown');
  check(near((await geo()).t, 3, 0.01), 'Down arrow on the ruler jumps to the next edit point');

  // ---- selection → inspector ----
  await page.locator('.tl-item[data-key="telop:t1"]').click();
  await page.waitForFunction(() => document.querySelector('#inspector .insp-text')?.value === 'はじめまして');
  check(near(await page.evaluate(() => document.querySelector('#pv video').currentTime), 4.05, 0.06), 'Selecting a telop seeks inside it');
  check((await page.locator('#inspector').textContent()).includes('0:04.0–0:05.5'), 'Inspector shows the file-time range');
  await page.keyboard.press('ArrowRight');
  await page.waitForFunction(() => document.querySelector('#inspector .insp-text')?.value === '重なる字幕');
  check(await page.locator('.tl-item[data-key="telop:t2"]').evaluate(el => el === document.activeElement), 'Arrow keys move along the track and the inspector follows');
  check((await page.locator('#inspector .insp-findings').textContent()).includes('S-01'), 'Inspector lists the findings for the selected telop');
  const scrollBefore = await page.evaluate(() => scrollY);
  await page.locator('.tl-item[data-key="qa:H-08:0"]').click();
  await page.waitForFunction(() => document.querySelector('.tl-item[data-key="telop:e1"]')?.classList.contains('selected'));
  check(await page.evaluate(() => scrollY) === scrollBefore, 'A finding marker selects its telop without scrolling the page away');
  await page.locator('#inspApprove').click();
  await page.waitForFunction(() => document.querySelector('.tl-item[data-key="telop:e1"]') && !document.querySelector('.tl-item[data-key="telop:e1"]').classList.contains('unapproved'));
  check(ops.at(-1).op === 'approve' && ops.at(-1).target === 'e1', 'Approving from the inspector sends the existing approve op');
  check(await page.locator('.tl-item[data-key="telop:e1"]').evaluate(el => el.classList.contains('selected')), 'Selection survives the redraw after an edit');
  await page.locator('.qa-panel .qa-seek[data-target="t2"]').click();
  await page.waitForFunction(() => document.querySelector('.tl-item[data-key="telop:t2"]')?.classList.contains('selected'));
  check(true, 'A finding in the QA panel selects its block on the timeline');
  await page.locator('.tl-item[data-key="clip:c2"]').first().click();
  await page.locator('#inspTransition').selectOption('0.3');
  await page.waitForFunction(() => document.querySelector('.tl-item[data-key="clip:c2"] .tl-xfade')?.style.width.includes('0.300'));
  check(ops.at(-1).op === 'set_clip_transition' && ops.at(-1).target === 'c2' && ops.at(-1).value === 0.3, 'The scene change of a selected cut can be changed in the inspector');

  // ---- trimming telops (body times through the inverse InsertMap) ----
  const edge = async (key, side) => {
    await page.locator(`.tl-item[data-key="${key}"]`).scrollIntoViewIfNeeded();
    const b = await box(`.tl-item[data-key="${key}"]`);
    return [side === 'e' ? b.x + b.width - 2 : side === 's' ? b.x + 2 : b.x + b.width / 2, b.y + b.height / 2];
  };
  const drag = async (key, side, dx, alt) => {
    const [x, y] = await edge(key, side);
    const n = ops.length;
    if (alt) await page.keyboard.down('Alt');
    await page.mouse.move(x, y); await page.mouse.down();
    await page.mouse.move(x + dx / 2, y, { steps: 3 }); await page.mouse.move(x + dx, y, { steps: 3 });
    await page.mouse.up();
    if (alt) await page.keyboard.up('Alt');
    await settle(n);
    return ops.slice(n);
  };
  g = await geo();
  let sent = await drag('telop:t1', 'e', 1 * g.pps, true);
  check(sent.length === 1 && sent[0].op === 'set_telop_time' && sent[0].target === 't1' && sent[0].value === 1 && near(sent[0].value2, 3.5, 0.04),
    `Dragging the end by 1 s without snapping sends body 1–3.5 (${JSON.stringify(sent[0])})`);
  g = await geo();
  sent = await drag('telop:t1', 'e', (6.0 - find(g, 'telop:t1')[0].end + 0.06) * g.pps, false);
  check(sent.length === 1 && sent[0].value2 === 3, `With snapping the end sticks to the next caption's end (body 3.0, got ${sent[0]?.value2})`);
  g = await geo();
  sent = await drag('telop:t4', 'm', 2 * g.pps, true);
  check(sent.length === 1 && near(sent[0].value, 12, 0.04) && near(sent[0].value2, 13, 0.04), 'Moving a whole caption keeps its length');
  g = await geo();
  check(near(find(g, 'telop:t4')[0].start, 17, 0.05), 'The moved caption is redrawn at its new file time');
  sent = await drag('telop:t3', 's', -20 * g.pps, true);
  check(sent.length === 1 && sent[0].value === 0, 'A start dragged before the beginning is clamped to 0');
  await page.locator('.tl-item[data-key="telop:t2"]').click();
  const n = ops.length;
  await page.keyboard.press('Alt+ArrowRight');
  await settle(n);
  check(ops.length === n + 1 && near(ops.at(-1).value, 2.1, 0.001) && near(ops.at(-1).value2, 3.1, 0.001), 'Alt+→ moves the focused caption by 0.1 s (keyboard alternative to dragging)');
  check(await page.locator('.tl-item[data-key="telop:t2"]').evaluate(el => el === document.activeElement), 'Keyboard focus stays on the edited block after the redraw');
  await page.keyboard.press('Alt+Shift+ArrowLeft');
  await settle(n + 1);
  check(near(ops.at(-1).value, 2.1, 0.001) && near(ops.at(-1).value2, 3.0, 0.001), 'Alt+Shift+← shortens its end by 0.1 s');
  await page.waitForFunction(() => document.querySelector('#pv video')?.currentTime > 4, null, { timeout: 5000 });
  check(true, 'The preview keeps its position across redraws after edits');

  // ---- zoom ----
  g = await geo();
  await page.locator('#tlZoomIn').click();
  const zoomed = await geo();
  check(near(zoomed.pps, g.pps * 1.5, 0.01) && near(find(zoomed, 'telop:t1')[0].start, find(g, 'telop:t1')[0].start, 0.01), 'Zooming keeps every block at the same time');
  await page.locator('#tlFit').click();
  check(near((await geo()).pps, g.pps, 0.01), 'Fit returns to the whole length');
  check(await page.locator('.tl-scroll').evaluate(el => el.scrollWidth <= el.clientWidth && el.scrollLeft === 0), 'At fit the whole length is visible without scrolling');
  await page.locator('#tlScale').selectOption('10');
  check(near((await viewRange()).span, 10), 'The time-span selector shows exactly 10 seconds');
  check(await page.locator('.tl-navigation > .tl-nav-time').count() === 2, 'The overview is flanked by start and end timecodes');
  const timeBeforePan = (await geo()).t;
  await page.locator('.tl-nav-pan').focus();
  await page.keyboard.press('End');
  check(near((await viewRange()).start, 25), 'Navigator End pans to the last ten seconds');
  check(near((await geo()).t, timeBeforePan), 'Panning does not seek the playhead');
  await page.keyboard.press('Home');
  await page.keyboard.press('ArrowRight');
  check(near((await viewRange()).start, 1, 0.05), 'Navigator arrows pan by ten percent of the view');
  const nav = await box('.tl-overview'), panBox = await box('.tl-nav-pan');
  await page.mouse.move(panBox.x + panBox.width / 2, panBox.y + panBox.height / 2);
  await page.mouse.down();
  await page.mouse.move(panBox.x + panBox.width / 2 + nav.width * 5 / 35, panBox.y + panBox.height / 2, { steps: 5 });
  await page.mouse.up();
  check(near((await viewRange()).start, 6, 0.1) && near((await viewRange()).span, 10), 'Dragging the navigator center pans five seconds without changing scale');
  const endHandle = await box('.tl-nav-edge[data-edge="end"]'), beforeResize = await viewRange();
  await page.mouse.move(endHandle.x + endHandle.width / 2, endHandle.y + endHandle.height / 2);
  await page.mouse.down();
  await page.mouse.move(endHandle.x + endHandle.width / 2 - nav.width * 2 / 35, endHandle.y + endHandle.height / 2, { steps: 5 });
  await page.mouse.up();
  const afterResize = await viewRange();
  check(near(afterResize.start, beforeResize.start, 0.1) && near(afterResize.span, 8, 0.1), `Dragging the navigator edge zooms while keeping the other edge fixed (${JSON.stringify(beforeResize)} -> ${JSON.stringify(afterResize)})`);
  await page.locator('.tl-nav-edge[data-edge="start"]').focus();
  await page.keyboard.press('ArrowRight');
  check(near((await viewRange()).span, 7.2, 0.1), 'Navigator edges have a keyboard resizing alternative');
  await page.locator('#tlScale').selectOption('10');
  await page.locator('.tl-ruler').focus();
  const beforeKeyZoom = await viewRange();
  await page.keyboard.press('=');
  check(near((await viewRange()).pps, beforeKeyZoom.pps * 1.5, 0.01), 'Equals/plus zooms in from the timeline');
  await page.keyboard.press('-');
  check(near((await viewRange()).pps, beforeKeyZoom.pps, 0.01), 'Minus zooms out from the timeline');
  await page.keyboard.press('\\');
  check(near((await viewRange()).span, 35, 0.1), 'Backslash fits the complete video');
  await noOverlaps('Short plan');

  // ---- narrow windows ----
  for (const width of [900, 360]) {
    await page.setViewportSize({ width, height: 900 });
    await page.waitForTimeout(200);
    const b = await box('.nle-timeline'), s = await page.locator('.tl-scroll').evaluate(el => ({ w: el.clientWidth, sw: el.scrollWidth }));
    const pageWidth = await page.evaluate(() => document.documentElement.scrollWidth);
    check(b.x + b.width <= width + 1 && pageWidth <= width + 1 && s.sw >= s.w, `The timeline fits and scrolls inside itself at ${width}px`);
    await noOverlaps(`${width}px short plan`);
  }
  // Ten-minute interview: dense captions, titles, findings and point events, plus more than eight simultaneous captions.
  plan.timeline = [{ ...plan.timeline[0], src_in: 0, src_out: 600 }];
  plan.inserts = [{ id: 'off', kind: 'card', at: 90, duration: 2, text: 'Unused', enabled: false, approved: true }];
  const caption = plan.telops[0], title = plan.telops.at(-1);
  plan.telops = [
    ...Array.from({ length: 847 }, (_, n) => ({ ...caption, id: `dense${n}`, start: n * 600 / 847, end: n * 600 / 847 + 0.55, text: `Caption ${n}: long text must stay inside its own block` })),
    ...Array.from({ length: 121 }, (_, n) => ({ ...title, id: `title${n}`, start: n * 4.9, end: n * 4.9 + 2 })),
    ...Array.from({ length: 12 }, (_, n) => ({ ...caption, id: `overlap${n}`, start: 5, end: 15 })),
  ];
  plan.today_agenda = Array.from({ length: 10 }, (_, n) => ({ title: `Chapter ${n}`, start: n * 60 }));
  plan.audio.sfx = Array.from({ length: 112 }, (_, n) => ({ kind: 'pop', t: 1 + n * 0.03, gain_db: 0 }));
  plan.audio.bgm_cues = [];
  qa.splice(0, qa.length, { check_id: 'S-01', status: 'warn', message: 'Dense warnings', items:
    Array.from({ length: 160 }, (_, n) => ({ kind: 'telop', target: `dense${n}`, start: 1 + n * 0.02, end: 1.01 + n * 0.02 })) });
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.reload();
  await page.waitForSelector('.tl-item[data-key="telop:overlap11"]');
  check(near((await viewRange()).span, 60, 0.1), 'A ten-minute plan opens at a useful sixty-second editing scale, not fit');
  check(await page.locator('.tl-scroll').evaluate(el => el.scrollWidth > el.clientWidth * 9), 'Long-form content scrolls horizontally inside the timeline');
  const overlaps = (await geo()).items.filter(i => i.key.startsWith('telop:overlap'));
  check(new Set(overlaps.map(i => i.top)).size === 12, 'All twelve simultaneous captions have separate rows (no eight-row cap)');
  await noOverlaps('Dense long-form editing scale');
  await page.locator('.tl-item[data-key="telop:dense0"]').click();
  await page.locator('#tlScale').selectOption('10');
  await page.locator('.tl-nav-pan').focus();
  await page.keyboard.press('ArrowRight');
  const beforePatch = await viewRange(), nOps = ops.length;
  const beforeTrackScroll = await page.locator('.tl-body').evaluate(el => { el.scrollTop = 60; return el.scrollTop; });
  await page.waitForTimeout(50);
  await page.locator('#inspector .insp-text').fill('Edited caption');
  await page.locator('#inspector .insp-text').press('Tab');
  await settle(nOps);
  const afterPatch = await viewRange();
  check(ops.length === nOps + 1 && near(afterPatch.pps, beforePatch.pps, 0.02) && near(afterPatch.start, beforePatch.start, 0.05), 'Zoom and horizontal position survive editing and redraw');
  check(beforeTrackScroll > 0 && await page.locator('.tl-body').evaluate(el => el.scrollTop) === beforeTrackScroll, 'Vertical track scroll position survives editing and redraw');
  for (const width of [2000, 1440, 900, 360]) {
    await page.setViewportSize({ width, height: 1000 });
    await page.locator('#tlFit').click();
    await page.waitForTimeout(100);
    check(await page.locator('.tl-scroll').evaluate(el => el.scrollWidth <= el.clientWidth + 1 && el.scrollLeft === 0), `Fit shows all 600 seconds at ${width}px`);
    check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), `No page-level horizontal overflow at ${width}px`);
    await noOverlaps(`${width}px dense whole-video view`);
    await page.locator('#tlScale').selectOption('10');
    check((await box('.tl-nav-pan')).width >= 12, `The navigator retains a draggable center at ${width}px on a ten-minute plan`);
    await page.locator('.tl-nav-pan').focus();
    await page.keyboard.press('End');
    check(near((await viewRange()).start, 590, 0.1), `Can navigate to the end of the long plan at ${width}px`);
    await noOverlaps(`${width}px zoomed end view`);
  }
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.locator('#tlScale').selectOption('60');
  await page.locator('.tl-nav-pan').focus();
  await page.keyboard.press('Home');
  await page.locator('.tl-ruler').scrollIntoViewIfNeeded();
  const s = await page.locator('.tl-scroll').boundingBox();
  await page.mouse.move(s.x + s.width / 2, s.y + 10);
  const beforeWheel = await viewRange(), anchorTime = beforeWheel.start + s.width / 2 / beforeWheel.pps;
  await page.keyboard.down('Control');
  await page.mouse.wheel(0, -180);
  await page.keyboard.up('Control');
  await page.waitForTimeout(150);
  const afterWheel = await viewRange();
  check(afterWheel.pps > beforeWheel.pps && near(afterWheel.start + s.width / 2 / afterWheel.pps, anchorTime, 0.1), 'Ctrl+wheel zoom keeps pointer time anchored');
  await page.keyboard.down('Shift');
  await page.mouse.wheel(0, 200);
  await page.keyboard.up('Shift');
  await page.waitForTimeout(150);
  check((await viewRange()).start > afterWheel.start, 'Shift+wheel pans horizontally');
  for (const language of ['en', 'zh-CN', 'ko']) {
    await page.evaluate(language => localStorage.setItem('vc.uiLanguage', language), language);
    await page.reload();
    await page.waitForSelector('.tl-item[data-key="telop:dense0"]');
    const themeLabel = (await page.locator('.theme-mode-light').textContent()).trim();
    check(themeLabel === ({ en: 'Light', 'zh-CN': '浅色', ko: '라이트' })[language] && await themeColors().then(colors => colors.theme === 'light'), `${language} theme toggle is translated without changing the saved theme`);
    await page.setViewportSize({ width: 360, height: 900 });
    await noOverlaps(`${language} narrow-window controls`);
  }
  await page.evaluate(() => localStorage.setItem('vc.uiLanguage', 'ja'));
  await page.setViewportSize({ width: 1440, height: 1000 });
  if (process.argv[3]) {
    plan.telops = plan.telops.filter(t => !t.id.startsWith('overlap'));
    plan.audio.sfx = plan.audio.sfx.map((e, n) => ({ ...e, t: 2 + n * 5.3 }));
    qa[0].items = qa[0].items.map((it, n) => ({ ...it, start: n * 3.7, end: n * 3.7 + 0.3 }));
    await page.reload();
    await page.waitForSelector('.tl-item[data-key="telop:dense0"]');
    await page.locator('.tl-item[data-key="telop:dense10"]').click();
    await page.waitForFunction(() => document.querySelector('#pv video')?.readyState >= 2 && !document.querySelector('#pv video').seeking);
    await page.locator('.nle').screenshot({ path: process.argv[3] });
    await page.locator('#tlScale').selectOption('10');
    const zoomImage = process.argv[3].replace(/\.png$/i, '-zoom.png');
    await page.locator('.nle-timeline').screenshot({ path: zoomImage });
    console.log(`Screenshot: ${process.argv[3]}`);
    console.log(`Zoom screenshot: ${zoomImage}`);
  }
  check(errors.length === 0, `No browser errors: ${errors.join('; ')}`);
  console.log(`${count}/${count} timeline checks passed (mock API fixtures)`);
} finally {
  await browser.close();
  fs.unlinkSync(videoFile);
  fs.rmdirSync(tempDir);
}
