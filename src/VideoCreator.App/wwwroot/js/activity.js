// 「実行中のジョブ」: what the app is doing for every project (step-2 analyses, exports, previews, other analysis), in the header on
// every page. The work runs on the PC, not in this page: it goes on after the tab is closed, and a page opened later picks it up here
// (one SSE for everything). Analyses and exports can be paused, resumed and cancelled from here.
import { trUi, getLanguage } from './i18n.js';
import { serverText, errorMessage } from './server-i18n.js';
import { presetDisplays } from './server-resources.js';

const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
let last = { busy: 0, items: [] };
let source = null;
let announced = null;

const kindLabel = kind => ({
  job: trUi('act.k.job'), export: trUi('act.k.export'), 'export-queued': trUi('act.k.exportQueued'), preview: trUi('act.k.preview'),
  'qa-repair': trUi('act.k.qaRepair'), optimize: trUi('act.k.optimize'), 'pip-scenes': trUi('act.k.pipScenes'), deck: trUi('act.k.deck'),
  'scene-cards': trUi('act.k.sceneCards'), post: trUi('act.k.post'), bgm: trUi('act.k.bgm'), asset: trUi('act.k.asset'),
  'body-trim': trUi('act.k.bodyTrim'), 'projects-dir': trUi('act.k.projectsDir'), brandkit: trUi('act.k.brandkit'),
}[kind] ?? trUi('act.k.other'));
const stateLabel = state => ({ running: trUi('act.s.running'), queued: trUi('act.s.queued'), paused: trUi('act.s.paused') }[state] ?? '');
const actionLabel = act => ({ pause: trUi('act.pause'), resume: trUi('act.resume'), cancel: trUi('act.cancel') }[act] ?? act);
const controllable = i => i.target && (i.kind === 'job' || i.kind.startsWith('export'));
const targetHref = i => !i.target ? null : i.kind === 'job' ? `#/job/${encodeURIComponent(i.target)}/analysis`
  : i.kind.startsWith('export') ? `#/render/${encodeURIComponent(i.target)}` : null;

// the templates of a job as shown in the current language (the server sends the Japanese names)
function detailText(i) {
  if (i.kind === 'job' && i.presets?.length) {
    const names = i.presets.map(id => presetDisplays[id]?.[getLanguage()]?.[0]);
    if (names.every(Boolean)) return names.join(trUi('m329'));
  }
  return i.detail ?? '';
}
function sinceText(i) {
  if (!i.since) return '';
  const d = new Date(i.since);
  if (Number.isNaN(d.getTime())) return '';
  return trUi('act.since', [d.toLocaleTimeString(getLanguage(), { hour: '2-digit', minute: '2-digit' })]);
}

/** POSTs pause / resume / cancel for a generation job ("job") or an export ("export"). */
export async function jobAction(kind, target, act) {
  const path = kind === 'job' ? `/api/jobs/${encodeURIComponent(target)}/${act}` : `/api/renders/${encodeURIComponent(target)}/${act}`;
  const r = await fetch(path, { method: 'POST', headers: { 'X-VideoCreator': '1' } });
  if (r.ok) return;
  const data = await r.json().catch(() => null);
  const e = new Error(data?.error?.message ?? r.statusText);
  e.code = data?.error?.code;
  throw e;
}

/** Buttons for the actions the server offers now; cancel asks first (wireJobControls). */
export function jobControlsHtml(actions, name) {
  return (actions ?? []).map(act =>
    `<button type="button" class="act-btn act-${act}" data-act="${act}" aria-label="${esc(trUi('act.aria', [actionLabel(act), name]))}">${actionIcon(act)}<span>${actionLabel(act)}</span></button>`).join('');
}
const actionIcon = act => ({
  pause: '<svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false"><rect x="4" y="3" width="3" height="10" rx="1" fill="currentColor"/><rect x="9" y="3" width="3" height="10" rx="1" fill="currentColor"/></svg>',
  resume: '<svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false"><path d="M5 3.2v9.6a.6.6 0 0 0 .9.5l7.6-4.8a.6.6 0 0 0 0-1L5.9 2.7a.6.6 0 0 0-.9.5z" fill="currentColor"/></svg>',
  cancel: '<svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false"><path d="M4 4l8 8M12 4l-8 8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round"/></svg>',
}[act] ?? '');

