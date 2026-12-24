// Review timeline (確認・修正): an NLE-style multi-track view of one edit plan on the RENDERED-FILE time axis.
// Telops, SFX, chapters, BGM cues and speech live on the body timeline and are mapped with the rules of Planning.InsertMap
// (enabled inserts push later content back). Only telop timing is edited here (set_telop_time, already editable as numbers);
// whole ranges are deleted from the 区間を削除 form (cut_range, sentence-free seconds) rather than by dragging clips.
import { trUi } from './i18n.js';

const esc = (v) => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const EPS = 1e-3;
const ORDER = { opening: 0, speaker: 1, recap: 2, card: 3 };
export const MIN_TELOP_SEC = 0.3; // PlanEditor.MinTelopSec
const MAX_PPS = 240;
const TICK_STEPS = [0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800];
const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v));
const tc = (x) => `${Math.floor(x / 60)}:${(x % 60).toFixed(1).padStart(4, '0')}`;
const pad = (n) => String(n).padStart(2, '0');
export const timecode = (t, fps = 30) => {
  const rate = Math.max(1, Math.round(fps)), f = Math.max(0, Math.round(t * rate)), s = Math.floor(f / rate);
  return `${pad(Math.floor(s / 3600))}:${pad(Math.floor(s / 60) % 60)}:${pad(s % 60)}:${pad(f % rate)}`;
};

/** Planning.InsertMap: body time ↔ rendered-file time. */
export function insertMap(inserts) {
  const active = (inserts ?? []).filter(i => i.enabled && i.duration > 0).sort((a, b) => a.at - b.at || (ORDER[a.kind] ?? 4) - (ORDER[b.kind] ?? 4));
  // a start exactly at an insert plays after it; an end there plays before it
  const toFinal = (t, end = false) => t + active.reduce((a, i) => a + (i.at < t - EPS || (!end && i.at <= t + EPS) ? i.duration : 0), 0);
  const startOf = (ins) => { let off = 0; for (const i of active) { if (i.id === ins.id) break; off += i.duration; } return ins.at + off; };
  // a body span on the final timeline, split around inserts inside it (nothing is drawn over a card or bumper)
  const span = (start, end) => {
    const cuts = [...new Set(active.map(i => i.at).filter(a => a > start + EPS && a < end - EPS))].sort((a, b) => a - b);
    const res = []; let a0 = start;
    for (const c of [...cuts, end]) { const s = toFinal(a0), e = toFinal(c, true); if (e - s > EPS) res.push([s, e]); a0 = c; }
    return res;
  };
  // inverse: a final time inside an insert maps to the insert's body position
  const toBody = (f) => {
    let off = 0;
    for (const i of active) { const s = i.at + off; if (f < s) return f - off; if (f < s + i.duration) return i.at; off += i.duration; }
    return f - off;
  };
  return { active, toFinal, startOf, span, toBody };
}

// greedy interval packing: overlapping items get their own row instead of hiding each other
function pack(items, pps = null) {
  const ends = [];
  for (const it of [...items].sort((a, b) => a.start - b.start || b.end - a.end)) {
    const end = pps == null ? it.end : it.start + Math.max(it.min ?? 2, (it.end - it.start) * pps) / pps;
    let r = ends.findIndex(e => e <= it.start);
    if (r < 0) r = ends.length;
    ends[r] = end;
    it.row = r;
  }
  return Math.max(1, ends.length);
}

/**
 * ctx: { words, qa (localized results), typeLabel, insertName(i), insertGroup(i), assetName(id), roleName, trackLabel(id), cueColor(id) }
 */
export function buildTimeline(plan, ctx) {
  const map = insertMap(plan.inserts);
  const { toFinal, startOf, span } = map;
  const clips = []; let body = 0;
  for (const [n, c] of plan.timeline.entries()) { const len = (c.src_out - c.src_in) / (c.speed || 1); clips.push({ c, n, b0: body, b1: body + len }); body += len; }
  const total = Math.max(0.1, body + map.active.reduce((a, i) => a + i.duration, 0));
  const range = (s, e) => `${tc(s)}–${tc(e)}`;
  const offText = trUi('tl.state.off'), unapprovedText = trUi('tl.state.unapproved');

  // worst finding per telop/insert, drawn on the block itself
  const flagged = new Map();
  for (const q of ctx.qa) if (q.status === 'fail' || q.status === 'warn') for (const it of q.items ?? []) {
    const k = `${it.kind}:${it.target}`;
    if (flagged.get(k) !== 'fail') flagged.set(k, q.status);
  }

  const marks = [], flags = [];
  for (const q of ctx.qa) if (q.status === 'fail' || q.status === 'warn') (q.items ?? []).forEach((it, n) => {
    if (!Number.isFinite(it.start)) return;
    const end = Math.max(it.start, it.end ?? it.start);
    marks.push({ key: `qa:${q.check_id}:${n}`, kind: 'qa', cls: q.status, start: it.start, end, min: 6, label: q.check_id,
      aria: `${q.check_id} ${tc(it.start)} ${it.detail ?? ''}`, target: it.target, targetKind: it.kind });
  });
  (plan.today_agenda ?? []).forEach((c, n) => { const t = toFinal(c.start); flags.push({ key: `ch:${n}`, kind: 'flag', start: t, end: t, label: c.title, aria: `${tc(t)} ${c.title}` }); });
  (plan.demo?.steps ?? []).forEach(s => { const t = toFinal(s.start); flags.push({ key: `step:${s.number}`, kind: 'flag', start: t, end: t, label: `STEP ${s.number}`, aria: `${tc(t)} STEP ${s.number} ${s.title}` }); });
  const qaRows = marks.length ? pack(marks) : 0;
  flags.forEach(f => { f.row = qaRows; });

  const telopItem = (t) => {
    const segs = span(t.start, t.end);
    const start = segs[0]?.[0] ?? toFinal(t.start), end = segs.at(-1)?.[1] ?? toFinal(t.end, true);
    const finding = flagged.get(`telop:${t.id}`);
    const states = [t.enabled ? '' : offText, t.approved ? '' : unapprovedText].filter(Boolean).join(' ');
    return { key: `telop:${t.id}`, kind: 'telop', id: t.id, b0: t.start, b1: t.end, start, end, editable: true,
      cls: `ty-${t.type}${t.approved ? '' : ' unapproved'}${finding ? ` has-${finding}` : ''}`, off: !t.enabled,
      gaps: segs.slice(1).map((g, i) => [segs[i][1], g[0]]), label: t.text,
      aria: `${ctx.typeLabel[t.type] ?? t.type} ${range(start, end)} ${t.text}${states ? ` (${states})` : ''}` };
  };
  const caps = plan.telops.filter(t => t.type === 'caption').map(telopItem);
  const titles = plan.telops.filter(t => t.type !== 'caption').map(telopItem);

  const v1 = [], v2 = [];
  for (const { c, n, b0, b1 } of clips) {
    const speed = c.speed && c.speed !== 1 ? ` ×${c.speed}` : '';
    const label = `${ctx.assetName(c.asset_id)}${speed}`;
    const role = c.role && c.role !== 'body' ? ` (${ctx.roleName[c.role] ?? c.role})` : '';
    span(b0, b1).forEach(([s, e], k) => {
      v1.push({ key: `clip:${c.clip_id}`, kind: 'clip', id: c.clip_id, cls: `role-${c.role ?? 'body'}`, start: s, end: e, label,
        xfade: n > 0 && k === 0 ? Number(c.transition_sec ?? 0) : 0, aria: `${trUi('m565', [c.clip_id])} ${range(s, e)} ${label}${role}` });
      if (c.pip || c.panels?.length) {
        const pipLabel = c.pip ? ctx.assetName(c.pip.asset_id) : trUi('tl.split');
        v2.push({ key: `clip:${c.clip_id}`, kind: 'clip', id: c.clip_id, cls: 'pip', start: s, end: e, label: pipLabel, aria: `${trUi('tl.track.pip')} ${range(s, e)} ${pipLabel}` });
      }
    });
  }
  for (const i of plan.inserts ?? []) {
    const on = i.enabled && i.duration > 0, s = on ? startOf(i) : toFinal(i.at), e = on ? s + i.duration : s;
    const name = ctx.insertName(i), finding = flagged.get(`insert:${i.id}`);
    const unapproved = (i.kind === 'card' || i.kind === 'recap') && i.text && !i.approved;
    v1.push({ key: `insert:${i.id}`, kind: 'insert', id: i.id, start: s, end: e, min: on ? 2 : 10, off: !on,
      cls: `ins-${ctx.insertGroup(i)}${on ? '' : ' notch'}${unapproved ? ' unapproved' : ''}${finding ? ` has-${finding}` : ''}`,
      label: i.text ? `${name} ${i.text}` : name,
      aria: `${name} ${on ? range(s, e) : tc(s)}${i.text ? ` ${i.text}` : ''}${on ? '' : ` (${offText})`}${unapproved ? ` (${unapprovedText})` : ''}` });
  }

  // speech: transcript words of the used ranges (master time → body → final), one path per speaker
  const speech = new Map(), raw = ctx.words ?? [];
  const words = raw.every((w, i) => i === 0 || raw[i - 1].t0 <= w.t0) ? raw : [...raw].sort((x, y) => x.t0 - y.t0);
  // start each clip's scan near its range (a word is never longer than 30 s) instead of at the first word
  const firstFrom = (t) => { let lo = 0, hi = words.length; while (lo < hi) { const mid = (lo + hi) >> 1; if (words[mid].t0 < t - 30) lo = mid + 1; else hi = mid; } return lo; };
  for (const { c, b0, b1 } of clips) {
    const ain = c.audio_in ?? c.src_in, aout = ain + (c.src_out - c.src_in), sp = c.speed || 1;
    for (let n = firstFrom(ain); n < words.length && words[n].t0 <= aout; n++) {
      const w = words[n], mid = (w.t0 + w.t1) / 2;
      if (mid < ain || mid > aout) continue;
      const s = toFinal(clamp(b0 + (w.t0 - ain) / sp, b0, b1)), e = toFinal(clamp(b0 + (w.t1 - ain) / sp, b0, b1), true);
      if (e - s <= EPS) continue;
      const spk = Number(w.speaker) || 0;
      if (!speech.has(spk)) speech.set(spk, []);
      speech.get(spk).push([s, e]);
    }
  }

  const a = plan.audio, cues = a.bgm_cues ?? [], bgmOn = !!a.bgm;
  const starts = cues.map((c, n) => n === 0 ? 0 : toFinal(c.t0));
  const bgm = !bgmOn ? [] : cues.length
    ? cues.map((c, n) => {
      const s = starts[n], e = n + 1 < cues.length ? starts[n + 1] : total, label = c.track ? ctx.trackLabel(c.track) : trUi('m041');
      return { key: `cue:${c.id}`, kind: 'cue', id: c.id, cls: c.track ? '' : 'none', color: c.track ? ctx.cueColor(c.track) : null, start: s, end: e, label, aria: `BGM ${range(s, e)} ${label}` };
    })
    : [{ key: 'bgm', kind: 'bgm', start: 0, end: total, label: ctx.trackLabel(a.bgm), aria: `BGM ${ctx.trackLabel(a.bgm)}` }];
  const ducks = bgmOn ? (a.duck_spans ?? []).map(d => [toFinal(d.t0), toFinal(d.t1, true), d.db]) : [];
  const sfx = (a.sfx ?? []).map((e, n) => { const t = toFinal(e.t); return { key: `sfx:${n}`, kind: 'sfx', id: String(n), cls: a.sfx_enabled ? '' : 'none', start: t, end: t, min: 10, label: e.kind, aria: `${trUi('tl.track.sfx')} ${tc(t)} ${e.kind}` }; });

  const rowsOf = (items) => items.length ? pack(items) : 1;
  const tracks = [
    { id: 'mk', short: 'M', label: trUi('tl.track.markers'), items: [...marks, ...flags], rows: qaRows + (flags.length ? 1 : 0) || 1, rowH: 14 },
    { id: 't2', short: 'T2', label: trUi('tl.track.titles'), items: titles, rows: rowsOf(titles), rowH: 26 },
    { id: 't1', short: 'T1', label: trUi('tl.track.captions'), items: caps, rows: rowsOf(caps), rowH: 26 },
    ...(v2.length ? [{ id: 'v2', short: 'V2', label: trUi('tl.track.pip'), items: v2, rows: 1, rowH: 26 }] : []),
    { id: 'v1', short: 'V1', label: trUi('tl.track.video'), items: v1, rows: 1, rowH: 40 },
    { id: 'a1', short: 'A1', label: trUi('tl.track.speech'), items: [], speech, rows: 1, rowH: 26 },
    { id: 'a2', short: 'A2', label: 'BGM', items: bgm, ducks, rows: 1, rowH: 30 },
    ...(sfx.length ? [{ id: 'a3', short: 'A3', label: trUi('tl.track.sfx'), items: sfx, rows: 1, rowH: 22 }] : []),
  ];
  const round = (x) => Math.round(x * 1000) / 1000;
  const editPoints = [...new Set([0, total, ...v1.flatMap(i => [i.start, i.end]), ...caps.flatMap(i => [i.start, i.end]), ...titles.flatMap(i => [i.start, i.end])].map(round))].sort((x, y) => x - y);
  const snapBase = [...new Set([0, total, ...v1.flatMap(i => [i.start, i.end]), ...[...speech.values()].flat(2)].map(round))];
  return { total, body, map, tracks, editPoints, snapBase, telops: [...caps, ...titles], fps: plan.canvas?.fps || 30 };
}