/**
 * Handles the buttons of jobControlsHtml inside <paramref name="box"/>: pause and resume act at once; cancel first shows an inline
 * confirmation (what is lost) with focus on "keep it". onDone runs after the server accepted; errors go to onError.
 */
export function wireJobControls(box, { kind, target, confirmText, onDone, onError }) {
  box.addEventListener('click', async ev => {
    const btn = ev.target.closest?.('button[data-act]');
    if (!btn || !box.contains(btn) || btn.disabled || btn.getAttribute('aria-disabled') === 'true') return;
    const act = btn.dataset.act;
    if (act === 'cancel') {
      box.dataset.confirm = '1';
      box.querySelectorAll('button[data-act]').forEach(b => { b.hidden = true; });
      box.insertAdjacentHTML('beforeend', `<span class="act-confirm" role="group" aria-label="${esc(trUi('act.cancel'))}">
        <span class="act-confirm-text">${esc(typeof confirmText === 'function' ? confirmText() : confirmText)}</span>
        <button type="button" class="act-btn act-danger" data-confirm="yes">${trUi('act.confirmYes')}</button>
        <button type="button" class="act-btn" data-confirm="no">${trUi('act.confirmNo')}</button></span>`);
      box.querySelector('[data-confirm="no"]').focus();
      return;
    }
    await run(act, btn);
  });
  box.addEventListener('click', async ev => {
    const btn = ev.target.closest?.('button[data-confirm]');
    if (!btn || !box.contains(btn) || btn.getAttribute('aria-disabled') === 'true') return;
    const confirm = box.querySelector('.act-confirm');
    const yes = btn.dataset.confirm === 'yes';
    if (yes) await run('cancel', btn);
    confirm?.remove();
    delete box.dataset.confirm;
    box.querySelectorAll('button[data-act]').forEach(b => { b.hidden = false; });
    // the focused confirmation is gone: keep the keyboard in this row (it moves on to the header button when the row goes)
    if (box.isConnected && (!document.activeElement || document.activeElement === document.body)) box.querySelector('button[data-act="cancel"]')?.focus();
  });
  async function run(act, btn) {
    // aria-disabled, not disabled: a disabled button loses the keyboard focus
    const all = [...box.querySelectorAll('button')];
    all.forEach(b => { b.setAttribute('aria-disabled', 'true'); });
    btn.setAttribute('aria-busy', 'true');
    try {
      await jobAction(kind, typeof target === 'function' ? target() : target, act);
      onDone?.(act);
    } catch (e) { onError?.(e); }
    finally {
      btn.removeAttribute('aria-busy');
      all.forEach(b => { b.removeAttribute('aria-disabled'); });
    }
  }
}

const els = () => ({
  root: document.getElementById('activity'), btn: document.getElementById('activity-btn'), panel: document.getElementById('activity-panel'),
});

function itemHtml(i) {
  const href = targetHref(i);
  const kind = esc(kindLabel(i.kind));
  const title = href ? `<a class="act-kind" href="${esc(href)}">${kind}</a>` : `<span class="act-kind">${kind}</span>`;
  return `<li class="act-item" data-key="${esc(i.key)}">
    <div class="act-top">${title}<span class="act-state"></span><span class="act-pct"></span></div>
    <div class="act-sub caption"></div>
    <div class="act-bar" role="progressbar" aria-valuemin="0" aria-valuemax="100"><span></span></div>
    <div class="act-step caption"></div>
    ${controllable(i) ? '<div class="act-ctl"></div><div class="act-msg caption" role="status"></div>' : ''}
  </li>`;
}