const px = (s) => `calc(${s.toFixed(3)} * var(--pps))`;
function itemHtml(it, rowH) {
  const width = `width:max(${it.min ?? 2}px, ${px(it.end - it.start)});`;
  const style = `left:${px(it.start)};${width}top:${(it.row ?? 0) * rowH + 1}px;height:${rowH - 2}px;${it.color ? `--c:${it.color};` : ''}`;
  const gaps = (it.gaps ?? []).map(([s, e]) => `<span class="tl-gap" style="left:${px(s - it.start)};width:${px(e - s)}"></span>`).join('');
  const xfade = it.xfade > 0 ? `<span class="tl-xfade" style="width:${px(it.xfade)}"></span>` : '';
  const handles = it.editable ? '<span class="tl-h s"></span><span class="tl-h e"></span>' : '';
  const target = it.target ? ` data-target="${esc(it.target)}" data-tkind="${esc(it.targetKind)}"` : '';
  return `<button type="button" class="tl-item k-${esc(it.kind)} ${esc(it.cls ?? '')}${it.off ? ' off' : ''}" data-key="${esc(it.key)}"${target} tabindex="-1" style="${style}" aria-label="${esc(it.aria)}" title="${esc(it.aria)}">${gaps}${xfade}<span class="tl-label">${esc(it.label)}</span>${handles}</button>`;
}
function laneHtml(tr, total) {
  const h = tr.rows * tr.rowH;
  let extra = '';
  if (tr.speech) extra = `<svg class="tl-wave" viewBox="0 0 ${total} 1" preserveAspectRatio="none" aria-hidden="true">${[...tr.speech].map(([k, spans]) => `<path class="spk${k % 4}" d="${spans.map(([s, e]) => `M${s.toFixed(3)} .18h${(e - s).toFixed(3)}v.64h-${(e - s).toFixed(3)}z`).join('')}"/>`).join('')}</svg>`;
  if (tr.ducks?.length) extra = `<svg class="tl-duck" viewBox="0 0 ${total} 100" preserveAspectRatio="none" aria-hidden="true"><path d="${tr.ducks.map(([s, e, db]) => `M${s.toFixed(3)} 100h${(e - s).toFixed(3)}v-${Math.min(100, 20 + db * 4).toFixed(0)}h-${(e - s).toFixed(3)}z`).join('')}"/></svg>`;
  const empty = !tr.items.length && !tr.speech?.size ? `<span class="tl-empty">${trUi('m041')}</span>` : '';
  return `<div class="tl-lane tl-${tr.id}" role="group" aria-label="${esc(tr.label)}" style="height:${h}px">${tr.items.map(it => itemHtml(it, tr.rowH)).join('')}${extra}${empty}</div>`;
}

const ICON = {
  prev: '<svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true" fill="currentColor"><path d="M3 2h1.5v12H3zM14 2v12L5.5 8z"/></svg>',
  next: '<svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true" fill="currentColor"><path d="M11.5 2H13v12h-1.5zM2 2v12l8.5-6z"/></svg>',
  play: '<svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true" fill="currentColor"><path d="M4 2v12l10-6z"/></svg>',
  pause: '<svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true" fill="currentColor"><path d="M3.5 2h3v12h-3zM9.5 2h3v12h-3z"/></svg>',
};

export function transportHtml(model, hasVideo) {
  return `<div class="tl-transport" role="group" aria-label="${trUi('tl.transport')}">
    <button type="button" class="tl-tool" id="tlPrevEdit" aria-label="${trUi('tl.prevEdit')}" title="${trUi('tl.prevEdit')}">${ICON.prev}</button>
    <button type="button" class="tl-tool" id="tlPlay" aria-label="${trUi('tl.play')}" title="${trUi('tl.play')}" ${hasVideo ? '' : 'disabled'}>${ICON.play}</button>
    <button type="button" class="tl-tool" id="tlNextEdit" aria-label="${trUi('tl.nextEdit')}" title="${trUi('tl.nextEdit')}">${ICON.next}</button>
    <span class="tl-tc"><span id="tlNow">${timecode(0, model.fps)}</span><span class="tl-tc-total"> / ${timecode(model.total, model.fps)}</span></span>
  </div>`;
}

export function timelineHtml(model, state) {
  const { tracks, total } = model;
  const heads = tracks.map(tr => `<div class="tl-head" style="height:${tr.rows * tr.rowH}px" title="${esc(tr.label)}"><b>${tr.short}</b><span>${esc(tr.label)}</span>${tr.items.length && tr.id !== 'mk' ? `<span class="tl-count">${tr.items.filter(i => !i.off).length}</span>` : ''}</div>`).join('');
  return `<section class="card nle-timeline" aria-labelledby="tl-title">
    <div class="tl-toolbar">
      <h2 id="tl-title">${trUi('tl.title')}</h2>
      <p class="caption tl-help">${trUi('tl.help')}</p>
      <div class="tl-tools">
        <button type="button" class="tl-tool" id="tlSnap" aria-pressed="${state.snap ? 'true' : 'false'}" title="${trUi('tl.snapHelp')}">${trUi('tl.snap')}</button>
        <label class="tl-scale-label" for="tlScale">${trUi('tl.scale')}</label>
        <select id="tlScale" class="tl-tool">
          <option value="custom">${trUi('tl.scaleCustom')}</option>
          ${[10, 30, 60, 300].map(s => `<option value="${s}">${trUi('tl.seconds', [s])}</option>`).join('')}
          <option value="fit">${trUi('tl.fit')}</option>
        </select>
        <button type="button" class="tl-tool" id="tlZoomOut" aria-label="${trUi('tl.zoomOut')}" title="${trUi('tl.zoomOut')}">−</button>
        <input type="range" id="tlZoom" min="0" max="1000" step="1" value="0" aria-label="${trUi('tl.zoom')}">
        <button type="button" class="tl-tool" id="tlZoomIn" aria-label="${trUi('tl.zoomIn')}" title="${trUi('tl.zoomIn')}">+</button>
        <button type="button" class="tl-tool" id="tlFit">${trUi('tl.fit')}</button>
      </div>
    </div>
    <div class="tl-view-info"><span id="tlVisible"></span><span>${trUi('tl.navigationHelp')}</span></div>
    <div class="tl-body" style="--tl-total:${total.toFixed(3)}">
      <div class="tl-heads" aria-hidden="true"><div class="tl-head-ruler">${timecode(model.total, model.fps)}</div>${heads}</div>
      <div class="tl-scroll">
        <div class="tl-content">
          <div class="tl-ruler" role="slider" tabindex="0" aria-label="${trUi('tl.ruler')}" aria-valuemin="0" aria-valuemax="${total.toFixed(2)}" aria-valuenow="0" aria-valuetext="${timecode(0, model.fps)}"><div class="tl-ticks"></div></div>
          ${tracks.map(tr => laneHtml(tr, total)).join('')}
          <div class="tl-playhead" aria-hidden="true"></div>
          <div class="tl-snapline" aria-hidden="true" hidden></div>
          <div class="tl-tip" aria-hidden="true" hidden></div>
        </div>
      </div>
    </div>
    <div class="tl-navigation" role="group" aria-label="${trUi('tl.navigator')}">
      <span class="tl-nav-time">${timecode(0, model.fps)}</span>
      <div class="tl-overview">
        <div class="tl-window">
          <button type="button" class="tl-nav-edge" data-edge="start" aria-label="${trUi('tl.viewStart')}"></button>
          <div class="tl-nav-pan" role="slider" tabindex="0" aria-label="${trUi('tl.navigator')}" aria-valuemin="0" aria-valuemax="${total}" aria-valuenow="0"></div>
          <button type="button" class="tl-nav-edge" data-edge="end" aria-label="${trUi('tl.viewEnd')}"></button>
        </div>
      </div>
      <span class="tl-nav-time">${timecode(total, model.fps)}</span>
    </div>
  </section>`;
}

const nearest = (sorted, t) => {
  let lo = 0, hi = sorted.length - 1;
  if (hi < 0) return null;
  while (lo < hi) { const mid = (lo + hi) >> 1; if (sorted[mid] < t) lo = mid + 1; else hi = mid; }
  const a = sorted[lo], b = sorted[lo - 1];
  return b != null && Math.abs(b - t) < Math.abs(a - t) ? b : a;
};

/**
 * state (kept by the caller across redraws): { zoom, scrollLeft, trackScrollTop, snap, time }
 * hooks: { video(), selected, onSelect(key), onTarget(kind, target), onTelopTime(id, start, end) } — times in body seconds
 */