// Updates one row in place, so focus, an open cancel confirmation and the bar's transition survive the twice-a-second snapshots.
function updateItem(li, i) {
  li.dataset.kind = i.kind;
  li.dataset.state = i.state ?? 'running';
  const pct = typeof i.progress === 'number' ? Math.round(i.progress * 100) : null;
  const set = (sel, text) => { const el = li.querySelector(sel); if (el && el.textContent !== text) el.textContent = text; };
  const kindEl = li.querySelector('.act-kind');
  if (kindEl.textContent !== kindLabel(i.kind)) kindEl.textContent = kindLabel(i.kind);
  const href = targetHref(i);
  if (href && kindEl.getAttribute('href') !== href) kindEl.setAttribute('href', href);
  set('.act-state', controllable(i) ? stateLabel(i.state) : '');
  set('.act-pct', pct === null ? '' : `${pct}%`);
  const sub = li.querySelector('.act-sub');
  const project = i.project_id ? `<a href="#/p/${encodeURIComponent(i.project_id)}">${esc(i.project_name ?? i.project_id)}</a>` : '';
  const subHtml = [project, esc(detailText(i)), esc(sinceText(i))].filter(Boolean).join('<span aria-hidden="true"> · </span>');
  if (sub.innerHTML !== subHtml) sub.innerHTML = subHtml;
  const bar = li.querySelector('.act-bar');
  bar.hidden = pct === null && i.state !== 'running';
  bar.classList.toggle('indeterminate', pct === null);
  bar.setAttribute('aria-label', `${kindLabel(i.kind)} ${i.project_name ?? ''}`.trim());
  if (pct === null) bar.removeAttribute('aria-valuenow'); else bar.setAttribute('aria-valuenow', String(pct));
  bar.firstElementChild.style.width = pct === null ? '' : `${pct}%`;
  set('.act-step', i.step ? serverText(i.step) : '');
  const ctl = li.querySelector('.act-ctl');
  if (!ctl) return;
  const sig = (i.actions ?? []).join(',');
  if (ctl.dataset.sig === sig) return;
  // the confirmation stays open while cancelling is still possible
  if (ctl.dataset.confirm === '1' && (i.actions ?? []).includes('cancel')) return;
  ctl.dataset.sig = sig;
  delete ctl.dataset.confirm;
  const hadFocus = ctl.contains(document.activeElement) ? document.activeElement.dataset.act : null;
  ctl.innerHTML = jobControlsHtml(i.actions, `${kindLabel(i.kind)} ${i.project_name ?? ''}`.trim());
  // pause ↔ resume swap: keep the keyboard on the button that replaced the one just used
  if (hadFocus) (ctl.querySelector(`[data-act="${hadFocus}"]`) ?? ctl.querySelector('[data-act="resume"], [data-act="pause"]') ?? ctl.querySelector('button'))?.focus();
  if (!ctl.dataset.wired) {
    ctl.dataset.wired = '1';
    const msg = li.querySelector('.act-msg');
    const current = () => last.items.find(x => x.key === li.dataset.key);
    wireJobControls(ctl, {
      kind: i.kind === 'job' ? 'job' : 'export',
      target: () => current()?.target ?? i.target,
      confirmText: () => current()?.kind === 'job' ? trUi('act.confirmJob') : trUi('act.confirmExport'),
      onDone: () => { msg.textContent = ''; },
      onError: e => { msg.textContent = errorMessage(e); },
    });
  }
}

function syncList(ul, items) {
  const keep = new Set(items.map(i => i.key));
  for (const li of [...ul.children]) if (!keep.has(li.dataset.key)) {
    // a row about to go away must not take the keyboard focus with it
    if (li.contains(document.activeElement)) els().btn?.focus();
    li.remove();
  }
  let prev = null;
  for (const i of items) {
    let li = [...ul.children].find(x => x.dataset.key === i.key);
    if (!li) {
      const t = document.createElement('template');
      t.innerHTML = itemHtml(i).trim();
      li = t.content.firstElementChild;
    }
    const want = prev ? prev.nextElementSibling : ul.firstElementChild;
    if (want !== li) ul.insertBefore(li, want);
    updateItem(li, i);
    prev = li;
  }
}

function render() {
  const { root, btn, panel } = els();
  if (!root || !btn || !panel) return;
  const items = last.items ?? [];
  const paused = items.filter(i => i.state === 'paused').length;
  const busy = last.busy ?? 0;
  root.dataset.state = busy ? 'busy' : paused ? 'paused' : 'idle';
  const count = btn.querySelector('.activity-count');
  count.textContent = busy ? String(busy) : paused ? String(paused) : '';
  count.hidden = !busy && !paused;
  const label = trUi('act.btnLabel', [busy, paused]);
  btn.setAttribute('aria-label', label);
  btn.title = label;
  const text = busy || paused ? label : trUi('act.idle');
  if (announced !== null && announced !== text) document.getElementById('activity-live').textContent = text;
  announced = text;
  const jobs = items.filter(controllable), other = items.filter(i => !controllable(i));
  syncList(panel.querySelector('.act-jobs'), jobs);
  syncList(panel.querySelector('.act-other'), other);
  panel.querySelector('.act-other-head').hidden = !other.length;
  panel.querySelector('.act-empty').hidden = items.length > 0;
  panel.querySelector('.act-pause-note').hidden = !jobs.length;
  const head = panel.querySelector('.act-summary');
  const headText = items.length ? trUi('act.btnLabel', [busy, paused]) : '';
  if (head.textContent !== headText) head.textContent = headText;
}