export function wireTimeline(root, model, state, hooks) {
  const box = root.querySelector('.nle-timeline');
  if (!box) return null;
  const scroll = box.querySelector('.tl-scroll'), content = box.querySelector('.tl-content'), ruler = box.querySelector('.tl-ruler');
  const trackViewport = box.querySelector('.tl-body');
  const ticks = ruler.querySelector('.tl-ticks'), zoomInput = box.querySelector('#tlZoom');
  const scaleInput = box.querySelector('#tlScale'), visible = box.querySelector('#tlVisible');
  const overview = box.querySelector('.tl-overview'), windowEl = box.querySelector('.tl-window'), pan = box.querySelector('.tl-nav-pan');
  const snapLine = box.querySelector('.tl-snapline'), tip = box.querySelector('.tl-tip');
  const nowEl = root.querySelector('#tlNow'), playBtn = root.querySelector('#tlPlay');
  const { total, fps } = model;
  const flat = model.tracks.flatMap(t => t.items);
  const els = [...content.querySelectorAll('.tl-item')];
  const itemOf = new Map(els.map((el, n) => [el, flat[n]]));
  const lanes = [...content.querySelectorAll('.tl-lane')];
  const heads = [...box.querySelectorAll('.tl-head')];
  const laneItems = new Map(lanes.map(l => [l, [...l.querySelectorAll('.tl-item')].sort((x, y) => itemOf.get(x).start - itemOf.get(y).start)]));
  let pps = 4, fitPps = 4, now = 0, suppressClick = false, tickFrame = 0;

  const maxPps = () => Math.max(MAX_PPS, fitPps);
  const viewWidth = () => Math.max(1, scroll.clientWidth - 16);
  const viewRange = () => [scroll.scrollLeft / pps, Math.min(total, (scroll.scrollLeft + viewWidth()) / pps)];
  const updateView = () => {
    const [start, end] = viewRange(), span = end - start;
    const overviewWidth = overview.clientWidth;
    // Like a scrollbar thumb, keep the navigator usable even at frame-level zoom on long videos.
    const thumbWidth = Math.min(overviewWidth, Math.max(36, span / total * overviewWidth));
    visible.textContent = `${timecode(start, fps)} – ${timecode(end, fps)}`;
    windowEl.style.left = `${total > span ? clamp(start / (total - span), 0, 1) * (overviewWidth - thumbWidth) : 0}px`;
    windowEl.style.width = `${thumbWidth}px`;
    pan.setAttribute('aria-valuemax', String(Math.max(0, total - span)));
    pan.setAttribute('aria-valuenow', start.toFixed(2));
    pan.setAttribute('aria-valuetext', visible.textContent);
    scaleInput.value = state.zoom <= 1.001 ? 'fit' : [10, 30, 60, 300].find(s => Math.abs(s - span) < 0.1)?.toString() ?? 'custom';
    zoomInput.setAttribute('aria-valuetext', trUi('tl.seconds', [span.toFixed(1)]));
    box.querySelector('#tlZoomOut').disabled = pps <= fitPps + 1e-6;
    box.querySelector('#tlZoomIn').disabled = pps >= maxPps() - 1e-6;
    state.scrollLeft = scroll.scrollLeft;
  };
  const layoutTracks = () => {
    model.tracks.forEach((tr, n) => {
      // Pack the rendered hit areas, not just time spans: even a zero-length marker occupies pixels.
      const items = tr.items.map(it => ({ ...it, min: it.kind === 'flag' ? Math.min(120, viewWidth()) : it.min }));
      const rows = pack(items, pps), height = rows * tr.rowH;
      lanes[n].style.height = `${height}px`;
      heads[n].style.height = `${height}px`;
      [...lanes[n].querySelectorAll('.tl-item')].forEach((el, k) => {
        el.style.top = `${items[k].row * tr.rowH + 1}px`;
        if (items[k].kind === 'flag') el.style.width = `${items[k].min}px`;
      });
    });
  };
  const renderTicks = () => {
    tickFrame = 0;
    const step = TICK_STEPS.find(s => s * pps >= 72) ?? TICK_STEPS.at(-1);
    const lead = Number(String(step).replace(/[0.]/g, '')[0]);
    const minor = step / (lead === 2 ? 4 : lead === 3 ? 3 : 5);
    const t0 = Math.max(0, scroll.scrollLeft / pps - step), t1 = Math.min(total, (scroll.scrollLeft + scroll.clientWidth) / pps + step);
    const label = (t) => step < 1 ? `${Math.floor(t / 60)}:${(t % 60).toFixed(1).padStart(4, '0')}` : `${Math.floor(t / 60)}:${String(Math.round(t % 60)).padStart(2, '0')}`;
    let html = '';
    const lastLabel = total * pps - 28;
    for (let k = Math.floor(t0 / minor); k * minor <= t1 + EPS; k++) {
      const t = k * minor, major = Math.abs(t / step - Math.round(t / step)) < 1e-6;
      html += `<span class="tl-tick${major ? '' : ' minor'}" style="left:${(t * pps).toFixed(1)}px">${major && t * pps <= lastLabel ? label(t) : ''}</span>`;
    }
    ticks.innerHTML = html;
  };
  const queueTicks = () => { if (!tickFrame) tickFrame = requestAnimationFrame(renderTicks); };
  const applyZoom = (p, anchorT = null, anchorX = 0) => {
    pps = clamp(p, fitPps, maxPps());
    content.style.setProperty('--pps', `${pps}px`);
    state.zoom = pps / fitPps;
    const range = Math.log(maxPps() / fitPps);
    zoomInput.value = String(range > 0 ? Math.round(Math.log(state.zoom) / range * 1000) : 0);
    if (anchorT != null) scroll.scrollLeft = Math.max(0, anchorT * pps - anchorX);
    layoutTracks();
    updateView();
    renderTicks();
  };
  // zoom keeps the playhead in place when it is visible, otherwise the middle of the view
  const anchor = () => {
    const x = now * pps - scroll.scrollLeft;
    return x >= 0 && x <= scroll.clientWidth ? [now, x] : [(scroll.scrollLeft + scroll.clientWidth / 2) / pps, scroll.clientWidth / 2];
  };
  // the content is the whole length plus 16px, so at "fit" nothing scrolls
  const fit = () => Math.max(0.01, (scroll.clientWidth - 16) / total);

  const setTime = (t, follow = false) => {
    now = clamp(t, 0, total);
    state.time = now;
    content.style.setProperty('--t', now.toFixed(3));
    ruler.setAttribute('aria-valuenow', now.toFixed(2));
    ruler.setAttribute('aria-valuetext', timecode(now, fps));
    if (nowEl) nowEl.textContent = timecode(now, fps);
    if (follow) {
      const x = now * pps;
      if (x < scroll.scrollLeft || x > scroll.scrollLeft + scroll.clientWidth - 16) scroll.scrollLeft = Math.max(0, x - scroll.clientWidth * 0.1);
    }
  };
  const markNow = () => {
    for (const [el, it] of itemOf) if (it.kind === 'telop' || it.kind === 'insert') el.classList.toggle('now', !it.off && now >= it.start && now < it.end);
  };
  const seek = (t, follow = true) => {
    t = clamp(t, 0, total);
    const v = hooks.video();
    if (v) v.currentTime = Number.isFinite(v.duration) ? Math.min(t, v.duration) : t;
    setTime(t, follow);
    markNow();
  };
  const togglePlay = () => { const v = hooks.video(); if (!v) return; if (v.paused) v.play().catch(() => {}); else v.pause(); };
  const prevEdit = () => [...model.editPoints].reverse().find(p => p < now - 0.01) ?? 0;
  const nextEdit = () => model.editPoints.find(p => p > now + 0.01) ?? total;

  const select = (key) => {
    state.selected = key;
    els.forEach(el => el.classList.toggle('selected', !!key && el.dataset.key === key));
    for (const list of laneItems.values()) {
      const cur = list.find(el => el.dataset.key === key) ?? list[0];
      list.forEach(el => { el.tabIndex = el === cur ? 0 : -1; });
    }
  };
  const reveal = (key) => {
    const it = flat.find(i => i.key === key);
    if (!it) return;
    const x0 = it.start * pps, x1 = it.end * pps;
    if (x0 < scroll.scrollLeft || x1 > scroll.scrollLeft + scroll.clientWidth) scroll.scrollLeft = Math.max(0, x0 - scroll.clientWidth * 0.2);
    const el = els.find(e => e.dataset.key === key);
    const r = el.getBoundingClientRect(), viewport = trackViewport.getBoundingClientRect();
    if (r.top < viewport.top) trackViewport.scrollTop += r.top - viewport.top;
    else if (r.bottom > viewport.bottom) trackViewport.scrollTop += r.bottom - viewport.bottom;
  };
  const activate = (it) => {
    if (it.kind === 'qa') { seek(it.start); if (it.target) hooks.onTarget(it.targetKind, it.target); return; }
    if (it.kind === 'flag' || it.kind === 'bgm') { seek(it.start); return; }
    // inside the telop, so the paused frame shows it
    seek(it.kind === 'telop' ? Math.min(it.end, it.start + 0.05) : it.start);
    select(it.key);
    hooks.onSelect(it.key);
  };
  const commit = (it, s, e) => {
    s = Math.round(clamp(s, 0, model.body) * 100) / 100;
    e = Math.round(clamp(e, 0, model.body) * 100) / 100;
    if (e - s < MIN_TELOP_SEC - EPS || (Math.abs(s - it.b0) < 0.005 && Math.abs(e - it.b1) < 0.005)) return false;
    hooks.onTelopTime(it.id, s, e);
    return true;
  };
  const showSnap = (t) => { snapLine.hidden = t == null; if (t != null) snapLine.style.left = `${(t * pps).toFixed(1)}px`; };
  const showTip = (s, e) => { tip.hidden = false; tip.style.left = `${(s * pps).toFixed(1)}px`; tip.textContent = `${timecode(s, fps)} – ${timecode(e, fps)} (${(e - s).toFixed(2)})`; };

  for (const [el, it] of itemOf) {
    el.addEventListener('click', () => { if (suppressClick) { suppressClick = false; return; } activate(it); });
    el.addEventListener('keydown', (e) => {
      if (e.key === ' ') { e.preventDefault(); togglePlay(); return; }
      const dir = e.key === 'ArrowLeft' ? -1 : e.key === 'ArrowRight' ? 1 : 0;
      if (it.editable && e.altKey && dir) {
        e.preventDefault();
        commit(it, e.shiftKey ? it.b0 : it.b0 + dir * 0.1, it.b1 + dir * 0.1);
        return;
      }
      const list = laneItems.get(el.parentElement), k = list.indexOf(el);
      let next = null;
      if (dir) next = list[k + dir];
      else if (e.key === 'Home') next = list[0];
      else if (e.key === 'End') next = list.at(-1);
      else if (e.key === 'ArrowUp' || e.key === 'ArrowDown') {
        const step = e.key === 'ArrowUp' ? -1 : 1;
        for (let j = lanes.indexOf(el.parentElement) + step; j >= 0 && j < lanes.length; j += step) {
          const cand = laneItems.get(lanes[j]);
          if (cand.length) { next = cand.reduce((b, c) => Math.abs(itemOf.get(c).start - it.start) < Math.abs(itemOf.get(b).start - it.start) ? c : b); break; }
        }
      }
      if (!next) return;
      e.preventDefault();
      next.focus();
      reveal(itemOf.get(next).key);
      activate(itemOf.get(next));
    });
    if (!it.editable) continue;
    el.addEventListener('pointerdown', (e) => {
      if (e.button !== 0) return;
      suppressClick = false;
      const r = el.getBoundingClientRect(), x = e.clientX - r.left, edge = Math.min(8, r.width / 3);
      const mode = x <= edge ? 'start' : x >= r.width - edge ? 'end' : 'move';
      const s0 = it.start, e0 = it.end, x0 = e.clientX, len = e0 - s0;
      const snaps = [...model.snapBase, now, ...model.telops.filter(o => o !== it).flatMap(o => [o.start, o.end])].sort((p, q) => p - q);
      let moved = false, s = s0, en = e0;
      el.setPointerCapture(e.pointerId);
      const move = (ev) => {
        if (!moved && Math.abs(ev.clientX - x0) < 3) return;
        moved = true;
        el.classList.add('dragging');
        const dt = (ev.clientX - x0) / pps, thr = 8 / pps, on = state.snap && !ev.altKey;
        const snapT = (t) => { const c = on ? nearest(snaps, t) : null; return c != null && Math.abs(c - t) <= thr ? c : null; };
        let mark = null;
        if (mode === 'move') {
          s = clamp(s0 + dt, 0, total - len);
          const a = snapT(s), b = snapT(s + len);
          if (a != null && (b == null || Math.abs(a - s) <= Math.abs(b - s - len))) { s = a; mark = a; } else if (b != null) { s = b - len; mark = b; }
          en = s + len;
        } else if (mode === 'start') {
          s = s0 + dt; mark = snapT(s); if (mark != null) s = mark;
          s = clamp(s, 0, e0 - MIN_TELOP_SEC);
        } else {
          en = e0 + dt; mark = snapT(en); if (mark != null) en = mark;
          en = clamp(en, s0 + MIN_TELOP_SEC, total);
        }
        el.style.left = px(s);
        el.style.width = `max(2px, ${px(en - s)})`;
        showSnap(mark);
        showTip(s, en);
      };
      const up = (ev) => {
        el.removeEventListener('pointermove', move);
        el.removeEventListener('pointerup', up);
        el.removeEventListener('pointercancel', up);
        el.classList.remove('dragging');
        showSnap(null);
        tip.hidden = true;
        if (!moved) return;
        suppressClick = true;
        const { toBody } = model.map;
        // whole-telop moves keep the length on the body timeline even when an insert lies in between
        const bs = toBody(s), be = mode === 'move' ? bs + (it.b1 - it.b0) : toBody(en);
        if (ev.type === 'pointercancel' || !commit(it, mode === 'end' ? it.b0 : bs, mode === 'start' ? it.b1 : be)) {
          el.style.left = px(it.start);
          el.style.width = `max(2px, ${px(it.end - it.start)})`;
        }
      };
      el.addEventListener('pointermove', move);
      el.addEventListener('pointerup', up);
      el.addEventListener('pointercancel', up);
    });
  }

  const tAt = (clientX) => (clientX - content.getBoundingClientRect().left) / pps;
  ruler.addEventListener('pointerdown', (e) => {
    if (e.button !== 0) return;
    ruler.setPointerCapture(e.pointerId);
    seek(tAt(e.clientX), false);
    const move = (ev) => seek(tAt(ev.clientX), false);
    ruler.addEventListener('pointermove', move);
    const end = () => { ruler.removeEventListener('pointermove', move); ruler.removeEventListener('pointerup', end); ruler.removeEventListener('pointercancel', end); };
    ruler.addEventListener('pointerup', end);
    ruler.addEventListener('pointercancel', end);
  });
  ruler.addEventListener('keydown', (e) => {
    let t = null;
    if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') t = now + (e.key === 'ArrowLeft' ? -1 : 1) * (e.shiftKey ? 1 : 1 / fps);
    else if (e.key === 'ArrowUp') t = prevEdit();
    else if (e.key === 'ArrowDown') t = nextEdit();
    else if (e.key === 'PageUp') t = now - 10;
    else if (e.key === 'PageDown') t = now + 10;
    else if (e.key === 'Home') t = 0;
    else if (e.key === 'End') t = total;
    else if (e.key === ' ') { e.preventDefault(); togglePlay(); return; }
    if (t == null) return;
    e.preventDefault();
    seek(t);
  });
  content.addEventListener('pointerdown', (e) => {
    if (e.button !== 0 || e.target.closest('.tl-item, .tl-ruler') || !e.target.closest('.tl-lane')) return;
    seek(tAt(e.clientX), false);
  });
  scroll.addEventListener('wheel', (e) => {
    if (!e.ctrlKey) {
      if (e.shiftKey && e.deltaY) { e.preventDefault(); scroll.scrollLeft += e.deltaY; }
      return;
    }
    e.preventDefault();
    const ax = e.clientX - scroll.getBoundingClientRect().left;
    applyZoom(pps * Math.exp(-e.deltaY * 0.002), (scroll.scrollLeft + ax) / pps, ax);
  }, { passive: false });
  scroll.addEventListener('scroll', () => { updateView(); queueTicks(); });
  trackViewport.addEventListener('scroll', () => { state.trackScrollTop = trackViewport.scrollTop; });
  zoomInput.addEventListener('input', () => applyZoom(fitPps * Math.exp(Math.log(maxPps() / fitPps) * Number(zoomInput.value) / 1000), ...anchor()));
  box.querySelector('#tlZoomIn').addEventListener('click', () => applyZoom(pps * 1.5, ...anchor()));
  box.querySelector('#tlZoomOut').addEventListener('click', () => applyZoom(pps / 1.5, ...anchor()));
  box.querySelector('#tlFit').addEventListener('click', () => applyZoom(fitPps, 0, 0));
  scaleInput.addEventListener('change', () => {
    if (scaleInput.value === 'custom') return;
    applyZoom(scaleInput.value === 'fit' ? fitPps : viewWidth() / Number(scaleInput.value), ...anchor());
  });
  box.addEventListener('keydown', (e) => {
    if (e.target.closest('input, select, textarea') || e.altKey || e.ctrlKey || e.metaKey) return;
    if (e.key === '+' || e.key === '=') { e.preventDefault(); applyZoom(pps * 1.5, ...anchor()); }
    else if (e.key === '-') { e.preventDefault(); applyZoom(pps / 1.5, ...anchor()); }
    else if (e.key === '\\') { e.preventDefault(); applyZoom(fitPps, 0, 0); }
  });
  const panTo = (start) => { scroll.scrollLeft = clamp(start, 0, Math.max(0, total - viewWidth() / pps)) * pps; updateView(); renderTicks(); };
  overview.addEventListener('pointerdown', (e) => {
    if (e.button !== 0) return;
    const rect = overview.getBoundingClientRect(), [s, en] = viewRange(), span = en - s;
    const thumbWidth = windowEl.getBoundingClientRect().width;
    const panScale = (total - span) / Math.max(1, overview.clientWidth - thumbWidth);
    const edge = e.target.closest('[data-edge]')?.dataset.edge;
    const inWindow = !!e.target.closest('.tl-window');
    const start = inWindow ? s : clamp((e.clientX - rect.left - thumbWidth / 2) * panScale, 0, total - span);
    const x0 = e.clientX;
    if (!inWindow) panTo(start);
    overview.setPointerCapture(e.pointerId);
    const move = (ev) => {
      const dt = (ev.clientX - x0) / rect.width * total;
      if (!edge) { panTo(start + (ev.clientX - x0) * panScale); return; }
      const minSpan = viewWidth() / maxPps();
      const a = edge === 'start' ? clamp(s + dt, 0, en - minSpan) : s;
      const b = edge === 'end' ? clamp(en + dt, s + minSpan, total) : en;
      applyZoom(viewWidth() / (b - a), a, 0);
    };
    const end = (ev) => {
      overview.removeEventListener('pointermove', move);
      overview.removeEventListener('pointerup', end);
      overview.removeEventListener('pointercancel', end);
      if (ev.type === 'pointercancel') { applyZoom(viewWidth() / span, s, 0); }
    };
    overview.addEventListener('pointermove', move);
    overview.addEventListener('pointerup', end);
    overview.addEventListener('pointercancel', end);
  });
  overview.addEventListener('keydown', (e) => {
    const [start, end] = viewRange(), span = end - start;
    if (e.key === 'Home') panTo(0);
    else if (e.key === 'End') panTo(total);
    else if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      const dir = e.key === 'ArrowLeft' ? -1 : 1, edge = e.target.dataset.edge;
      const delta = span * (e.shiftKey ? 0.5 : 0.1) * dir;
      if (edge === 'start') {
        const a = clamp(start + delta, 0, end - viewWidth() / maxPps());
        applyZoom(viewWidth() / (end - a), a, 0);
      } else if (edge === 'end') {
        const b = clamp(end + delta, start + viewWidth() / maxPps(), total);
        applyZoom(viewWidth() / (b - start), start, 0);
      } else panTo(start + delta);
    } else return;
    e.preventDefault();
  });
  const snapBtn = box.querySelector('#tlSnap');
  snapBtn.addEventListener('click', () => { state.snap = !state.snap; snapBtn.setAttribute('aria-pressed', String(state.snap)); });
  root.querySelector('#tlPrevEdit')?.addEventListener('click', () => seek(prevEdit()));
  root.querySelector('#tlNextEdit')?.addEventListener('click', () => seek(nextEdit()));
  playBtn?.addEventListener('click', togglePlay);

  const video = hooks.video();
  if (video) {
    let raf = 0;
    const loop = () => { if (!video.isConnected || video.paused) { raf = 0; return; } setTime(video.currentTime, true); raf = requestAnimationFrame(loop); };
    const playState = () => {
      if (!playBtn) return;
      const label = video.paused ? trUi('tl.play') : trUi('tl.pause');
      playBtn.innerHTML = video.paused ? ICON.play : ICON.pause;
      playBtn.setAttribute('aria-label', label);
      playBtn.title = label;
    };
    video.addEventListener('play', () => { playState(); if (!raf) raf = requestAnimationFrame(loop); });
    video.addEventListener('pause', playState);
    video.addEventListener('ended', playState);
    video.addEventListener('timeupdate', () => { if (video.paused) setTime(video.currentTime); markNow(); });
    video.addEventListener('seeked', () => { setTime(video.currentTime); markNow(); });
  }

  fitPps = fit();
  const initialScroll = state.scrollLeft ?? 0;
  applyZoom(state.zoom == null ? viewWidth() / Math.min(60, total) : fitPps * state.zoom);
  scroll.scrollLeft = initialScroll;
  trackViewport.scrollTop = state.trackScrollTop ?? 0;
  updateView();
  setTime(state.time ?? 0);
  markNow();
  select(state.selected ?? null);
  const ro = new ResizeObserver(() => {
    if (!scroll.isConnected) { ro.disconnect(); return; }
    const f = fit();
    if (Math.abs(f - fitPps) < 1e-6) return;
    const z = state.zoom || 1, [t, x] = anchor();
    fitPps = f;
    applyZoom(fitPps * z, t, x);
  });
  ro.observe(scroll);
  return {
    select: (key) => { select(key); if (key) reveal(key); },
    seek,
    setTime,
    get pps() { return pps; },
  };
}