function setOpen(open, { focus = true } = {}) {
  const { btn, panel } = els();
  if (!btn || !panel) return;
  if (panel.hidden === !open) return;
  panel.hidden = !open;
  btn.setAttribute('aria-expanded', String(open));
  if (open) { render(); if (focus) panel.querySelector('a, button:not([hidden])')?.focus(); }
  else if (focus && panel.contains(document.activeElement)) btn.focus();
}

function wirePanel() {
  const { root, btn, panel } = els();
  if (!root || !btn || !panel || root.dataset.wired) return;
  root.dataset.wired = '1';
  btn.addEventListener('click', () => setOpen(panel.hidden, { focus: false }));
  root.addEventListener('keydown', e => {
    if (e.key === 'Escape' && !panel.hidden) {
      // Escape first closes an open cancel confirmation, then the panel
      const confirm = panel.querySelector('.act-confirm [data-confirm="no"]');
      if (confirm && confirm.closest('li')?.contains(document.activeElement)) { confirm.click(); e.stopPropagation(); return; }
      e.stopPropagation();
      setOpen(false);
      btn.focus();
    }
  });
  document.addEventListener('pointerdown', e => { if (!panel.hidden && !root.contains(e.target)) setOpen(false, { focus: false }); });
  // following a link in the panel goes to that page: close it
  panel.addEventListener('click', e => { if (e.target.closest?.('a[href^="#/"]')) setOpen(false, { focus: false }); });
  window.addEventListener('hashchange', () => setOpen(false, { focus: false }));
}

/** Redraws the labels in the current display language. */
export function refreshActivity() {
  const { panel } = els();
  // rows keep their language until rebuilt
  panel?.querySelectorAll('.act-jobs, .act-other').forEach(ul => { ul.innerHTML = ''; });
  announced = null;
  render();
}

/** Opens the activity stream; EventSource reconnects by itself while the app restarts. */
export function startActivity(onChange) {
  wirePanel();
  render();
  if (source || typeof EventSource === 'undefined') return;
  source = new EventSource('/api/activity/events');
  source.onmessage = e => {
    const previous = last;
    try { last = JSON.parse(e.data); } catch { return; }
    render();
    onChange?.(last.items ?? [], previous.items ?? []);
  };
}

// ---------------- settings: running in the background ----------------
export function backgroundSettingsHtml(bg) {
  const field = (label, control) => `<fluent-field label-position="after"><label slot="label">${label}</label>${control}</fluent-field>`;
  const a = bg?.autostart ?? { supported: false };
  return `<section id="bg-settings" aria-labelledby="bg-title">
    <h3 id="bg-title" style="margin:0 0 4px">${trUi('bg.title')}</h3>
    <p class="caption">${trUi('bg.note')}</p>
    ${a.supported
      ? `${field(trUi('bg.autostart'), `<fluent-switch slot="input" id="bgAutostart" ${a.enabled ? 'checked' : ''}></fluent-switch>`)}
         <p class="caption">${trUi('bg.autostartNote')}</p>`
      : `<p class="caption">${trUi('bg.unsupported')}</p>`}
    <div id="bgMsg" aria-live="polite">${a.blocked ? `<fluent-message-bar intent="warning" layout="multiline">${trUi('bg.blocked')}</fluent-message-bar>` : ''}</div>
    ${bg?.log_dir ? `<p class="caption">${trUi('bg.logDir')} <code>${esc(bg.log_dir)}</code></p>` : ''}
  </section>`;
}

export function wireBackgroundSettings(root, api, errorBar) {
  const sw = root.querySelector('#bgAutostart');
  sw?.addEventListener('change', async () => {
    const want = !!sw.checked;
    sw.disabled = true;
    try {
      const r = await api('/api/settings/background', { method: 'PUT', body: { autostart: want } });
      sw.checked = r.autostart.enabled;
      root.querySelector('#bgMsg').innerHTML = r.autostart.blocked ? `<fluent-message-bar intent="warning" layout="multiline">${trUi('bg.blocked')}</fluent-message-bar>` : '';
    } catch (e) {
      sw.checked = !want;
      root.querySelector('#bgMsg').innerHTML = errorBar(e);
    } finally { sw.disabled = false; }
  });
}
