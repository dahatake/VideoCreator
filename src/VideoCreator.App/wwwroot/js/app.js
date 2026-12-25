// VideoCreator UI — vanilla ES modules + Fluent 2 web components.
// Every dynamic string is escaped with esc() before reaching innerHTML (LLM/user text is untrusted).
import { trUi, getLanguage, setLanguage, formatDate, formatNumber, applyShell, VIDEO_LANGUAGES } from './i18n.js';
import { serverText, localizePreset, localizeQa, jobMessage, errorMessage, libraryTrackName, shownPatternNames } from './server-i18n.js';
import { parallelPreviewStep } from './server-resources.js';
import { layoutSvg, layoutPanel, assetChip, assetLetter } from './layout-preview.js';
import { initTips, helpSettingsHtml, wireHelpSettings, startTour, shouldAutoStartTour } from './help.js';
import { wireSpeakerIntroduction } from './speaker-introduction.js';
import { buildTimeline, insertMap, timelineHtml, transportHtml, wireTimeline } from './review-timeline.js';
import { startActivity, refreshActivity, backgroundSettingsHtml, wireBackgroundSettings, jobControlsHtml, wireJobControls } from './activity.js';
const $ = (s, el = document) => el.querySelector(s);
const $$ = (s, el = document) => [...el.querySelectorAll(s)];
const esc = (v) => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const fmt = (s) => `${Math.floor(s / 60)}:${String(Math.floor(s % 60)).padStart(2, '0')}`;
// same wording as Planning.BgmPlanner.SceneWord / TrackWord
const energyWord = (e) => e < 0.35 ? trUi('m001') : e < 0.6 ? trUi('m002') : trUi('m003');
const main = $('#main');
// Native file-input labels follow the browser language, not the selected interface language.
function filePicker(input) {
  return `<span class="file-picker"><span class="file-picker-button" aria-hidden="true">${trUi('m284')}</span><span class="file-picker-name" aria-hidden="true">${trUi('file.none')}</span>${input}</span>`;
}
main.addEventListener('change', event => {
  const input = event.target;
  if (input instanceof HTMLInputElement && input.type === 'file' && input.closest('.file-picker')) {
    $('.file-picker-name', input.closest('.file-picker')).textContent = [...input.files].map(file => file.name).join(', ') || trUi('file.none');
  }
});
function videoLanguageOptions(selected) {
  return VIDEO_LANGUAGES.map(value => `<option value="${value}" ${value === selected ? 'selected' : ''}>${trUi(`video.${value}`)}</option>`).join('');
}

// 1 edit settings → 2 AI analysis → 3 review & edit (candidate list, approval, export) → 4 deliverables (results only, never starts an export)
const stepLabels = () => [trUi('step.settings'), trUi('m006'), trUi('m008'), trUi('step.deliverables')];
// Start percentages of the main stages reported by PipelineRunner.GenerateCoreAsync.
const jobStages = () => [
  ['ingesting', trUi('m010'), 0], ['transcribing', trUi('m011'), 15], ['analyzing', trUi('m012'), 35],
  ['selecting', trUi('m013'), 45], ['planning', trUi('m014'), 60], ['previewing', trUi('m015'), 65],
];
const errorHints = () => ({ // UX-04: plain-language explanation + what to do next
  'E-RIGHTS-REQUIRED': trUi('m016'),
  'E-ING-UNSUPPORTED': trUi('m017'),
  'E-ASR-PROVIDER': trUi('m018'),
  'E-SOL-INFEASIBLE': trUi('m019'),
  'E-QA-HARDFAIL': trUi('m020'),
  'E-PRESET-UNAVAILABLE': trUi('m021'),
  'E-RND-FFMPEG': trUi('m022'),
  'E-PROJECT-BUSY': trUi('m023'),
  'E-FILE-IN-USE': trUi('m024'),
});

async function api(path, opts = {}) {
  const init = { method: opts.method ?? 'GET', headers: { 'X-VideoCreator': '1' }, signal: opts.signal };
  if (opts.body !== undefined) { init.headers['Content-Type'] = 'application/json'; init.body = JSON.stringify(opts.body); }
  const r = await fetch(path, init);
  const text = await r.text();
  const data = text ? JSON.parse(text) : null;
  // opts.accept: error statuses whose body is a result to show (e.g. a failed connection test), not an error to throw
  if (!r.ok && !(opts.accept ?? []).includes(r.status)) { const e = new Error(data?.error?.message ?? r.statusText); e.code = data?.error?.code; e.detail = data?.error?.detail; e.status = r.status; throw e; }
  return data;
}

function errorBar(e) {
  const hint = errorHints()[e.code] ?? '';
  return `<fluent-message-bar intent="error" layout="multiline"><b>${esc(errorMessage(e))}</b>${hint ? `<br>${esc(hint)}` : ''}${e.code ? `<span class="caption"> (${esc(e.code)})</span>` : ''}</fluent-message-bar>`;
}
function info(msg, intent = 'info') { return `<fluent-message-bar intent="${intent}" layout="multiline">${esc(msg)}</fluent-message-bar>`; }
// where a pattern (job) can be opened at each step; the patterns API gives candidates/approved/exported counts and review_plan_id
const STEP_CTX = Symbol('stepCtx');
const withStepCtx = (links, project, job) => Object.assign(links, { [STEP_CTX]: { project, job } });
async function fetchPatterns(projectId) {
  const items = await api(`/api/projects/${encodeURIComponent(projectId)}/patterns`);
  if (!Array.isArray(items)) throw new Error('Expected a list of project patterns');
  return items;
}
const analysisHref = (jobId) => `#/job/${encodeURIComponent(jobId)}/analysis`;
const jobReady = (j) => j.status === 'ready' || j.status === 'done';
const jobStopped = (j) => j.status === 'failed' || j.status === 'cancelled';
const canOpenReview = (j) => jobReady(j) || !!j.first_preview_id;
const reviewAvailable = (x) => x.review_available !== false;
const analysisPending = (j) => RUNNING.includes(j.status) || j.status === 'paused' || j.status === 'rendering';
const hasCandidates = (x) => (x.reviewable_candidates ?? (canOpenReview(x.job) ? x.candidates : 0)) > 0;
const patternReach = (x) => hasCandidates(x) ? (x.exported > 0 ? 3 : 2) : (analysisPending(x.job) || jobReady(x.job) ? 1 : 0);
const patternStepHref = (x, i) => {
  if (i === 1) return patternReach(x) > 0 ? analysisHref(x.job.id) : null;
  if (!hasCandidates(x)) return null;
  return `#/job/${encodeURIComponent(x.job.id)}${i === 3 ? '/exports' : ''}`;
};
let stepsSeq = 0;
let stepPatterns = null;
async function widenSteps(current, done, links, ctx, seq, initialPatterns) {
  let items;
  try { items = await (initialPatterns ?? fetchPatterns(ctx.project)); }
  catch (error) { console.warn('Could not load workflow navigation patterns:', error); return; }
  if (seq !== stepsSeq) return;
  const furthest = Math.max(done, ...items.map(patternReach));
  const wide = { ...links };
  for (let i = 1; i <= 3; i++) {
    if (i === current || wide[i]) continue;
    const available = items.filter(x => patternStepHref(x, i));
    const priority = x => i === 1 ? Number(analysisPending(x.job)) : Number(!!x.busy);
    const best = available.find(x => x.job.id === ctx.job)
      ?? available.sort((a, b) => priority(b) - priority(a) || patternReach(b) - patternReach(a)
        || String(b.job.created_at).localeCompare(String(a.job.created_at)))[0];
    if (best) wide[i] = patternStepHref(best, i);
  }
  renderSteps(current, furthest, wide);
  const bar = $('#patternBar');
  if (current < 1 || !items.length) { bar?.remove(); return; }
  const names = (x) => x.preset_names.join(trUi('m329'));
  const stateLabel = (x) => ({ ready: trUi('m378'), done: trUi('m378'), failed: trUi('m379'), cancelled: trUi('m380'),
    queued: trUi('act.s.queued'), paused: trUi('act.s.paused') }[x.job.status] ?? trUi('m389'));
  const entries = items.map(x => {
    const href = patternStepHref(x, current), label = `${esc(names(x))} · ${esc(formatDate(x.job.created_at))} · ${stateLabel(x)}`;
    return x.job.id === ctx.job ? `<span class="pat cur" aria-current="true">${label}</span>`
      : href ? `<a class="pat" href="${esc(href)}">${label}</a>`
        : `<span class="pat off" title="${esc(trUi('patternBar.notYet', [names(x)]))}">${label}</span>`;
  }).join('');
  const html = `<span class="caption">${trUi('patternBar.title')}</span>${entries}`;
  if (bar) { if (bar.innerHTML !== html) bar.innerHTML = html; }
  else $('#steps').insertAdjacentHTML('afterend', `<nav class="pattern-bar" id="patternBar" aria-label="${trUi('patternBar.label')}">${html}</nav>`);
}
function setSteps(current, done = current, links = {}, initialPatterns) {
  ++stepsSeq;
  $('#patternBar')?.remove();
  renderSteps(current, done, links);
  const ctx = links[STEP_CTX];
  stepPatterns = ctx ? { project: ctx.project, refresh: (items) => widenSteps(current, done, links, ctx, ++stepsSeq, items) } : null;
  stepPatterns?.refresh(initialPatterns);
}
function refreshStepsOnActivity(items, previous) {
  const shown = stepPatterns;
  if (!shown) return;
  // Progress ticks don't change reachability; a job entering, moving in, or leaving the queue can.
  const keys = all => all.filter(i => i.project_id === shown.project && (i.kind === 'job' || i.kind.startsWith('export')))
    .map(i => `${i.key}:${i.state}`).sort().join(',');
  if (keys(items) !== keys(previous)) shown.refresh();
}
function renderSteps(current, done, links) {
  const html = current < 0 ? '' : stepLabels().map((s, i) => {
    const cls = `step ${i === current ? 'current' : i < done ? 'done' : ''}`;
    const inner = `<span class="n">${i < done && i !== current ? '✓' : i + 1}</span>${s}`;
    return links[i] && i !== current
      ? `<a class="${cls}" href="${esc(links[i])}" aria-label="${i < current ? trUi('m025', [esc(s)]) : trUi('step.open', [esc(s)])}">${inner}</a>`
      : `<span class="${cls}"${i === current ? ' aria-current="step"' : ''}>${inner}</span>`;
  }).join('');
  const steps = $('#steps');
  if (steps.innerHTML !== html) steps.innerHTML = html;
}
function phone(src, id = '') {
  return `<div class="phone" ${id ? `id="${id}"` : ''}><video src="${esc(src)}" controls playsinline preload="metadata"></video><div class="safezone" aria-hidden="true"><i class="t"></i><i class="b"></i><i class="l"></i><i class="r"></i></div></div>`;
}
// the frame follows the rendered file, so 16:9 exports (landscape input) show without letterbox bars
document.addEventListener('loadedmetadata', (e) => {
  const v = e.target, frame = v instanceof HTMLVideoElement ? v.parentElement : null;
  if (frame?.classList.contains('phone') && v.videoWidth && v.videoHeight) frame.classList.toggle('land', v.videoWidth > v.videoHeight);
}, true);
function field(label, control) { return `<fluent-field label-position="after"><label slot="label">${label}</label>${control}</fluent-field>`; }
// WAI-ARIA radio group on custom role=radio elements: one tab stop (the checked radio), arrows move and select, disabled radios are skipped.
// Returns a function that re-syncs the tab stop after a selection made elsewhere.
function radioGroup(radios, pick) {
  const enabled = () => radios.filter(r => r.getAttribute('aria-disabled') !== 'true');
  const sync = () => { const en = enabled(); const cur = en.find(r => r.getAttribute('aria-checked') === 'true') ?? en[0]; radios.forEach(r => { r.tabIndex = r === cur ? 0 : -1; }); };
  // pick(radio, browsing): browsing = reached with an arrow key, so the user may still be moving on
  const select = (r, browsing = false) => { if (r.getAttribute('aria-disabled') === 'true') return; pick(r, browsing); sync(); };
  radios.forEach(r => {
    r.addEventListener('click', () => select(r));
    r.addEventListener('keydown', (e) => {
      if (e.key === ' ' || e.key === 'Enter') { e.preventDefault(); select(r); return; }
      const d = { ArrowDown: 1, ArrowRight: 1, ArrowUp: -1, ArrowLeft: -1 }[e.key];
      if (!d) return;
      e.preventDefault();
      const en = enabled(); if (!en.length) return;
      const next = en[(en.indexOf(r) + d + en.length) % en.length];
      select(next, true); next.focus();
    });
  });
  sync();
  return sync;
}
// Role buttons on multi-video asset cards: each icon acts out its role (app.css .role-*), moving only on hover, focus or right after a pick.
const ROLE_CAM = '<rect x="2" y="10" width="19" height="14" rx="3"/><path d="M21 15l7-4v12l-7-4z"/>';
const ROLE_ICON = {
  main: '<rect x="2" y="10" width="17" height="14" rx="3"/><circle cx="10.5" cy="17" r="3"/><path class="role-wave" d="M23 13.5a5 5 0 0 1 0 7"/><path class="role-wave" style="--d:150ms" d="M26.5 10.5a9.5 9.5 0 0 1 0 13"/>',
  cam_a: `${ROLE_CAM}<circle class="role-rec" cx="6.5" cy="14.5" r="1.8"/><text x="13" y="22" text-anchor="middle">A</text>`,
  cam_b: `${ROLE_CAM}<circle class="role-rec" cx="6.5" cy="14.5" r="1.8"/><text x="13" y="22" text-anchor="middle">B</text>`,
  wide: '<g class="role-who"><circle cx="16" cy="13.5" r="3"/><path d="M10.5 22.5a5.5 5.5 0 0 1 11 0"/></g>' +
    [['M3 9V4h5', -1, -1], ['M24 4h5v5', 1, -1], ['M3 23v5h5', -1, 1], ['M24 28h5v-5', 1, 1]].map(([d, x, y]) => `<path class="role-corner" style="--dx:${x * 2}px;--dy:${y * 2}px" d="${d}"/>`).join(''),
  audio_master: [[4, 12], [10, 6], [16, 16], [22, 9], [28, 13]].map(([x, h], i) => `<path class="role-bar" style="--d:${i * 110}ms" d="M${x} ${16 - h / 2}v${h}"/>`).join(''),
  screen: '<rect x="2" y="4" width="28" height="18" rx="2"/><path d="M11 28h10M16 22v6"/>' +
    [[8, 14], [8, 10], [8, 12]].map(([x, w], i) => `<path class="role-line" style="--d:${i * 180}ms" d="M${x} ${9 + i * 4}h${w}"/>`).join(''),
};
let rolePicked = null, roleFocus = null;
const roleIcon = (k) => `<svg class="role-ico role-ico-${k}" viewBox="0 0 32 32" aria-hidden="true" focusable="false">${ROLE_ICON[k]}</svg>`;
function safeToggle() { return field(trUi('m026'), '<fluent-switch slot="input" class="safe-toggle"></fluent-switch>'); }
function wireSafeToggle(root = main) {
  $$('.safe-toggle', root).forEach(sw => sw.addEventListener('change', () => root.classList.toggle('show-safe', sw.checked)));
}
function qaList(qa) {
  qa = qa.map(localizeQa);
  return qa.map(q => `<div class="qa-row"><b>${esc(q.check_id)}</b><span class="${q.status === 'pass' ? 'pass' : q.status === 'fail' ? 'fail' : q.status === 'not_run' ? 'muted' : 'warnc'}">${q.status === 'pass' ? trUi('m027') : q.status === 'fail' ? trUi('m028') : q.status === 'not_run' ? trUi('m029') : trUi('m030')}</span><span>${esc(q.message)}: ${esc(q.measured)} <span class="muted">${trUi('m032', [esc(q.threshold), q.stage ? trUi('m031', [esc(q.stage)]) : ''])}</span></span></div>`).join('');
}
function qaBadges(qa) {
  if (!qa?.length) return '';
  const hard = qa.filter(q => q.check_id.startsWith('H-'));
  const fails = hard.filter(q => q.status === 'fail').length, warns = qa.filter(q => q.status === 'warn').length;
  const pending = hard.filter(q => q.status === 'not_run').length;
  return `<fluent-badge appearance="tint" color="${fails ? 'danger' : pending ? 'warning' : 'success'}">QA ${fails ? trUi('m033', [fails]) : trUi('m034', [hard.filter(q => q.status === 'pass').length, hard.length])}</fluent-badge>${pending ? `<fluent-badge appearance="tint" color="warning">${trUi('m035', [pending])}</fluent-badge>` : ''}${warns ? `<fluent-badge appearance="tint" color="warning">${trUi('m036', [warns])}</fluent-badge>` : ''}`;
}

// ---------------- settings / provider ----------------
// MAI-Transcribe-2.5 runs through Azure Speech; "standard" (or unknown) is the Azure AI Speech standard model
const asrLabel = (model) => model && model !== 'standard' ? model : 'Azure AI Speech';
let speechPref = { model: 'standard', mai_regions: [] };
async function refreshProvider() {
  try {
    const h = await api('/api/health');
    const names = { 'azure-openai': `Microsoft Foundry（${h.llm_model ?? ''}）`, copilot: trUi('m037'), none: trUi('m038') };
    const sel = h.llm_provider !== 'none' && !h.llm_model ? trUi('m039') : names[h.llm_provider] ?? h.llm_provider;
    $('#provider').textContent = trUi('m042', [h.local_only ? trUi('m040') : '', h.asr === 'none' ? trUi('m041') : asrLabel(h.asr_model), sel]);
    return h;
  } catch { $('#provider').textContent = ''; }
}
function llmChoice(value, title, lines, unavailable) {
  return `<fluent-field label-position="after" class="llm-choice">
    <label slot="label"><b>${esc(title)}</b>${lines.map(l => `<span class="caption">${esc(l)}</span>`).join('')}${unavailable ? `<span class="caption warnc">${trUi('m043', [esc(unavailable)])}</span>` : ''}</label>
    <fluent-radio slot="input" value="${value}" ${unavailable ? 'disabled' : ''}></fluent-radio>
  </fluent-field>`;
}
function transmissionNotice(s) {
  const t = s.transmission;
  if (!t) return info(trUi('m044'), 'warning');
  return info(`${t.llm_disabled ? trUi('m045') : trUi('m047', [t.llm_destination ?? trUi('m046')])}
    ${t.asr_endpoint ? trUi('m048', [t.asr_endpoint, serverText(t.authentication)]) : trUi('m049')}`);
}
// Same disclosure as transmissionNotice, condensed to a caption so it stays visible above the generate button.
function transmissionCompact(s) {
  const t = s.transmission;
  if (!t) return transmissionNotice(s);
  const same = !t.llm_disabled && t.asr_endpoint && t.llm_destination && t.llm_destination.replace(/\/+$/, '') === t.asr_endpoint.replace(/\/+$/, '');
  const off = trUi('m050', [esc(serverText(t.authentication))]);
  if (same) return `<p class="caption send-to"><b>${trUi('m051')}</b> ${trUi('m052', [esc(t.asr_endpoint), off])}</p>`;
  const llm = t.llm_disabled ? trUi('m053') : trUi('m054', [esc(t.llm_destination ?? trUi('m046'))]);
  const asr = t.asr_endpoint ? trUi('m055', [esc(t.asr_endpoint), off]) : trUi('m056');
  return `<p class="caption send-to"><b>${trUi('m051')}</b> ${llm}／${asr}</p>`;
}
// ---------------- settings: drafts (unapplied input survives closing the dialog and restarts; never used to connect; keys and tokens are never part of it) ----------------
const pendingDrafts = {}, draftsOnServer = new Set();
const draftUrl = (section) => `/api/settings/drafts/${section}`;
const sameAsSaved = (body, saved) => Object.keys(body).every(k => String(body[k] ?? '').trim() === String(saved[k] ?? '').trim());
function sendDraft(section, body, keepalive = false) {
  if (!body && !draftsOnServer.has(section)) return Promise.resolve();
  if (body) draftsOnServer.add(section); else draftsOnServer.delete(section);
  if (keepalive) {
    fetch(draftUrl(section), { method: body ? 'PUT' : 'DELETE', keepalive: true, headers: { 'X-VideoCreator': '1', 'Content-Type': 'application/json' }, body: body ? JSON.stringify(body) : undefined }).catch(() => { });
    return Promise.resolve();
  }
  return api(draftUrl(section), body ? { method: 'PUT', body } : { method: 'DELETE' }).catch(() => { });
}
// Input equal to what is saved removes the draft, so the "restored" notice appears only for real unapplied changes.
function queueDraft(section, body, saved, onState) {
  clearTimeout(pendingDrafts[section]?.timer);
  const d = pendingDrafts[section] = { body: sameAsSaved(body, saved) ? null : body };
  onState(d.body !== null);
  d.timer = setTimeout(() => { if (pendingDrafts[section] === d) delete pendingDrafts[section]; sendDraft(section, d.body); }, 500);
}
async function flushDraft(section) {
  const d = pendingDrafts[section]; if (!d) return;
  clearTimeout(d.timer); delete pendingDrafts[section];
  await sendDraft(section, d.body);
}
const flushDrafts = () => Promise.all(Object.keys(pendingDrafts).map(flushDraft));
addEventListener('pagehide', () => Object.keys(pendingDrafts).forEach(k => { const d = pendingDrafts[k]; clearTimeout(d.timer); delete pendingDrafts[k]; sendDraft(k, d.body, true); }));
function draftNote(section, restoredAt) {
  const pdir = section === 'projects_dir';
  const text = restoredAt ? (pdir ? trUi('draft.pdirRestored', [aiStamp(restoredAt)]) : trUi('draft.restored', [aiStamp(restoredAt)])) : (pdir ? trUi('draft.pdirKept') : trUi('draft.kept'));
  return `<fluent-message-bar intent="info" layout="multiline">${esc(text)}<fluent-button slot="actions" type="button" size="small" data-draft-discard="${section}">${trUi('draft.discard')}</fluent-button></fluent-message-bar>`;
}
const draftState = (el, section) => (on) => { if (!$(el)) return; if (!on) $(el).innerHTML = ''; else if (!$(el).firstElementChild) $(el).innerHTML = draftNote(section, null); };
$('#settings-body').addEventListener('click', async (e) => {
  const b = e.target.closest?.('[data-draft-discard]'); if (!b) return;
  const section = b.dataset.draftDiscard;
  clearTimeout(pendingDrafts[section]?.timer); delete pendingDrafts[section];
  b.disabled = true;
  try { await api(draftUrl(section), { method: 'DELETE' }); await openSettings(); }
  catch (err) { b.disabled = false; b.closest('fluent-message-bar')?.insertAdjacentHTML('afterend', errorBar(err)); }
});
async function openSettings(flash = null) {
  await flushDrafts();
  const [s, h, pd, dr, bg] = await Promise.all([api('/api/settings'), api('/api/health'), api('/api/settings/projects-dir'), api('/api/settings/drafts'), api('/api/settings/background').catch(() => null)]);
  draftsOnServer.clear(); Object.keys(dr).forEach(k => draftsOnServer.add(k));
  const local = s.local_only ? trUi('m057') : '';
  const choices = [
    ['azure-openai', `Microsoft Foundry（${s.azure_deployment}）`, [
      trUi('m058'),
      trUi('m059'),
      trUi('m060'),
    ], local || (s.azure_configured ? '' : trUi('m061'))],
    ['copilot', `GitHub Copilot（${s.copilot_model ?? trUi('m062')}）`, [
      trUi('m063'),
      trUi('m064'),
      trUi('m065'),
    ], local || (s.copilot_cli ? '' : trUi('m066'))],
    ['none', trUi('m067'), [
      trUi('m068'),
      trUi('m069'),
    ], ''],
  ];
  const cur = choices.find(c => c[0] === s.llm_provider);
  $('#settings-body').innerHTML = `
    <p id="llm-label">${trUi('m072', [s.asr_configured ? `（${asrLabel(s.asr_model)}）` : ''])}</p>
    ${transmissionNotice(s)}
    ${!s.local_only && cur?.[3] ? info(trUi('m070', [cur[1]]), 'warning') : ''}
    <fluent-radio-group id="llm" orientation="vertical" aria-labelledby="llm-label" value="${esc(s.llm_provider)}">
      ${choices.map(([v, t, l, u]) => llmChoice(v, t, l, u)).join('')}
    </fluent-radio-group>
    <p class="caption">${trUi('m073')}</p>
    <fluent-divider style="margin:16px 0"></fluent-divider>
    ${aiConnectionsSection(s, flash, dr)}
    <fluent-divider style="margin:16px 0"></fluent-divider>
    ${projectsDirSection(pd, dr.projects_dir)}
    <fluent-divider style="margin:16px 0"></fluent-divider>
    ${s.export_file_name ? exportFileNameSection(s.export_file_name) : ''}
    ${backgroundSettingsHtml(bg)}
    <fluent-divider style="margin:16px 0"></fluent-divider>
    ${helpSettingsHtml()}
    <fluent-divider style="margin:16px 0"></fluent-divider>
    <dl class="facts"><dt>${trUi('m074')}</dt><dd id="app-version">${esc(h.version)}</dd><dt>${trUi('m075')}</dt><dd>${esc(h.informational_version)}</dd><dt>FFmpeg</dt><dd>${esc(h.ffmpeg)}</dd><dt>${trUi('m076')}</dt><dd>${esc(h.missing_filters.join(', ') || trUi('m041'))}</dd><dt>Copilot CLI</dt><dd>${esc(s.copilot_cli ?? trUi('m071'))}</dd><dt>${trUi('m077')}</dt><dd>${h.presets}</dd></dl>`;
  wireProjectsDir(pd);
  wireExportFileName(s.export_file_name);
  wireBackgroundSettings($('#settings-body'), api, errorBar);
  wireHelpSettings($('#settings-body'), () => startTour({ prepare: tourPrepare }));
  wireAiConnections(s, flash, dr);
  $('#llm')?.addEventListener('change', async () => {
    const radios = $$('#llm fluent-radio');
    const value = radios.find(r => r.checked)?.value;
    if (!value || value === s.llm_provider) return;
    try { await api('/api/settings', { method: 'PUT', body: { llm_provider: value } }); s.llm_provider = value; $('#settings-body fluent-message-bar[intent=warning]')?.remove(); await refreshProvider(); const current = await api('/api/settings'); if ($('#transmission')) $('#transmission').innerHTML = transmissionCompact(current); }
    catch (e) { radios.forEach(r => { r.checked = r.value === s.llm_provider; }); $('#settings-body').insertAdjacentHTML('afterbegin', errorBar(e)); }
  });
  $('#settings-dialog').show();
}
$('#settings-btn').addEventListener('click', () => openSettings().catch(e => {
  $('#settings-body').innerHTML = errorBar(e);
  $('#settings-dialog').show();
}));
$('#settings-close').addEventListener('click', () => { flushDrafts(); $('#settings-dialog').hide(); });

function exportFileNameSection(setting) {
  return `<form id="exportFileName">
    <h3 id="exportFileNameLabel" style="margin:0 0 4px">${trUi('exportName.label')}</h3>
    <p class="caption" id="exportFileNameHelp">${trUi('exportName.help')}</p>
    <input type="text" class="native" name="template" aria-labelledby="exportFileNameLabel" aria-describedby="exportFileNameHelp"
      style="width:100%" maxlength="${setting.max_length}" value="${esc(setting.template)}">
    <p class="caption">${trUi('exportName.example')} <code class="export-name-example" style="overflow-wrap:anywhere">${esc(setting.example)}</code></p>
    <div class="row"><button class="native" type="submit">${trUi('exportName.save')}</button>
      <button class="native" type="button">${trUi('exportName.reset')}</button></div>
    <div class="export-name-status" aria-live="polite"></div>
  </form><fluent-divider style="margin:16px 0"></fluent-divider>`;
}

function wireExportFileName(setting) {
  const form = $('#exportFileName');
  if (!form) return;
  const input = form.elements.namedItem('template');
  const status = form.querySelector('.export-name-status');
  const save = form.querySelector('[type=submit]');
  const reset = form.querySelector('[type=button]');
  const sync = () => { status.replaceChildren(); save.disabled = input.value === setting.template; };
  sync();
  input.addEventListener('input', sync);
  reset.addEventListener('click', () => { input.value = setting.default_template; sync(); input.focus(); });
  form.addEventListener('submit', async e => {
    e.preventDefault();
    if (save.disabled) return;
    save.disabled = reset.disabled = input.disabled = true;
    try {
      setting = await api('/api/settings/export-file-name', { method: 'PUT', body: { template: input.value } });
      input.value = setting.template;
      form.querySelector('.export-name-example').textContent = setting.example;
      status.innerHTML = info(trUi('exportName.saved'), 'success');
    } catch (err) { status.innerHTML = errorBar(err); }
    finally { reset.disabled = input.disabled = false; save.disabled = input.value === setting.template; }
  });
}

// ---------------- settings: projects folder ----------------
const bytes = (b) => b >= 2 ** 30 ? `${(b / 2 ** 30).toFixed(1)} GB` : b >= 2 ** 20 ? `${(b / 2 ** 20).toFixed(1)} MB` : `${Math.max(1, Math.round(b / 1024))} KB`;
function projectsDirSection(pd, draft) {
  const source = { default: trUi('m078'), config: trUi('m079'), app: trUi('m080') }[pd.source] ?? '';
  return `<h3 id="pdirLabel" style="margin:0 0 4px">${trUi('m083')}</h3>
    <p class="caption">${trUi('m084')} <b id="pdirNow">${esc(pd.path)}</b>${trUi('m085', [esc(source), pd.projects])}<br>${trUi('m086')}</p>
    <div id="pdirDraft" aria-live="polite">${draft ? draftNote('projects_dir', draft.updated_at) : ''}</div>
    <p class="caption">${trUi('pdir.carryHelp')}</p>
    <div><fluent-button id="pdirRestore" type="button">${trUi('pdir.restoreBtn')}</fluent-button></div>
    <div id="pdirRestoreMsg" aria-live="polite"></div>
    <div class="row" style="align-items:center"><fluent-text-input id="pdirPath" style="flex:1" placeholder="D:\\Videos\\VideoCreator" aria-label="${trUi('m087')}" value="${esc(draft?.path ?? '')}"></fluent-text-input><fluent-button id="pdirBrowse" type="button">${trUi('m088')}</fluent-button></div>
    <p class="caption" id="pdirMoveLabel">${trUi('m089')}</p>
    <fluent-radio-group id="pdirMove" orientation="vertical" aria-labelledby="pdirMoveLabel" ${draft?.move ? `value="${esc(draft.move)}"` : ''}>
      ${field(trUi('m081'), '<fluent-radio slot="input" value="move"></fluent-radio>')}
      ${field(trUi('m082'), '<fluent-radio slot="input" value="keep"></fluent-radio>')}
    </fluent-radio-group>
    <div><fluent-button id="pdirCheck" type="button">${trUi('m090')}</fluent-button></div>
    <div id="pdirPlan"></div>
    <div class="progress-row" id="pdirRow" hidden><span class="caption" id="pdirStep"></span><fluent-progress-bar id="pdirBar" max="100" aria-label="${trUi('m091')}"></fluent-progress-bar><span class="caption pct" id="pdirPct"></span></div>
    <div id="pdirMsg" aria-live="polite"></div>`;
}
function wireProjectsDir(pd) {
  const choice = () => $$('#pdirMove fluent-radio').find(r => r.checked)?.value ?? $('#pdirMove').getAttribute('value') ?? undefined;
  const draft = () => queueDraft('projects_dir', { path: $('#pdirPath').value ?? '', move: choice() ?? '' }, { path: '', move: '' }, draftState('#pdirDraft', 'projects_dir'));
  const reset = () => { $('#pdirPlan').innerHTML = ''; draft(); };
  $('#pdirPath').addEventListener('input', reset);
  $('#pdirMove').addEventListener('change', reset);
  const showScan = (r, notice = '') => {
    const out = $('#pdirRestoreMsg'), btn = $('#pdirRestore');
    const failed = r.failed.length ? `<fluent-message-bar intent="warning" layout="multiline"><b>${trUi('pdir.restoreFailed')}</b><ul class="notes">${r.failed.map(f => `<li>${esc(f.folder)}: ${esc(serverText(f.reason))}</li>`).join('')}</ul></fluent-message-bar>` : '';
    const cards = r.projects.map(p => {
      const state = p.already_present ? trUi('pdir.localPresent', [esc(p.local_name || p.name)]) : trUi('pdir.notOnDevice');
      const choices = p.already_present
        ? `<select data-import-mode aria-label="${trUi('pdir.chooseMode')}"><option value="">${trUi('pdir.chooseMode')}</option><option value="merge">${trUi('pdir.modeMerge')}</option><option value="overwrite">${trUi('pdir.modeOverwrite')}</option></select>`
        : `<span class="caption">${trUi('pdir.modeAdd')}</span>`;
      return `<section class="card stack" data-project-folder="${esc(p.folder)}">
        <div><b>${esc(p.name)}</b><p class="caption">${esc(p.folder)}</p><p class="caption">${trUi('pdir.projectDetails', [esc(p.saved_at || '—'), p.documents, p.assets])}</p></div>
        <p class="caption">${state}</p>
        <div class="row" style="align-items:center">${choices}<fluent-button type="button" data-import-project>${trUi('pdir.importBtn')}</fluent-button></div>
      </section>`;
    }).join('');
    out.innerHTML = notice + (cards ? `<p class="caption">${trUi('pdir.mergeHelp')}</p>${cards}` : (failed ? '' : info(trUi('pdir.scanEmpty')))) + failed;
    out.querySelectorAll('[data-import-project]').forEach(button => button.addEventListener('click', async () => {
      const card = button.closest('[data-project-folder]');
      const select = card.querySelector('[data-import-mode]');
      const mode = select ? select.value : 'add';
      if (!mode) { select?.focus(); return; }
      if (mode === 'overwrite' && !confirm(trUi('pdir.overwriteConfirm', [card.querySelector('b').textContent]))) return;
      out.querySelectorAll('[data-import-project]').forEach(b => { b.disabled = true; });
      btn.disabled = true;
      try {
        const result = await api('/api/projects/import', { method: 'POST', body: { folder: card.dataset.projectFolder, mode } });
        router();
        const modeName = { add: trUi('pdir.modeAdd'), merge: trUi('pdir.modeMerge'), overwrite: trUi('pdir.modeOverwrite') }[result.mode];
        let success = info(trUi('pdir.importDone', [esc(result.name), modeName]), 'success');
        if (result.missing_sources.length) success += `<fluent-message-bar intent="warning" layout="multiline"><b>${trUi('pdir.missingSources')}</b><ul class="notes">${result.missing_sources.slice(0, 8).map(m => `<li>${esc(m.project)}: ${esc(m.path)}</li>`).join('')}${result.missing_sources.length > 8 ? `<li>${trUi('m097', [result.missing_sources.length - 8])}</li>` : ''}</ul></fluent-message-bar>`;
        await restore(success);
      } catch (e) {
        showScan(r, errorBar(e));
      } finally { btn.disabled = false; }
    }));
  };
  const restore = async (notice = '') => {
    const out = $('#pdirRestoreMsg'), btn = $('#pdirRestore');
    btn.disabled = true; out.innerHTML = info(trUi('pdir.restoring'));
    try {
      const r = await api('/api/projects/scan', { method: 'POST' });
      showScan(r, notice);
    } catch (e) { out.innerHTML = errorBar(e); }
    finally { btn.disabled = false; }
  };
  $('#pdirRestore').addEventListener('click', () => restore());
  $('#pdirBrowse').addEventListener('click', async () => {
    const b = $('#pdirBrowse'); b.disabled = true;
    $('#pdirMsg').innerHTML = info(trUi('m092'));
    try {
      const r = await api('/api/dialogs/folder', { method: 'POST', body: { initial_path: $('#pdirPath').value || pd.path, title: trUi('pdir.pickTitle') } });
      if (r.path != null) { $('#pdirPath').value = r.path; reset(); }
      $('#pdirMsg').innerHTML = r.path == null ? info(trUi('m093')) : '';
    } catch (e) { $('#pdirMsg').innerHTML = errorBar(e); }
    finally { b.disabled = false; }
  });
  $('#pdirCheck').addEventListener('click', async () => {
    $('#pdirMsg').innerHTML = '';
    const path = $('#pdirPath').value ?? '', how = choice();
    if (!path.trim()) { $('#pdirMsg').innerHTML = info(trUi('m094'), 'warning'); return; }
    if (!how) { $('#pdirMsg').innerHTML = info(trUi('m095'), 'warning'); return; }
    let plan;
    try { plan = await api('/api/settings/projects-dir/plan', { method: 'POST', body: { path, move: how === 'move' } }); }
    catch (e) { $('#pdirMsg').innerHTML = errorBar(e); return; }
    const projects = plan.items.filter(i => i.project_id), others = plan.items.filter(i => !i.project_id);
    const projectsToMove = projects.filter(i => !i.conflict), othersToMove = others.filter(i => !i.conflict);
    const list = (xs) => `<ul class="notes">${xs.slice(0, 8).map(i => `<li>${esc(i.project_name ?? i.name)}${i.project_name ? `<span class="caption">（${esc(i.name)}）</span>` : ''} · ${bytes(i.bytes)}${i.is_directory ? trUi('m096', [i.files]) : ''}${i.conflict ? ` · ${trUi('pdir.conflictLabel')}` : ''}</li>`).join('')}${xs.length > 8 ? `<li>${trUi('m097', [xs.length - 8])}</li>` : ''}</ul>`;
    $('#pdirPlan').innerHTML = `<section class="card stack" style="margin-top:8px">
      <p><b>${esc(plan.from)}</b><br>→ <b>${esc(plan.to)}</b></p>
      ${plan.move ? `
        <p class="caption">${trUi('m105', [projectsToMove.length, othersToMove.length ? trUi('m098', [othersToMove.length]) : '', bytes(plan.total_bytes), plan.same_volume ? trUi('m099') : trUi('m101', [plan.free_bytes != null ? bytes(plan.free_bytes) : trUi('m100')])])}</p>
        ${projects.length ? `<details open><summary class="caption">${trUi('m102')}</summary>${list(projects)}</details>` : ''}
        ${others.length ? `<details><summary class="caption">${trUi('m103')}</summary>${list(others)}</details>` : ''}
        ${!plan.items.length ? `<p class="caption">${trUi('m104')}</p>` : ''}`
      : `<p class="caption">${trUi('m106', [esc(plan.from)])}</p>`}
      ${plan.items.some(i => i.conflict) ? `<fluent-message-bar intent="warning" layout="multiline">${trUi('pdir.conflictNotice')}</fluent-message-bar>` : ''}
      ${plan.projects_elsewhere ? `<p class="caption">${trUi('m107', [plan.projects_elsewhere])}</p>` : ''}
      ${plan.problems.length ? `<fluent-message-bar intent="error" layout="multiline"><b>${trUi('m108')}</b><ul class="notes">${plan.problems.map(p => `<li>${esc(serverText(p))}</li>`).join('')}</ul></fluent-message-bar>`
        : `<div><fluent-button appearance="primary" id="pdirApply">${plan.move ? trUi('m109') : trUi('m110')}</fluent-button></div>`}
    </section>`;
    $('#pdirApply')?.addEventListener('click', () => apply(path, plan.move));
  });
  const apply = async (path, move) => {
    const controls = ['#pdirApply', '#pdirCheck', '#pdirBrowse', '#settings-close'].map(s => $(s)).filter(Boolean);
    controls.forEach(c => { c.disabled = true; });
    $('#pdirMsg').innerHTML = '';
    const row = $('#pdirRow');
    const tick = setInterval(async () => {
      try {
        const p = (await api('/api/settings/projects-dir')).progress;
        if (!p.running) return;
        row.hidden = false;
        const pct = p.total_bytes > 0 ? Math.round(100 * p.done_bytes / p.total_bytes) : Math.round(100 * p.done_items / Math.max(1, p.total_items));
        $('#pdirBar').setAttribute('value', String(pct)); $('#pdirPct').textContent = `${pct}%`;
        $('#pdirStep').textContent = trUi('m111', [p.done_items, p.total_items, p.current ? `（${p.current}）` : '']);
      } catch { }
    }, 500);
    try {
      await flushDraft('projects_dir');
      const r = await api('/api/settings/projects-dir', { method: 'PUT', body: { path, move } });
      $('#pdirNow').textContent = r.projects_dir; $('#pdirPlan').innerHTML = ''; $('#pdirPath').value = ''; $('#pdirDraft').innerHTML = ''; draftsOnServer.delete('projects_dir');
      const lines = [r.moved ? trUi('m112', [r.moved_items.length, r.documents_updated]) : trUi('m113'), trUi('m114', [r.projects_dir])];
      $('#pdirMsg').innerHTML = info(lines.join(''), r.failed.length ? 'warning' : 'success')
        + (r.failed.length ? `<fluent-message-bar intent="warning" layout="multiline"><b>${trUi('m115')}</b><ul class="notes">${r.failed.map(f => `<li>${esc(f.name)}: ${esc(serverText(f.reason))}</li>`).join('')}</ul>${trUi('m116')}</fluent-message-bar>` : '')
        + (r.left_behind.length ? `<fluent-message-bar intent="warning" layout="multiline">${trUi('m117', [r.left_behind.map(esc).join('、')])}</fluent-message-bar>` : '');
      if (location.hash.startsWith('#/p/') || location.hash === '' || location.hash === '#/') router();
      await restore(true);
    } catch (e) { $('#pdirMsg').innerHTML = errorBar(e); }
    finally { clearInterval(tick); row.hidden = true; controls.forEach(c => { c.disabled = false; }); }
  };
}


// ---------------- settings: AI connections (enter → test → save; secrets never come back from the server) ----------------
const aiStamp = (t) => t ? formatDate(t, { dateStyle: 'medium', timeStyle: 'short' }) : '';
const aiTokens = (n) => n == null ? '' : n >= 1e6 ? `${+(n / 1e6).toFixed(n % 1e6 ? 1 : 0)}M` : `${Math.round(n / 1000)}K`;
const aiCredits = (v) => v == null ? '—' : String(+v.toFixed(2));
function aiSource(v) {
  if (v.source === 'foundry') return trUi('ai.sourceFoundry');
  return v.source === 'app' ? trUi('ai.sourceApp', [aiStamp(v.tested_at)]) : v.source === 'config' ? trUi('ai.sourceConfig') : trUi('ai.sourceNone');
}
function aiEffortName(e) {
  return { none: trUi('ai.e.none'), minimal: trUi('ai.e.minimal'), low: trUi('ai.e.low'), medium: trUi('ai.e.medium'), high: trUi('ai.e.high'), xhigh: trUi('ai.e.xhigh'), max: trUi('ai.e.max') }[e] ?? e;
}
// Codes from AiDiagnostics.Classify / AiConnectionApi; free-text messages (input validation) go through serverText.
function aiDiagnosisText(d, deployment) {
  if (!d) return '';
  const known = {
    local_only: trUi('ai.d.local_only'), copilot_cli: trUi('ai.d.copilot_cli'), entra_signin: trUi('ai.d.entra_signin'), bad_reply: trUi('ai.d.bad_reply'),
    timeout: trUi('ai.d.timeout'), unreachable: trUi('ai.d.unreachable'), key_rejected: trUi('ai.d.key_rejected'), forbidden: trUi('ai.d.forbidden'),
    entra_rejected: trUi('ai.d.entra_rejected'), deployment_not_found: trUi('ai.d.deployment_not_found', [deployment ?? '']), endpoint_not_found: trUi('ai.d.endpoint_not_found'),
    no_structured_output: trUi('ai.d.no_structured_output'), wrong_model_kind: trUi('ai.d.wrong_model_kind'), rate_limited: trUi('ai.d.rate_limited'),
    service_error: trUi('ai.d.service_error'), copilot_auth: trUi('ai.d.copilot_auth'), copilot_failed: trUi('ai.d.copilot_failed'), failed: trUi('ai.d.failed'),
    secret_storage_unavailable: trUi('ai.d.secret_storage_unavailable'),
    speech_forbidden: trUi('ai.d.speech_forbidden'), speech_failed: trUi('ai.d.speech_failed'),
    arm_unauthorized: trUi('ai.d.arm_unauthorized'), arm_forbidden: trUi('ai.d.arm_forbidden'),
  }[d.code];
  if (known) return known;
  if (/^http_\d+$/.test(d.code)) return trUi('ai.d.http', [d.code.slice(5)]);
  return serverText(d.message);
}
function aiResultBar(r, names, deployments = {}) {
  const failed = r.steps.find(st => !st.ok);
  const d = failed?.diagnosis ?? r.diagnosis;
  const model = (st) => st.model ? ` · ${st.model === 'standard' ? trUi('ai.s.standardModel') : esc(st.model)}` : '';
  const steps = r.steps.map(st => `<li><span class="${st.ok ? 'pass' : 'fail'}" aria-hidden="true">${st.ok ? '✓' : '✗'}</span> ${esc(names[st.id] ?? st.id)}${model(st)}: ${st.ok ? trUi('ai.stepOk') : trUi('ai.stepFailed')} <span class="caption">(${(st.ms / 1000).toFixed(1)} s)</span></li>`).join('');
  return `<fluent-message-bar intent="${r.ok ? 'success' : 'error'}" layout="multiline">
    <b>${r.ok ? trUi('ai.testOk') : trUi('ai.testFailed')}</b>${steps ? `<ul class="notes">${steps}</ul>` : ''}
    ${d ? `<p>${esc(aiDiagnosisText(d, deployments[failed?.id]))}</p>${d.detail ? `<details><summary class="caption">${trUi('ai.detail')}</summary><p class="caption ai-detail">${esc(d.detail)}</p></details>` : ''}` : ''}
  </fluent-message-bar>${speechFallbackNote(r)}`;
}
// the speech step answered with the standard model although MAI-Transcribe-2.5 is preferred → the region does not serve MAI
function speechFallbackNote(r) {
  return speechPref.model !== 'standard' && r.steps?.some(st => st.id === 'speech' && st.ok && st.model === 'standard')
    ? info(trUi('ai.s.maiFallback', [speechPref.mai_regions.join(', ')]), 'warning') : '';
}
// fluent-text-input names its shadow <input> only from its own default slot (a host aria-label or fluent-field label does not reach it)
function aiInput(id, label, value, extra = '', help = '') {
  return `<fluent-text-input id="${id}" value="${esc(value ?? '')}" ${extra}>${label}</fluent-text-input>${help ? `<p class="caption" id="${id}Help">${help}</p>` : ''}`;
}
// "Choose from Azure": lists resources the signed-in Entra ID identity can see (ARM), then fills the inputs below; saving still needs a passing test.
function azPicker(p, disabled) {
  const deployments = p === 'f' ? `<div id="fDepBox" class="stack" hidden>
      <label class="caption">${trUi('ai.az.chat')} <select class="native" id="fChatDep"></select></label>
      <label class="caption">${trUi('ai.az.embedding')} <select class="native" id="fEmbDep"></select></label>
      <label class="caption">${trUi('ai.az.image')} <select class="native" id="fImageDep"></select></label>
    </div>` : '';
  return `<div class="stack">
      <div class="row" style="align-items:center"><fluent-button id="${p}Pick" type="button" ${disabled ? 'disabled' : ''}>${trUi('ai.az.load')}</fluent-button><span class="caption" id="${p}PickStatus" aria-live="polite"></span></div>
      <p class="caption">${trUi('ai.az.help')}</p>
      <label class="caption" id="${p}ResBox" hidden>${trUi('ai.az.resource')} <select class="native" id="${p}Resource"></select></label>
      ${deployments}
      <div id="${p}PickNote" aria-live="polite"></div>
    </div>`;
}
function aiConnectionsSection(s, flash, dr = {}) {
  const f = s.foundry ?? { source: 'none', auth: 'entra' }, c = s.copilot ?? { source: 'config', auth: 'user' };
  const speech = s.speech ?? {};
  speechPref = { model: speech.model ?? 'standard', mai_regions: speech.mai_regions ?? [] };
  // A restored draft replaces the shown values (not the saved connection); secrets still come only from what is saved.
  const fv = dr.foundry ? { endpoint: dr.foundry.endpoint ?? '', deployment: dr.foundry.deployment ?? '', embedding_deployment: dr.foundry.embedding_deployment ?? '', image_deployment: dr.foundry.image_deployment ?? '', auth: dr.foundry.auth, tenant_id: dr.foundry.tenant_id ?? '' } : f;
  const cAuthValue = (dr.copilot?.auth ?? c.auth) === 'token' ? 'token' : 'user';
  const blocked = s.local_only ? info(trUi('ai.d.local_only'), 'warning') : '';
  const buttons = (p, saved, llm = true) => `<div class="row">
      <fluent-button id="${p}Test" type="button" ${s.local_only && llm ? 'disabled' : ''}>${trUi('ai.test')}</fluent-button>
      <fluent-button id="${p}Save" type="button" appearance="primary" ${s.local_only && llm ? 'disabled' : ''}>${trUi('ai.save')}</fluent-button>
      ${saved ? `<fluent-button id="${p}Forget" type="button" appearance="subtle">${trUi('ai.forget')}</fluent-button>` : ''}
    </div>
    <div id="${p}Result" aria-live="polite"></div>`;
  return `<h3 id="aiConnTitle" style="margin:0 0 4px">${trUi('ai.title')}</h3>
    <p class="caption">${trUi('ai.intro')}</p>
    ${s.secret_protection === 'dpapi' ? `<p class="caption">${trUi('ai.protectDpapi')}</p>` : info(trUi('ai.protectNone'), 'warning')}
    <div id="aiFlash" tabindex="-1" aria-live="polite">${flash ?? ''}</div>
    <details class="setgroup" id="aiFoundry" ${s.llm_provider === 'azure-openai' || f.source === 'none' ? 'open' : ''}>
      <summary><h3>Microsoft Foundry</h3><span class="caption group-sum">${esc(aiSource(f))}</span></summary>
      <div class="stack setgroup-body">
        <p class="caption">${esc(aiSource(f))}</p>${blocked}
        <div id="fDraft" aria-live="polite">${dr.foundry ? draftNote('foundry', dr.foundry.updated_at) : ''}</div>
        <p class="caption" id="fAuthLabel">${trUi('ai.f.auth')}</p>
        <fluent-radio-group id="fAuth" orientation="vertical" aria-labelledby="fAuthLabel" value="${fv.auth === 'key' ? 'key' : 'entra'}">
          ${field(trUi('ai.f.entra'), '<fluent-radio slot="input" value="entra"></fluent-radio>')}
          ${field(trUi('ai.f.key'), '<fluent-radio slot="input" value="key"></fluent-radio>')}
        </fluent-radio-group>
        <div id="fEntraBox" class="stack">${aiInput('fTenant', trUi('ai.f.tenant'), fv.tenant_id, 'autocomplete="off" spellcheck="false"', trUi('ai.f.tenantHelp'))}</div>
        <div id="fKeyBox" class="stack">${aiInput('fKey', trUi('ai.f.apiKey'), '', `type="password" autocomplete="new-password" spellcheck="false" ${f.has_api_key ? `placeholder="${trUi('ai.secretSaved')}"` : ''}`,
          f.api_key_unreadable ? trUi('ai.secretUnreadable') : f.has_api_key ? trUi('ai.f.keyKeep') : trUi('ai.f.keyHelp'))}</div>
        ${azPicker('f', s.local_only)}
        ${aiInput('fEndpoint', trUi('ai.f.endpoint'), fv.endpoint, 'type="url" placeholder="https://&lt;resource&gt;.cognitiveservices.azure.com/" autocomplete="off" spellcheck="false"', trUi('ai.f.endpointHelp'))}
        <div id="fDeploymentManual" class="stack">${aiInput('fDeployment', trUi('ai.f.deployment'), fv.deployment, 'autocomplete="off" spellcheck="false" placeholder="gpt-4.1"', trUi('ai.f.deploymentHelp'))}</div>
        <div id="fEmbeddingManual" class="stack">${aiInput('fEmbedding', trUi('ai.f.embedding'), fv.embedding_deployment, 'autocomplete="off" spellcheck="false" placeholder="text-embedding-3-large"', trUi('ai.f.embeddingHelp'))}</div>
        <div id="fImageManual" class="stack">${aiInput('fImage', trUi('engageImage.deployment'), fv.image_deployment, 'autocomplete="off" spellcheck="false" placeholder="FLUX-1.1-pro"', trUi('engageImage.help'))}</div>
        <p class="caption">${trUi('ai.f.sharedSpeechProbe')}</p>
        <p class="caption" id="sModel">${speechPref.model === 'standard' ? trUi('ai.s.modelStandard') : trUi('ai.s.modelMai', [esc(speechPref.mai_regions.join(', '))])}</p>
        ${buttons('f', f.source === 'app')}
      </div>
    </details>
    <details class="setgroup" id="aiCopilot" ${s.llm_provider === 'copilot' ? 'open' : ''}>
      <summary><h3>GitHub Copilot</h3><span class="caption group-sum">${esc(aiSource(c))}${c.login ? ` · ${esc(c.login)}` : ''}</span></summary>
      <div class="stack setgroup-body">
        <p class="caption">${esc(aiSource(c))}${c.login ? ` · ${trUi('ai.c.account', [esc(c.login)])}` : ''}</p>${blocked}
        ${!s.copilot_cli ? info(trUi('ai.d.copilot_cli'), 'warning') : ''}
        <div id="cDraft" aria-live="polite">${dr.copilot ? draftNote('copilot', dr.copilot.updated_at) : ''}</div>
        <p class="caption" id="cAuthLabel">${trUi('ai.c.auth')}</p>
        <fluent-radio-group id="cAuth" orientation="vertical" aria-labelledby="cAuthLabel" value="${cAuthValue}">
          ${field(trUi('ai.c.user'), '<fluent-radio slot="input" value="user"></fluent-radio>')}
          ${field(trUi('ai.c.token'), '<fluent-radio slot="input" value="token"></fluent-radio>')}
        </fluent-radio-group>
        <div id="cTokenBox" class="stack">${aiInput('cToken', trUi('ai.c.tokenLabel'), '', `type="password" autocomplete="new-password" spellcheck="false" ${c.has_token ? `placeholder="${trUi('ai.secretSaved')}"` : ''}`,
          c.token_unreadable ? trUi('ai.secretUnreadable') : c.has_token ? trUi('ai.c.tokenKeep') : trUi('ai.c.tokenHelp'))}</div>
        <div class="row" style="align-items:center"><fluent-button id="cLoad" type="button" ${s.local_only || !s.copilot_cli ? 'disabled' : ''}>${trUi('ai.c.load')}</fluent-button><span class="caption" id="cAccount" aria-live="polite"></span></div>
        <label class="caption">${trUi('ai.c.model')} <select class="native" id="cModel"></select></label>
        <div id="cOptions" class="stack"></div>
        ${buttons('c', c.source === 'app')}
      </div>
    </details>`;
}
function wireAiConnections(s, flash, dr = {}) {
  if (!$('#aiFoundry')) return;
  const f = s.foundry ?? {}, c = s.copilot ?? {};
  // Before fluent-radio-group upgrades, no radio is checked yet: fall back to the server-rendered value.
  const radio = (id) => $$(`#${id} fluent-radio`).find(r => r.checked)?.value ?? $(`#${id}`).getAttribute('value');
  const busy = (prefix, on) => [`#${prefix}Test`, `#${prefix}Save`, `#${prefix}Forget`, '#cLoad', '#settings-close'].map(x => $(x)).filter(Boolean)
    .forEach(b => { b.disabled = on || (s.local_only && b.id !== 'settings-close' && !b.id.endsWith('Forget')) || (b.id === 'cLoad' && (!s.copilot_cli || s.local_only)); });
  if (flash) setTimeout(() => $('#aiFlash')?.focus(), 0);

  // ----- Foundry -----
  const modelFields = [['fDeployment', 'fChatDep'], ['fEmbedding', 'fEmbDep'], ['fImage', 'fImageDep']];
  let deploymentChoices = null, deploymentRequest = 0;
  const syncModelFields = () => {
    let hasChoices = false;
    for (const [fieldId, selectId] of modelFields) {
      const { options, empty } = deploymentChoices?.[fieldId] ?? { options: [] };
      const select = $(`#${selectId}`), input = $(`#${fieldId}`);
      const value = input.value.trim();
      const listed = options.some(o => o.name === value);
      select.parentElement.hidden = !options.length;
      $(`#${fieldId}Manual`).hidden = options.length > 0 && radio('fAuth') === 'entra';
      if (!options.length) continue;
      hasChoices = true;
      select.innerHTML = (empty == null ? '' : `<option value="">${empty}</option>`) + options.map(o => o.html).join('');
      if (value && !listed)
        select.add(new Option(`${value} ${trUi('ai.c.unavailable')}`, value));
      select.value = value;
    }
    $('#fDepBox').hidden = !hasChoices;
  };
  const fAuthSync = () => { const key = radio('fAuth') === 'key'; $('#fKeyBox').hidden = !key; $('#fEntraBox').hidden = key; syncModelFields(); };
  $('#fAuth').addEventListener('change', fAuthSync); fAuthSync();
  const fDraft = () => queueDraft('foundry', { endpoint: $('#fEndpoint').value, deployment: $('#fDeployment').value, embedding_deployment: $('#fEmbedding').value, image_deployment: $('#fImage').value, auth: radio('fAuth') ?? 'entra', tenant_id: $('#fTenant').value },
    { endpoint: f.endpoint, deployment: f.deployment, embedding_deployment: f.embedding_deployment, image_deployment: f.image_deployment, auth: f.auth === 'key' ? 'key' : 'entra', tenant_id: f.tenant_id }, draftState('#fDraft', 'foundry'));
  ['#fEndpoint', '#fDeployment', '#fEmbedding', '#fImage', '#fTenant'].forEach(x => $(x).addEventListener('input', fDraft));
  $('#fAuth').addEventListener('change', fDraft);
  const fBody = () => ({ endpoint: $('#fEndpoint').value, deployment: $('#fDeployment').value, embedding_deployment: $('#fEmbedding').value, image_deployment: $('#fImage').value,
    auth: radio('fAuth') ?? 'entra', tenant_id: $('#fTenant').value, api_key: $('#fKey').value });
  const fNames = { chat: trUi('ai.step.chat'), embedding: trUi('ai.step.embedding'), speech: trUi('ai.step.speech') };
  const fRun = async (save) => {
    const body = fBody();
    busy('f', true); $('#fResult').innerHTML = info(trUi('ai.f.testing'));
    try {
      if (save) await flushDraft('foundry');
      const r = await api(save ? '/api/settings/ai/foundry' : '/api/settings/ai/foundry/test', { method: save ? 'PUT' : 'POST', body, accept: [422] });
      const result = r.test ?? r;
      if (save && result.ok) {
        $('#fKey').value = '';
        await aiAfterSave(info(trUi('ai.savedFoundry', [result.endpoint ?? '']), 'success') + speechFallbackNote(result));
        return;
      }
      $('#fResult').innerHTML = aiResultBar(result, fNames, { chat: body.deployment, embedding: body.embedding_deployment })
        + (!save && result.ok ? `<p class="caption">${trUi('ai.notSavedYet')}</p>` : '');
    } catch (e) { $('#fResult').innerHTML = errorBar(e); }
    finally { busy('f', false); }
  };
  $('#fTest').addEventListener('click', () => fRun(false));
  $('#fSave').addEventListener('click', () => fRun(true));
  $('#fForget')?.addEventListener('click', async () => {
    if (!confirm(trUi('ai.forgetConfirm', ['Microsoft Foundry']))) return;
    busy('f', true);
    try { await flushDraft('foundry'); await api('/api/settings/ai/foundry', { method: 'DELETE' }); await aiAfterSave(info(trUi('ai.forgotten', ['Microsoft Foundry']))); }
    catch (e) { $('#fResult').innerHTML = errorBar(e); busy('f', false); }
  });

  // ----- Choose from Azure (Foundry) -----
  const catalogs = {}, picked = [];
  const azFail = (d) => `<fluent-message-bar intent="error" layout="multiline">${esc(aiDiagnosisText(d))}${d.detail ? `<details><summary class="caption">${trUi('ai.detail')}</summary><p class="caption ai-detail">${esc(d.detail)}</p></details>` : ''}</fluent-message-bar>`;
  const hostOf = (u) => { try { return new URL(u).host.toLowerCase(); } catch { return ''; } };
  const useEntra = () => {
    const r = $$('#fAuth fluent-radio').find(x => x.value === 'entra');
    if (r && !r.checked) { r.checked = true; $('#fAuth').value = 'entra'; fAuthSync(); }
  };
  const azOption = (a, can) => `<option value="${esc(a.id)}" ${a.provisioning_state === 'Succeeded' ? '' : 'disabled'}>${esc(a.name)} · ${esc(a.subscription_name)} / ${esc(a.resource_group)} · ${esc(a.location)}${can === false ? ` — ${trUi('ai.az.noRole')}` : ''}${a.provisioning_state === 'Succeeded' ? '' : ` — ${trUi('ai.az.notReady')}`}</option>`;
  const resetDeployments = () => { deploymentRequest++; deploymentChoices = null; syncModelFields(); };
  const fillDeployments = async (a, current, sameResource) => {
    const r = await api('/api/settings/ai/azure/deployments', { method: 'POST', body: { tenant_id: $('#fTenant').value, account_id: a.id }, accept: [422] });
    if (!current()) return;
    if (r.diagnosis) { $('#fPickNote').insertAdjacentHTML('beforeend', azFail(r.diagnosis)); return; }
    const ready = r.deployments.filter(d => d.provisioning_state === 'Succeeded');
    const label = (d) => `${esc(d.name)}${d.model ? ` (${esc(d.model)}${d.model_version ? ` ${esc(d.model_version)}` : ''}${d.sku ? ` · ${esc(d.sku)}` : ''})` : ''}`;
    const chats = ready.filter(d => d.chat), embeds = ready.filter(d => d.embeddings);
    const images = ready.filter(d => /gpt[-_]?image|flux|dall[-_]?e|image/i.test(`${d.model ?? ''} ${d.name}`));
    if (!chats.length) $('#fPickNote').insertAdjacentHTML('beforeend', info(trUi('ai.az.noChat'), 'warning'));
    if (!images.length) $('#fPickNote').insertAdjacentHTML('beforeend', info(trUi('ai.az.noImage'), 'warning'));
    const choices = (list, empty) => ({ empty, options: list.map(d => ({ name: d.name, html: `<option value="${esc(d.name)}">${label(d)}</option>` })) });
    deploymentChoices = {
      fDeployment: choices(chats), fEmbedding: choices(embeds, trUi('ai.az.noEmbedding')), fImage: choices(images, trUi('ai.az.noImageDeployment')),
    };
    for (const [fieldId] of modelFields) {
      const input = $(`#${fieldId}`), { options } = deploymentChoices[fieldId];
      const value = input.value.trim();
      if (options.length && !options.some(o => o.name === value) && (!sameResource || !value))
        input.value = fieldId === 'fDeployment' ? options[0].name : '';
    }
    syncModelFields();
  };
  const onResource = async () => {
    const a = picked.find(x => x.id === $('#fResource').value);
    const note = $('#fPickNote'); note.innerHTML = '';
    resetDeployments();
    if (!a) return;
    const endpoint = $('#fEndpoint'), sameResource = hostOf(endpoint.value) === hostOf(a.endpoint);
    endpoint.value = a.endpoint;
    const notes = [];
    if (a.can_chat === true) notes.push(info(trUi('ai.az.canUse'), 'success'));
    else if (a.can_chat === false) notes.push(info(trUi('ai.az.noOpenAiRole'), 'warning'));
    else notes.push(info(trUi('ai.az.roleUnknown')));
    if (a.can_chat === true && a.can_embed === false) notes.push(info(trUi('ai.az.noEmbedRole'), 'warning'));
    if (a.can_transcribe === false) notes.push(info(trUi('ai.az.noSpeechRole'), 'warning'));
    if (a.key_auth_disabled) { notes.push(info(trUi('ai.az.keyDisabled'))); useEntra(); }
    if (!a.custom_domain) notes.push(info(trUi('ai.az.noDomain'), 'warning'));
    // captions use MAI-Transcribe-2.5 only in its regions
    if (speechPref.model !== 'standard' && a.location) {
      const loc = String(a.location).toLowerCase().replace(/\s+/g, '');
      notes.push(speechPref.mai_regions.includes(loc) ? info(trUi('ai.az.maiRegion', [a.location]), 'success')
        : info(trUi('ai.az.noMaiRegion', [a.location, speechPref.mai_regions.join(', ')])));
    }
    notes.push(`<p class="caption">${trUi('ai.az.picked')}</p>`);
    note.innerHTML = notes.join('');
    const request = deploymentRequest;
    const current = () => note.isConnected && request === deploymentRequest;
    try { await fillDeployments(a, current, sameResource); }
    catch (e) { if (current()) note.insertAdjacentHTML('beforeend', errorBar(e)); }
    if (!current()) return;
    fDraft();
  };
  const azPick = async () => {
    const tenant = $('#fTenant').value.trim(), btn = $('#fPick'), status = $('#fPickStatus'), note = $('#fPickNote');
    resetDeployments();
    const request = deploymentRequest;
    btn.disabled = true; status.textContent = trUi('ai.az.loading'); note.innerHTML = '';
    try {
      const r = catalogs[tenant] ?? await api('/api/settings/ai/azure/resources', { method: 'POST', body: { tenant_id: tenant }, accept: [422] });
      if (!note.isConnected || tenant !== $('#fTenant').value.trim() || request !== deploymentRequest) {
        status.textContent = ''; return;
      }
      if (r.diagnosis) { status.textContent = ''; note.innerHTML = azFail(r.diagnosis); return; }
      catalogs[tenant] = r;
      const list = r.accounts.filter(a => a.foundry);
      picked.splice(0, picked.length, ...list);
      status.textContent = list.length ? trUi('ai.az.found', [list.length, r.subscriptions.length])
        : trUi('ai.az.none', ['Microsoft Foundry', r.subscriptions.length]);
      const issues = r.issues.length ? info(trUi('ai.az.issue', [r.issues.map(i => i.scope).join(', ')]), 'warning') : '';
      if (!list.length) { $('#fResBox').hidden = true; note.innerHTML = issues; return; }
      const current = hostOf($('#fEndpoint').value);
      const pre = list.find(a => current && hostOf(a.endpoint) === current) ?? list.find(a => a.can_chat !== false && a.provisioning_state === 'Succeeded');
      $('#fResource').innerHTML = `<option value="">${trUi('ai.az.choose')}</option>` + list.map(a => azOption(a, a.can_chat)).join('');
      $('#fResource').value = pre?.id ?? '';
      $('#fResBox').hidden = false;
      await onResource();
      if (issues) note.insertAdjacentHTML('afterbegin', issues);
    } catch (e) { status.textContent = ''; note.innerHTML = errorBar(e); }
    finally { btn.disabled = s.local_only; }
  };
  $('#fPick').addEventListener('click', azPick);
  $('#fResource').addEventListener('change', onResource);
  for (const [fieldId, selectId] of modelFields) {
    $(`#${fieldId}`).addEventListener('input', syncModelFields);
    $(`#${selectId}`).addEventListener('change', () => { $(`#${fieldId}`).value = $(`#${selectId}`).value; fDraft(); });
  }
  for (const id of ['fEndpoint', 'fTenant']) $(`#${id}`).addEventListener('input', () => {
    resetDeployments();
    $('#fResource').value = '';
    $('#fPickNote').replaceChildren();
    if (id === 'fTenant') { $('#fResBox').hidden = true; $('#fPickStatus').textContent = ''; }
  });

  // ----- GitHub Copilot -----
  let models = null;
  const cd = dr.copilot;
  const chosen = cd ? { model: cd.model ?? '', effort: cd.reasoning_effort ?? '', tier: cd.context_tier ?? 'default' }
    : { model: c.model ?? '', effort: c.reasoning_effort ?? '', tier: c.context_tier ?? 'default' };
  const cDraft = () => queueDraft('copilot', { auth: radio('cAuth') ?? 'user', model: chosen.model, reasoning_effort: chosen.effort, context_tier: chosen.tier },
    { auth: c.auth === 'token' ? 'token' : 'user', model: c.model, reasoning_effort: c.reasoning_effort, context_tier: c.context_tier ?? 'default' }, draftState('#cDraft', 'copilot'));
  const cAuthSync = () => { $('#cTokenBox').hidden = radio('cAuth') !== 'token'; };
  const model = () => models?.find(m => m.id === chosen.model);
  const renderModels = () => {
    const list = models ?? [];
    const opts = [`<option value="">${trUi('ai.c.modelDefault')}</option>`,
      ...list.map(m => `<option value="${esc(m.id)}">${esc(m.name)}${m.multiplier != null ? ` · ×${esc(m.multiplier)}` : ''}</option>`)];
    if (chosen.model && !list.some(m => m.id === chosen.model))
      opts.push(`<option value="${esc(chosen.model)}">${esc(chosen.model)}${models ? ` ${trUi('ai.c.unavailable')}` : ''}</option>`);
    $('#cModel').innerHTML = opts.join('');
    $('#cModel').value = chosen.model;
    renderOptions();
  };
  const renderPrices = (m) => {
    const p = chosen.tier === 'long_context' ? m.long_context_prices : m.prices;
    return p ? `<details class="ai-prices"><summary class="caption">${trUi('ai.c.prices', [chosen.tier === 'long_context' ? aiTokens(m.long_context_tokens) : aiTokens(m.default_context_tokens)])}</summary>
      <dl class="facts"><dt>${trUi('ai.c.pInput')}</dt><dd>${aiCredits(p.input)}</dd><dt>${trUi('ai.c.pOutput')}</dt><dd>${aiCredits(p.output)}</dd>
      <dt>${trUi('ai.c.pCacheRead')}</dt><dd>${aiCredits(p.cache_read)}</dd><dt>${trUi('ai.c.pCacheWrite')}</dt><dd>${aiCredits(p.cache_write)}</dd>
      ${m.multiplier != null ? `<dt>${trUi('ai.c.multiplier')}</dt><dd>×${esc(m.multiplier)}</dd>` : ''}</dl>
      <p class="caption">${trUi('ai.c.pricesNote')}</p></details>` : '';
  };
  const renderOptions = () => {
    const m = model();
    if (!chosen.model) { $('#cOptions').innerHTML = `<p class="caption">${trUi('ai.c.defaultNote')}</p>`; return; }
    if (!m) { $('#cOptions').innerHTML = `<p class="caption">${models ? trUi('ai.c.pickAnother') : trUi('ai.c.loadFirst')}</p>`; return; }
    if (!m.reasoning_efforts.includes(chosen.effort)) chosen.effort = '';
    if (chosen.tier === 'long_context' && m.long_context_tokens == null) chosen.tier = 'default';
    const efforts = m.reasoning_efforts.length ? `<p class="caption" id="cEffortLabel">${trUi('ai.c.effort')}</p>
      <fluent-radio-group id="cEffort" orientation="horizontal" aria-labelledby="cEffortLabel" value="${esc(chosen.effort)}">
        ${field(m.default_reasoning_effort ? trUi('ai.c.effortDefault', [esc(aiEffortName(m.default_reasoning_effort))]) : trUi('ai.c.effortAuto'), '<fluent-radio slot="input" value=""></fluent-radio>')}
        ${m.reasoning_efforts.map(e => field(esc(aiEffortName(e)), `<fluent-radio slot="input" value="${esc(e)}"></fluent-radio>`)).join('')}
      </fluent-radio-group>` : `<p class="caption">${trUi('ai.c.noEffort')}</p>`;
    const tiers = m.long_context_tokens != null ? `<p class="caption" id="cTierLabel">${trUi('ai.c.context')}</p>
      <fluent-radio-group id="cTier" orientation="horizontal" aria-labelledby="cTierLabel" value="${esc(chosen.tier)}">
        ${field(trUi('ai.c.tierDefault', [aiTokens(m.default_context_tokens)]), '<fluent-radio slot="input" value="default"></fluent-radio>')}
        ${field(trUi('ai.c.tierLong', [aiTokens(m.long_context_tokens)]), '<fluent-radio slot="input" value="long_context"></fluent-radio>')}
      </fluent-radio-group>` : `<p class="caption">${trUi('ai.c.contextFixed', [aiTokens(m.default_context_tokens) || '—'])}</p>`;
    $('#cOptions').innerHTML = efforts + tiers + `<div id="cPrices">${renderPrices(m)}</div>`;
    $('#cEffort')?.addEventListener('change', () => { chosen.effort = radio('cEffort') ?? ''; cDraft(); });
    $('#cTier')?.addEventListener('change', () => {
      chosen.tier = radio('cTier') ?? 'default';
      cDraft();
      // Keep the focused radio in place when navigating with arrow keys.
      $('#cPrices').innerHTML = renderPrices(m);
    });
  };
  const cBody = () => ({ auth: radio('cAuth') ?? 'user', github_token: $('#cToken').value, model: chosen.model || null,
    reasoning_effort: chosen.model ? chosen.effort || null : null, context_tier: chosen.model ? chosen.tier : null });
  const loadModels = async () => {
    busy('c', true); $('#cAccount').textContent = trUi('ai.c.loading');
    try {
      const r = await api('/api/settings/ai/copilot/models', { method: 'POST', body: cBody(), accept: [422] });
      if (!r.account) { $('#cAccount').textContent = ''; $('#cResult').innerHTML = aiResultBar(r, {}); return; }
      if (!r.account.authenticated) { models = null; $('#cAccount').textContent = ''; $('#cResult').innerHTML = aiResultBar({ ok: false, steps: [], diagnosis: { code: 'copilot_auth', message: '', detail: r.account.message } }, {}); return; }
      models = r.models;
      $('#cAccount').textContent = trUi('ai.c.account', [r.account.login ?? '?']) + (r.account.host ? ` (${r.account.host})` : '') + ' · ' + trUi('ai.c.count', [models.length]);
      $('#cResult').innerHTML = '';
      renderModels();
    } catch (e) { $('#cAccount').textContent = ''; $('#cResult').innerHTML = errorBar(e); }
    finally { busy('c', false); }
  };
  $('#cAuth').addEventListener('change', () => { cAuthSync(); models = null; $('#cAccount').textContent = ''; renderModels(); cDraft(); });
  cAuthSync(); renderModels();
  $('#cModel').addEventListener('change', () => { chosen.model = $('#cModel').value; chosen.effort = ''; chosen.tier = 'default'; renderOptions(); cDraft(); });
  $('#cLoad').addEventListener('click', loadModels);
  // listing models starts the Copilot CLI, so do it only once the user opens this section
  const autoLoad = () => { if ($('#aiCopilot').open && models === null && !s.local_only && s.copilot_cli && (radio('cAuth') !== 'token' || c.has_token || $('#cToken').value)) loadModels(); };
  $('#aiCopilot').addEventListener('toggle', autoLoad); autoLoad();
  const cNames = { auth: trUi('ai.step.auth'), model: trUi('ai.step.model'), chat: trUi('ai.step.chat') };
  const cRun = async (save) => {
    busy('c', true); $('#cResult').innerHTML = info(trUi('ai.testingCopilot'));
    try {
      if (save) await flushDraft('copilot');
      const r = await api(save ? '/api/settings/ai/copilot' : '/api/settings/ai/copilot/test', { method: save ? 'PUT' : 'POST', body: cBody(), accept: [422] });
      const result = r.test ?? r;
      if (save && result.ok) { $('#cToken').value = ''; await aiAfterSave(info(trUi('ai.savedCopilot', [result.login ?? '?']), 'success')); return; }
      $('#cResult').innerHTML = aiResultBar(result, cNames) + (!save && result.ok ? `<p class="caption">${trUi('ai.notSavedYet')}</p>` : '');
    } catch (e) { $('#cResult').innerHTML = errorBar(e); }
    finally { busy('c', false); }
  };
  $('#cTest').addEventListener('click', () => cRun(false));
  $('#cSave').addEventListener('click', () => cRun(true));
  $('#cForget')?.addEventListener('click', async () => {
    if (!confirm(trUi('ai.forgetConfirm', ['GitHub Copilot']))) return;
    busy('c', true);
    try { await flushDraft('copilot'); await api('/api/settings/ai/copilot', { method: 'DELETE' }); await aiAfterSave(info(trUi('ai.forgotten', ['GitHub Copilot']))); }
    catch (e) { $('#cResult').innerHTML = errorBar(e); busy('c', false); }
  });
}
// The provider choices, their availability and the transmission notice all depend on the saved connections, so re-render the dialog.
async function aiAfterSave(flash) {
  await openSettings(flash);
  await refreshProvider();
  if ($('#transmission')) $('#transmission').innerHTML = transmissionCompact(await api('/api/settings'));
}

// ---------------- routes ----------------
let workflowSaveChain = Promise.resolve();
function workflowRoute(id, state) {
  if (state.step === 'project') return `#/p/${id}`;
  if (state.step === 'settings') return `#/p/${id}/settings`;
  if (state.step === 'job') return state.job_id ? analysisHref(state.job_id) : null;
  if (state.step === 'candidates') return state.job_id ? `#/job/${state.job_id}` : null;
  if (state.step === 'exports') return state.job_id ? `#/job/${state.job_id}/exports` : null;
  if (state.step === 'review') return state.edit_plan_id ? `#/ep/${state.edit_plan_id}` : null;
  if (state.step === 'render') return state.render_id ? `#/render/${state.render_id}` : state.edit_plan_id ? `#/ep/${state.edit_plan_id}` : null;
  return null;
}
function saveWorkflowState(projectId, state) {
  const save = () => api(`/api/projects/${encodeURIComponent(projectId)}/workflow-state`, { method: 'PUT', body: state });
  workflowSaveChain = workflowSaveChain.then(save, save);
  return workflowSaveChain;
}
const routes = [
  [/^#?\/?$/, home],
  [/^#\/p\/([\w-]+)$/, (id) => project(id)],
  [/^#\/p\/([\w-]+)\/settings$/, (id) => project(id, true)],
  [/^#\/job\/([\w-]+)$/, job],
  [/^#\/job\/([\w-]+)\/analysis$/, (id) => job(id, true)],
  [/^#\/job\/([\w-]+)\/exports$/, exportsView],
  [/^#\/ep\/([\w-]+)$/, review],
  [/^#\/render\/([\w-]+)$/, exportView],
];
let cleanup = null;
// a route that awaited the API after the user navigated elsewhere must not overwrite the newer page
let routeSeq = 0;
let localeDraft = null;
let flushLocaleWrites = async () => {};
function routeGuard() { const seq = routeSeq; return () => seq !== routeSeq; }
let shownHash = null;
// set right before router() to the element the user just operated when it has no id (the focused element's id is used otherwise)
let scrollAnchor = null;
async function router() {
  const seq = ++routeSeq;
  flushLocaleWrites = async () => {};
  if (cleanup) { cleanup(); cleanup = null; }
  const hash = location.hash || '#/';
  if (hash !== shownHash) setSteps(-1);
  else { ++stepsSeq; stepPatterns = null; }
  // redrawing the page the user is on (after something was saved) must not move it: keep the window and every scrolling column where they were,
  // then keep the control the user operated at the same place on screen even when text above it appeared or went away
  const kept = hash === shownHash ? { win: window.scrollY, main: main.scrollTop, cols: $$('.col-body').map(c => c.scrollTop) } : null;
  const anchorSel = kept ? scrollAnchor ?? (document.activeElement?.id ? `#${CSS.escape(document.activeElement.id)}` : null) : null;
  const anchorEl = anchorSel ? document.querySelector(anchorSel) : null;
  const anchorTop = anchorEl?.getClientRects().length ? anchorEl.getBoundingClientRect().top : null;
  scrollAnchor = null;
  shownHash = hash;
  document.body.classList.remove('fit');
  const restore = () => {
    if (!kept || seq !== routeSeq) return;
    $$('.col-body').forEach((c, i) => { if (i < kept.cols.length) c.scrollTop = kept.cols[i]; }); main.scrollTop = kept.main; window.scrollTo(0, kept.win);
    const el = anchorTop === null ? null : document.querySelector(anchorSel);
    if (!el?.getClientRects().length) return;
    const delta = el.getBoundingClientRect().top - anchorTop;
    if (Math.abs(delta) < 1) return;
    const box = [el.closest('.col-body'), main].find(b => b && b.scrollHeight > b.clientHeight && getComputedStyle(b).overflowY !== 'visible');
    if (box) box.scrollTop += delta; else window.scrollBy(0, delta);
  };
  for (const [re, fn] of routes) { const m = hash.match(re); if (m) { try { await fn(...m.slice(1)); } catch (e) { if (seq === routeSeq) main.innerHTML = errorBar(e); } if (seq === routeSeq) { main.focus({ preventScroll: !!kept }); restore(); requestAnimationFrame(restore); } return; } }
  main.innerHTML = info(trUi('m118'));
}
window.addEventListener('hashchange', router);
$('#steps').addEventListener('click', e => {
  if (e.target.closest('a')?.getAttribute('href') === location.hash) { e.preventDefault(); router(); }
});

// ---------------- home ----------------
// the saved work position as the name of its step in the step bar
const RESUME_STEP = { project: 0, settings: 0, job: 1, candidates: 2, review: 2, render: 3, exports: 3 };
const resumeLabel = (step) => stepLabels()[RESUME_STEP[step] ?? 0];
let flash = '';   // one-shot message shown on the next home render (e.g. after a delete)
async function home() {
  const gone = routeGuard();
  setSteps(-1);
  const projects = await api('/api/projects');
  if (gone()) return;
  const notice = flash; flash = '';
  main.innerHTML = `
    <div class="row" style="justify-content:space-between;margin-bottom:16px">
      <div><h1>${trUi('m102')}</h1><p class="muted">${trUi('m126')}</p></div>
      <form id="new" class="row"><fluent-text-input id="name" placeholder="${trUi('m127')}" aria-label="${trUi('m127')}"></fluent-text-input>
        <label class="caption">${trUi('video.language')} <select class="native" id="new-video-language" aria-label="${trUi('video.language')}">${videoLanguageOptions('ja-JP')}</select></label>
        <fluent-button appearance="primary" type="submit">${trUi('m128')}</fluent-button></form>
    </div>
    <div id="homeMsg" role="status">${notice}</div>
    ${projects.length === 0 ? `<div class="card empty"><img src="/img/icon.svg" alt=""><h2>${trUi('m119')}</h2><p class="muted">${trUi('m120')}</p></div>` :
      `<div class="grid cols-auto">${projects.map(p => `
        <article class="card selectable project-card">
          <div class="card-head"><h3><a class="stretch" href="#/p/${esc(p.id)}">${esc(p.name)}</a></h3>
            <fluent-button appearance="subtle" size="small" class="del" data-id="${esc(p.id)}" aria-label="${trUi('m121', [esc(p.name)])}">${trUi('m122')}</fluent-button></div>
          <dl class="facts"><dt>${trUi('m123')}</dt><dd>${esc(formatDate(p.created_at))}</dd><dt>${trUi('m004')}</dt><dd>${trUi('m124', [p.assets])}</dd>
          <dt>${trUi('video.language')}</dt><dd>${trUi(`video.${p.language ?? 'ja-JP'}`)}</dd>
          <dt>${trUi('m125')}</dt><dd>${p.last_job ? esc(jobMessage(p.last_job)) : '—'}</dd>
          <dt>${trUi('home.resume')}</dt><dd>${esc(resumeLabel(p.resume_step))}</dd></dl>
          ${p.offline_assets ? `<p class="caption" role="status">⚠ ${trUi('home.offline', [p.offline_assets])}</p>` : ''}
        </article>`).join('')}</div>`}`;
  $('#new').addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const button = $('#new fluent-button'); button.disabled = true;
    try {
      const p = await api('/api/projects', { method: 'POST', body: { name: $('#name').value ?? '', default_name: trUi('project.defaultName'), language: $('#new-video-language').value } });
      location.hash = `#/p/${p.id}`;
    } catch (e) { $('#homeMsg').innerHTML = errorBar(e); }
    finally { button.disabled = false; }
  });
  $$('.project-card .del').forEach(b => b.addEventListener('click', () => confirmDelete(projects.find(p => p.id === b.dataset.id), b)));
}

const RUNNING = ['queued', 'ingesting', 'transcribing', 'analyzing', 'selecting', 'planning', 'previewing'];
function confirmDelete(p, opener) {
  const dlg = $('#delete-dialog'), ok = $('#delete-confirm'), cancel = $('#delete-cancel');
  const busy = p.last_job && RUNNING.includes(p.last_job.status);
  $('#delete-body').innerHTML = `
    <p>${trUi('delete.projectLine', [`<b>${esc(p.name)}</b>`])}</p>
    <ul class="del-list">
      <li>${trUi('delete.folderLine')}</li>
      <li>${trUi('m134')}</li>
      <li>${trUi('delete.originalLine')}</li>
    </ul>
    <p class="caption">${trUi('m137', [esc(p.directory)])}</p>
    ${busy ? info(trUi('m129'), 'warning') : ''}
    <div id="deleteMsg"></div>`;
  ok.disabled = false;
  let done = false;
  const close = () => { ok.removeEventListener('click', onOk); cancel.removeEventListener('click', onCancel); dlg.removeEventListener('toggle', onToggle); };
  const onCancel = () => dlg.hide();
  const onToggle = (e) => { if (e.detail?.newState === 'closed') { close(); if (!done) opener?.focus(); } };
  const onOk = async () => {
    ok.disabled = true;
    try {
      const r = await api(`/api/projects/${encodeURIComponent(p.id)}`, { method: 'DELETE' });
      done = true;
      const where = r.folder === 'removed' ? trUi('m138') : r.folder === 'kept' ? trUi('m139', [r.folder_path]) : '';
      flash = info(trUi('m140', [r.name, where]), 'success');
      dlg.hide();
      await home();
      main.focus();
    } catch (e) { $('#deleteMsg').innerHTML = errorBar(e); ok.disabled = false; }
  };
  ok.addEventListener('click', onOk); cancel.addEventListener('click', onCancel); dlg.addEventListener('toggle', onToggle);
  dlg.show();
}

// ---------------- project: assets + rights + pattern + generate ----------------
async function project(id, showSettings = false) {
  const gone = routeGuard();
  const [d, rawPresets, rawBgmList, kitView, settings, sharedBgm] = await Promise.all([api(`/api/projects/${id}`), api('/api/presets'), api(`/api/bgm?project_id=${encodeURIComponent(id)}`), api('/api/brandkit'), api('/api/settings'), api('/api/bgm/shared')]);
  if (gone()) return;
  const presets = rawPresets.map(localizePreset), bgmList = rawBgmList.map(b => ({ ...b, name: libraryTrackName(b) }));
  const resumeRoute = workflowRoute(id, d.resume_state ?? { step: 'project' });
  const userBgm = bgmList.filter(b => b.source === 'user');
  // registered tracks "scene" chooses from: this project's own + the app-wide ones it uses (as listed by the server)
  const registeredBgm = bgmList.filter(b => b.source !== 'library');
  const bgmItem = (b) => `<b>${esc(b.name)}</b> <span class="caption">${b.analysis ? trUi('m210', [Number(b.analysis.lufs).toFixed(1), b.analysis.bpm ? trUi('m209', [Math.round(b.analysis.bpm)]) : '', energyWord(b.analysis.energy), Number(b.analysis.energy).toFixed(2), fmt(b.analysis.start), fmt(b.analysis.end)]) : trUi('m211')}</span>`;
  if (!showSettings && resumeRoute && resumeRoute !== `#/p/${id}`) { location.hash = resumeRoute; return; }
  await saveWorkflowState(id, { step: showSettings ? 'settings' : 'project' });
  if (gone()) return;
  const assets = d.assets, rights = new Set(d.rights.map(r => r.asset_id));
  const allRights = assets.length > 0 && assets.every(a => rights.has(a.id));
  // the generate button stays enabled (a disabled button is unreadable and unfocusable); clicking it early explains what is missing
  const notReady = !assets.length ? trUi('m141') : !allRights ? trUi('m142') : '';
  const saved = d.project.generation_settings ?? {};
  // the Shorts template (preset.short) is not one of the patterns: it is made instead of, or together with, the chosen one
  const mainPresets = presets.filter(p => !p.short), shortPreset = presets.find(p => p.short && p.available);
  let selected = mainPresets.some(p => p.id === saved.preset_id && p.available) ? saved.preset_id : 'P4';
  let selectedIds = Array.isArray(saved.preset_ids)
    ? saved.preset_ids.filter(id => mainPresets.some(p => p.id === id && p.available))
    : [selected];
  if (selectedIds.length && !selectedIds.includes(selected)) selected = selectedIds[0];
  const opts = { scope: saved.scope ?? 'balanced', bgm: saved.bgm ?? 'auto', use_shared_bgm: saved.use_shared_bgm ?? true, sfx: saved.sfx ?? true, tsukkomi: saved.tsukkomi ?? false, tsukkomi_style: ['auto', 'telop', 'card'].includes(saved.tsukkomi_style) ? saved.tsukkomi_style : 'auto', orientation: ['auto', 'portrait', 'landscape'].includes(saved.orientation) ? saved.orientation : 'auto', short: ['off', 'with', 'only'].includes(saved.short) ? saved.short : 'off', short_count: Number.isInteger(saved.short_count) && saved.short_count >= 1 && saved.short_count <= 30 ? saved.short_count : 3, series: saved.series ?? false, series_by: saved.series_by ?? 'parts', parts: saved.parts ?? 2, part_minutes: saved.part_minutes ?? 15,
    opening: (saved.opening ?? true) && !!kitView.opening, closing: (saved.closing ?? true) && !!kitView.closing, scene_cards: saved.scene_cards ?? false, scene_descriptions: saved.scene_descriptions ?? false, program_name: typeof saved.program_name === 'string' ? saved.program_name : '', today_agenda: saved.today_agenda ?? false, chapter_recap: saved.chapter_recap ?? false, people_focus: saved.people_focus ?? false, speech_clarity: saved.speech_clarity ?? false, mask_words: Array.isArray(saved.mask_words) ? saved.mask_words : [],
    speaker_introduction: saved.speaker_introduction ?? { enabled: false, asset_id: assets.find(a => a.media.width > 0)?.id ?? '', source_t: 0, duration: 4, people: [] },
    audio_gap_cut: ['keep', 'all', 'selected'].includes(saved.audio_gap_cut) ? saved.audio_gap_cut : 'keep', audio_gap_ids: Array.isArray(saved.audio_gap_ids) ? saved.audio_gap_ids : [],
    make_engage_image: saved.make_engage_image ?? false, engage_image_deployment: saved.engage_image_deployment ?? '' };
  const isShortOnly = () => opts.short === 'only' && !!shortPreset;
  const patterns = fetchPatterns(id);
  setSteps(0, 0, withStepCtx({}, id), patterns);
  // gaps the sound repair could not fill (listed after the first repair); the choice of cutting them out is offered as soon as damage is known
  const gapId = (a, g) => `${a.id}:${Math.round(g.t0 * 1000)}`;
  const gapClock = t => `${Math.floor(t / 60)}:${String(Math.floor(t % 60)).padStart(2, '0')}`;
  const gapList = assets.flatMap(a => (a.audio_repair?.gaps ?? []).map(g => ({ id: gapId(a, g), a, g })));
  const gapRelevant = assets.some(a => a.audio_repair || a.audio_health?.needs_repair);
  let estimate = null;
  if (assets.length) try { estimate = await api(`/api/projects/${id}/estimate?preset=${encodeURIComponent(selected)}`); } catch { }
  if (gone()) return;
  // where each video appears per pattern for the current roles (Planning.LayoutPreview); the page works without it
  let layouts = [];
  let refreshLayout = () => { };   // set to showLayout once the panel exists (options can change while the page is still loading)
  const fetchLayouts = async () => { try { return await api(`/api/projects/${id}/layouts?orientation=${encodeURIComponent(opts.orientation)}`); } catch { return []; } };
  layouts = await fetchLayouts();
  if (gone()) return;
  // same rule as Canvas.For: the main video (role main, else the first) decides 'auto'
  const mainAsset = assets.find(a => a.audio_ref && a.media.audio_channels > 0) ?? assets.find(a => a.role === 'main') ?? assets[0];
  const trimMain = assets.find(a => a.role === 'main' && a.media.width > 0) ?? assets.find(a => a.role === 'cam_a') ?? assets.find(a => a.role === 'cam_b') ?? mainAsset;
  const savedTrim = d.project.body_trim?.asset_id === trimMain?.id ? d.project.body_trim : null;
  const mainLandscape = !!mainAsset && mainAsset.media.width > mainAsset.media.height * 1.05;
  const orientationLabel = (o) => ({ portrait: trUi('out.portrait'), landscape: trUi('out.landscape') }[o] ?? trUi('out.auto', [mainLandscape ? trUi('out.shapeLandscape') : trUi('out.shapePortrait')]));
  const multiPlanner = (p) => ['switch', 'screen', 'pip'].includes(p.planner);
  const layoutIcon = (p) => {
    const lp = layouts.find(l => l.preset_id === p.id);
    return lp && (multiPlanner(p) || assets.length > 1) ? `<span class="lp-card-icon">${layoutSvg(lp, assets)}</span>` : '';
  };
  const lastJob = d.jobs[0];
  const roleLabel = { main: trUi('m143'), cam_a: trUi('m144'), cam_b: trUi('m145'), wide: trUi('m146'), audio_master: trUi('m147'), screen: trUi('m148') };
  const syncText = (a) => {
    if (a.id === mainAsset?.id) return trUi('m149');
    if (a.sync_method === 'manual' || (a.sync_method == null && a.sync_confidence === 9999)) return trUi('m150', [(a.sync_offset * 1000).toFixed(0)]);
    if (a.sync_method === 'audio') return trUi('m151', [a.sync_offset >= 0 ? '+' : '', (a.sync_offset * 1000).toFixed(1)]) +
      (a.sync_drift_ppm ? trUi('m152', [a.sync_drift_ppm > 0 ? '+' : '', a.sync_drift_ppm.toFixed(1), (Math.abs(a.sync_drift_ppm) * 3.6).toFixed(0)]) : '') +
      (a.sync_windows ? trUi('m153', [a.sync_windows, a.sync_residual_ms]) : '');
    if (a.sync_method === 'metadata') return trUi('m154', [a.sync_offset.toFixed(1)]);
    if (a.sync_method === 'audio-map' && a.sync_map?.length) return trUi('sync.map', [Math.min(...a.sync_map.map(p => p.d)).toFixed(2), Math.max(...a.sync_map.map(p => p.d)).toFixed(2), a.sync_map.length]);
    if (a.sync_method === 'none') return trUi('m155');
    return a.sync_confidence != null ? trUi('m156', [a.sync_confidence]) : trUi('m157');
  };
  const scopeLabel = { economy: [trUi('m158'), trUi('m159')], balanced: [trUi('m160'), trUi('m161')], full: [trUi('m162'), trUi('m163')] };
  const jpy = (c) => `¥${Number(c.estimated_jpy).toFixed(1)}`;
  const long = estimate && estimate.duration > 1800;

  // Windows Settings-style expanders: the header always shows the current value, so a collapsed group still reads at a glance
  let groupState = {};
  try {
    const savedGroups = JSON.parse(localStorage.getItem('vc.genGroups') ?? '{}');
    if (savedGroups && typeof savedGroups === 'object' && !Array.isArray(savedGroups)) groupState = savedGroups;
  } catch (error) { console.warn('Could not restore project panel state:', error); }
  const group = (key, title, body, { open = true, id = '', titleId = '' } = {}) => `
        <details class="setgroup" data-group="${key}" ${id ? `id="${id}"` : ''} ${(groupState[key] ?? open) ? 'open' : ''}>
          <summary><h3 ${titleId ? `id="${titleId}"` : ''}>${title}</h3><span class="caption group-sum" id="sum-${key}"></span></summary>
          <div class="stack setgroup-body">${body}</div>
        </details>`;
  // scene-card thumbnails are re-rendered in place after (re)creation, so the panel keeps its scroll position and unsaved inputs
  const cardAt = (t) => t < 60 ? trUi('m247', [t.toFixed(1)]) : fmt(t);
  const cardOrigin = (img) => (img.brand_path ?? assets.find(a => a.id === img.asset_id)?.path ?? trUi('m248')).split(/[\\/]/).pop();
  const cardThumbs = (made) => made.length ? `<div class="row" style="flex-wrap:wrap">${made.map((img, i) => {
    const revision = encodeURIComponent(img.path.split(/[\\/]/).at(-2) ?? '');
    return `<figure style="margin:0;width:120px"><img src="/api/projects/${encodeURIComponent(id)}/scene-cards/${i}?v=${revision}" alt="${trUi('card.imageAlt', [i + 1, esc(cardAt(img.source_t))])}" style="width:120px;height:90px;object-fit:contain"><figcaption class="caption">${esc(cardOrigin(img))} · ${esc(cardAt(img.source_t))}</figcaption></figure>`;
  }).join('')}</div><p class="caption">${trUi('m252', [made.length])}</p>` : '';
  const cardSkipNote = (made) => trUi('m264', [made.length ? trUi('m251', [made.length]) : '']);

  main.innerHTML = `
    <div class="fit-top">
    <div class="row" style="justify-content:space-between">
      <div class="row title-row" id="title-view"><h1 id="pname">${esc(d.project.name)}</h1><fluent-button id="rename" appearance="subtle" size="small">${trUi('m276')}</fluent-button></div>
      <form class="row title-row" id="title-edit" hidden>
        <fluent-text-input id="rename-input" maxlength="80" aria-label="${trUi('m127')}" aria-describedby="rename-note"></fluent-text-input>
        <fluent-button appearance="primary" type="submit">${trUi('m277')}</fluent-button><fluent-button id="rename-cancel" type="button">${trUi('m278')}</fluent-button>
        <span id="rename-note" class="caption">${trUi('m279')}</span>
      </form>
      ${lastJob ? `<fluent-anchor-button href="#/job/${esc(lastJob.id)}" appearance="subtle">${trUi('m164')}</fluent-anchor-button>` : ''}</div>
    <div id="renameMsg"></div>
    <p class="caption" id="pdir">${trUi('m280', [esc(d.project.directory)])}</p>
    <div class="video-language">
      <label>${trUi('video.language')} <select class="native" id="project-video-language" aria-describedby="video-language-help">${videoLanguageOptions(d.project.language ?? 'ja-JP')}</select></label>
      <p class="caption" id="video-language-help">${trUi('video.languageHelp')}</p><div id="video-language-message" role="status"></div>
    </div>
    <div class="grid cols-steps">
      <section class="card step-col" data-panel="source" aria-labelledby="h-src">
        <h2 id="h-src"><button type="button" class="step-toggle" aria-expanded="true" aria-controls="source-panel"><span>${trUi('m281')}</span><span class="step-toggle-icon" aria-hidden="true"></span></button></h2>
        <div class="step-content" id="source-panel">
        <div class="col-body">
        <div class="drop" id="drop">
          <p><b>${trUi('m282')}</b></p>
          <p class="caption">${trUi('m283')}</p>
          <input type="file" id="file" accept="video/*,.mkv" hidden>
          <fluent-button id="pick">${trUi('m284')}</fluent-button>
          <div id="upload" class="stack" style="margin-top:12px"></div>
        </div>
        <label class="caption meeting-new" style="display:block;margin-top:8px"><input type="checkbox" id="meetingNew"> <b>${trUi('meeting.label')}</b></label>
        <p class="caption">${trUi('meeting.newHelp')}</p>
        <details style="margin-top:12px"><summary class="caption">${trUi('m285')}</summary>
          <form id="byPath" class="row" style="margin-top:8px"><fluent-text-input id="path" placeholder="C:\\Videos\\stream.mp4" style="flex:1" aria-label="${trUi('m286')}"></fluent-text-input><fluent-button type="submit">${trUi('m287')}</fluent-button></form>
        </details>
        <div id="assetMsg"></div>
        ${assets.length > 1 ? `<p class="caption">${trUi('pip.help')}</p><p class="caption">${trUi('audioref.help')}</p>` : ''}
        ${assets.map((a, ai) => `
          <div class="asset">
            <div>
              ${assets.length > 1 ? assetChip(ai) : ''}<b id="asset-name-${esc(a.id)}">${esc((a.audio_repair?.original_path ?? a.meeting_view?.original_path ?? a.path).split(/[\\/]/).pop())}</b>
              <div class="caption">${fmt(a.media.duration)} · ${a.media.width}×${a.media.height} · ${a.media.fps.toFixed(2)}fps${a.media.vfr ? '（VFR）' : ''} · ${a.media.audio_channels ? trUi('m165') : trUi('m166')} · ${esc(a.media.video_codec)}</div>
              <div class="stack meeting-box">
                <label class="caption" style="display:flex;gap:6px;align-items:flex-start"><input type="checkbox" class="meeting" data-asset="${esc(a.id)}" ${a.meeting_recording ? 'checked' : ''}> ${trUi('meeting.label')}</label>
                ${a.meeting_recording ? `<label class="caption" style="display:flex;gap:6px;align-items:flex-start;margin-left:24px"><input type="checkbox" class="removeTiles" data-asset="${esc(a.id)}" ${a.keep_participants ? '' : 'checked'}> <span>${trUi('meeting.remove')}</span></label>
                <span class="caption" style="margin-left:24px">${a.keep_participants ? trUi('meeting.kept') : a.meeting_view ? trUi('meeting.cropped', [a.meeting_view.crop.w, a.meeting_view.crop.h, a.meeting_view.original_media.width, a.meeting_view.original_media.height]) : trUi('meeting.pending')}</span>` : ''}
              </div>
              ${a.warnings.map(w => `<div class="caption warn">${esc(serverText(w))}</div>`).join('')}
              <div class="audio-health" data-asset="${esc(a.id)}" data-pending="${a.media.audio_channels > 0 && !a.audio_health && !a.meeting_recording}" role="status" aria-live="polite"></div>
              ${assets.length > 1 ? `<div class="role-field"><span class="caption" id="role-label-${esc(a.id)}">${trUi('m167')}</span>
                <div class="role-pick" role="radiogroup" aria-labelledby="role-label-${esc(a.id)} asset-name-${esc(a.id)}" data-asset="${esc(a.id)}">${Object.entries(roleLabel).map(([k, v]) => {
                  const since = a.role === k && rolePicked?.asset === a.id && rolePicked.role === k ? performance.now() - rolePicked.t : Infinity;
                  return `<div class="role-opt${since < 2400 ? ' picked' : ''}" role="radio" aria-checked="${a.role === k}" tabindex="-1" data-role="${k}"${since < 2400 ? ` style="--since:${since.toFixed(0)}ms"` : ''}>${roleIcon(k)}<span>${v}</span></div>`;
                }).join('')}</div>
                ${a.role !== 'screen' && assets.some(o => o.id !== a.id && o.role === a.role) ? `<div class="caption warn" role="status">${trUi('role.dup')}</div>` : ''}</div>
                <label class="caption audio-ref"><input type="checkbox" class="aref" data-asset="${esc(a.id)}" ${a.id === mainAsset?.id ? 'checked' : ''}${a.media.audio_channels ? '' : ' disabled'}> ${trUi('audioref.label')}</label>
                <div class="row" style="margin:8px 0">
                <label class="caption">${trUi('m168')} <input class="native spk" type="number" min="1" max="8" style="width:64px" data-asset="${esc(a.id)}" value="${a.speaker ?? ''}" placeholder="${trUi('m169')}"></label>
                <label class="caption">${trUi('m170')} <input class="native off" type="number" step="0.001" style="width:96px" data-asset="${esc(a.id)}" value="${a.sync_offset ?? 0}"></label>
                <span class="caption">${esc(syncText(a))}</span></div>` : ''}
              ${a.role === 'screen' ? `<div class="stack"><span class="caption">${a.pip_scenes?.length ? trUi('pip.count', [a.pip_scenes.length]) : trUi('pip.auto')}</span>
                <div class="stack deck-box" data-asset="${esc(a.id)}">
                  ${a.deck ? `<span class="caption">${trUi('deck.status', [new Set(a.deck.slides.map(s => s.number)).size, a.slide_spans?.length ?? 0])}${a.deck.slides.some(s => s.step > 0) ? ` · ${trUi('deck.steps', [a.deck.slides.filter(s => s.step > 0).length])}` : ''}${a.deck.source === 'libreoffice' ? ` · ${trUi('deck.libreoffice')}` : ''}</span>
                    <fluent-button class="deck-del" data-asset="${esc(a.id)}">${trUi('deck.remove')}</fluent-button>`
                  : `<label class="caption">${trUi('deck.add')} ${filePicker(`<input type="file" class="deck-file" data-asset="${esc(a.id)}" accept=".pptx,.ppsx,.ppt,.pps,.zip" aria-label="${trUi('deck.add')}">`)}</label>`}
                  <span class="caption">${trUi('deck.help')}</span>
                  <div class="deck-msg" role="status" aria-live="polite"></div>
                </div>
                <fluent-button class="pip-scenes" data-asset="${esc(a.id)}">${trUi('pip.scenes')}</fluent-button>
                <div class="pip-scene-list stack" data-asset="${esc(a.id)}" aria-live="polite"></div></div>` : ''}
              <div style="margin-top:8px">${field(esc(getLanguage() === 'ja' ? d.rights_statement : trUi('rights.statement')), `<fluent-checkbox slot="input" class="rights" data-asset="${esc(a.id)}" ${rights.has(a.id) ? 'checked disabled' : ''}></fluent-checkbox>`)}</div>
            </div>
            <fluent-badge appearance="tint" color="${rights.has(a.id) ? 'success' : 'warning'}">${rights.has(a.id) ? trUi('m171') : trUi('m172')}</fluent-badge>
          </div>`).join('')}
        ${assets.length ? '<div id="layoutPreview" aria-live="polite"></div>' : ''}
        </div>
        </div>
      </section>
      <section class="card step-col" data-panel="pattern" aria-labelledby="h-pat">
        <h2 id="h-pat"><button type="button" class="step-toggle" aria-expanded="true" aria-controls="pattern-panel"><span>${trUi('m288')}</span><span class="step-toggle-icon" aria-hidden="true"></span></button></h2>
        <div class="step-content" id="pattern-panel">
        <div class="col-body stack">
        <p class="caption">${trUi('patterns.multiHelp')}</p>
        <div class="grid" id="presets" role="group" aria-label="${trUi('m289')}">
          ${mainPresets.map(p => `
            <div class="card selectable preset ${p.available ? '' : 'disabled'} ${selectedIds.includes(p.id) ? 'selected' : ''}" style="padding:16px">
              <div class="preset-radio" role="checkbox" aria-checked="${selectedIds.includes(p.id)}" aria-disabled="${!p.available}" tabindex="${p.available ? '0' : '-1'}" data-id="${esc(p.id)}">
              <div class="card-head"><span><span class="pid">${esc(p.id)}</span> <b>${esc(p.name)}</b></span>
                <span class="badges"><fluent-badge appearance="tint" color="informative">${esc(p.genre)}</fluent-badge>${p.available ? `<fluent-badge appearance="tint" color="brand">${trUi('m173', [p.target.duration_sec[0], p.target.duration_sec[1]])}</fluent-badge>` : `<fluent-badge appearance="tint" color="subtle">${trUi('m174')}</fluent-badge>`}</span></div>
              ${p.card || layoutIcon(p) ? `<div class="lp-card-row">${layoutIcon(p)}${p.card ? `<dl class="facts"><dt>${trUi('m175')}</dt><dd>${esc(p.card.opening)}</dd><dt>${trUi('m176')}</dt><dd>${esc(p.card.tempo)}</dd><dt>${trUi('m177')}</dt><dd>${esc(p.card.telop)}</dd><dt>${trUi('m178')}</dt><dd>${esc(p.card.sound)}</dd></dl>` : ''}</div>` : ''}
              ${p.available ? '' : `<div class="caption">${esc(p.unavailable_reason)}</div>`}
              </div>
              <div class="caption">${trUi('m179', [p.examples.map(x => `<a href="${esc(x.url)}" target="_blank" rel="noopener noreferrer">${esc(x.title)}</a>`).join(' / ')])}</div>
            </div>`).join('')}
        </div>
        <p class="caption" id="shortOnlyNote" ${opts.short === 'only' && shortPreset ? '' : 'hidden'}>${trUi('short.onlyNote')}</p>
        ${shortPreset ? `<section class="card stack" aria-labelledby="short-title" style="padding:16px">
          <h3 id="short-title">${trUi('short.title')}</h3>
          <fluent-radio-group id="shortMode" orientation="vertical" aria-labelledby="short-title" aria-describedby="short-help" value="${esc(opts.short)}">
            ${field(trUi('short.off'), '<fluent-radio slot="input" value="off"></fluent-radio>')}
            ${field(trUi('short.with'), '<fluent-radio slot="input" value="with"></fluent-radio>')}
            ${field(trUi('short.only'), '<fluent-radio slot="input" value="only"></fluent-radio>')}
          </fluent-radio-group>
          <label class="caption" id="shortCountRow" ${opts.short === 'off' ? 'hidden' : ''}>${trUi('short.count')} <input class="native" type="number" id="shortCount" min="1" max="30" step="1" required value="${esc(opts.short_count)}" style="width:72px" aria-label="${trUi('short.count')}" aria-describedby="shortCountError"> ${trUi('short.countUnit')}</label>
          <p class="caption warnc" id="shortCountError" role="status" hidden>${trUi('short.countInvalid')}</p>
          <p class="caption" id="short-help">${trUi('short.help', [shortPreset.target.duration_sec[0], shortPreset.target.duration_sec[1]])}</p>
        </section>` : ''}
        </div>
        </div>
      </section>
      <section class="card step-col" data-panel="settings" aria-labelledby="h-gen">
        <h2 id="h-gen"><button type="button" class="step-toggle" aria-expanded="true" aria-controls="settings-panel"><span>${trUi('m290')}</span><span class="step-toggle-icon" aria-hidden="true"></span></button></h2>
        <div class="step-content" id="settings-panel">
        <div id="settingsSaveMsg" aria-live="polite"></div>
        <p class="caption" id="shortSettingsNote" hidden>${trUi('short.settingsNote')}</p>
        <div class="col-body stack" style="gap:var(--s8)">
        ${group('clarity', trUi('clarity.title'), `
          ${field(trUi('clarity.label'), `<fluent-switch slot="input" id="speechClarity" aria-describedby="speechClarityHelp" ${opts.speech_clarity ? 'checked' : ''}></fluent-switch>`)}
          <p class="caption" id="speechClarityHelp">${trUi('clarity.help')}</p>`, { titleId: 'clarity-title' })}
        ${trimMain ? group('trim', trUi('trim.title'), `
          <p class="caption">${trUi('trim.help')}</p>
          <p class="caption">${trUi('trim.cost')}</p>
          <video id="trim-player" controls preload="none" src="/api/assets/${encodeURIComponent(trimMain.id)}/source-preview" style="width:100%;max-width:480px" aria-label="${trUi('trim.title')}"></video>
          <div class="row"><label>${trUi('pip.start')} <input class="native" id="trim-start" type="number" min="0" max="${trimMain.media.duration}" step="0.01" value="${savedTrim?.start ?? 0}"></label>
            <label>${trUi('pip.end')} <input class="native" id="trim-end" type="number" min="0" max="${trimMain.media.duration}" step="0.01" value="${savedTrim?.end ?? trimMain.media.duration}"></label></div>
          <div class="row"><fluent-button id="trim-current-start">${trUi('trim.currentStart')}</fluent-button><fluent-button id="trim-current-end">${trUi('trim.currentEnd')}</fluent-button></div>
          <div class="row"><fluent-button id="trim-preview-start">${trUi('trim.previewStart')}</fluent-button><fluent-button id="trim-preview-end">${trUi('trim.previewEnd')}</fluent-button></div>
          <fluent-button id="trim-analyze">${trUi('trim.analyze')}</fluent-button>
          <div id="trim-analysis" class="stack" aria-live="polite"></div>
          <fluent-button id="trim-suggest" disabled>${trUi('trim.suggest')}</fluent-button>
          <fluent-button id="trim-auto">${trUi('trim.auto')}</fluent-button>
          <fluent-button id="trim-save">${trUi('trim.save')}</fluent-button>
          <fluent-button id="trim-reset">${trUi('trim.reset')}</fluent-button>
          <div id="trim-message" role="status">${savedTrim ? info(trUi('trim.saved', [savedTrim.start, savedTrim.end])) : d.project.body_trim ? info(trUi('trim.mainChanged'), 'warning') : ''}</div>
        `, { open: !!d.project.body_trim, titleId: 'trim-title' }) : ''}
        ${group('output', trUi('out.title'), `
          <fluent-radio-group id="orientation" orientation="vertical" aria-labelledby="orientationTitle" value="${esc(opts.orientation)}">
            ${field(orientationLabel('auto'), '<fluent-radio slot="input" value="auto"></fluent-radio>')}
            ${field(trUi('out.portrait'), '<fluent-radio slot="input" value="portrait"></fluent-radio>')}
            ${field(trUi('out.landscape'), '<fluent-radio slot="input" value="landscape"></fluent-radio>')}
          </fluent-radio-group>
          <p class="caption">${trUi('out.help')}</p>
          ${field(trUi('peopleFocus.label'), `<fluent-switch slot="input" id="peopleFocus" aria-describedby="peopleFocusHelp" ${opts.people_focus ? 'checked' : ''}></fluent-switch>`)}
          <p class="caption" id="peopleFocusHelp">${trUi('peopleFocus.help')}</p>`, { titleId: 'orientationTitle' })}
        ${group('series', trUi('m180'), `
          ${field(trUi('m181'), `<fluent-switch slot="input" id="seriesSw" ${opts.series ? 'checked' : ''}></fluent-switch>`)}
          <fieldset class="series-by" aria-describedby="seriesInfo"><legend class="caption">${trUi('m182')}</legend>
            <label class="caption"><input type="radio" name="seriesBy" value="parts" ${opts.series_by === 'parts' ? 'checked' : ''}> ${trUi('m183')} <input class="native" type="number" id="partCount" min="2" max="20" step="1" value="${esc(opts.parts)}" style="width:64px" aria-label="${trUi('m184')}"> ${trUi('m185')}</label>
            <label class="caption"><input type="radio" name="seriesBy" value="minutes" ${opts.series_by !== 'parts' ? 'checked' : ''}> ${trUi('m186')} <input class="native" type="number" id="partMin" min="1" max="60" step="0.5" value="${esc(opts.part_minutes)}" style="width:72px" aria-label="${trUi('m187')}"> ${trUi('m188')}</label>
          </fieldset>
          <p class="caption" id="seriesInfo" aria-live="polite"></p>
          <details class="help" id="seriesHow"><summary class="caption">${trUi('m189')}</summary>
            <p class="caption">${trUi('m190')}</p></details>`)}
        ${group('scope', trUi('m191'), `
          <div class="grid" id="scopes" role="radiogroup" aria-label="${trUi('m197')}">
            ${(estimate?.scopes ?? [{ scope: 'economy' }, { scope: 'balanced' }, { scope: 'full' }]).map(s => `
              <div class="card selectable scope ${s.scope === opts.scope ? 'selected' : ''}" role="radio" aria-checked="${s.scope === opts.scope}" tabindex="-1" data-scope="${s.scope}">
                <b>${scopeLabel[s.scope][0]}</b>${s.cost ? `<span class="caption">${trUi('m192', [Math.round(s.share * 100)])}</span><fluent-badge appearance="tint" color="brand" class="scope-cost">${trUi('m193', [jpy(s.cost)])}</fluent-badge>` : ''}
                <span class="sr-only">${scopeLabel[s.scope][1]}</span>
              </div>`).join('')}
          </div>
          <p class="caption" id="scopeDesc" aria-hidden="true">${scopeLabel[opts.scope]?.[1] ?? ''}</p>
          <p class="caption">${estimate ? (long ? trUi('m194') : trUi('m195')) : trUi('m196')}</p>`, { id: 'scopeBox' })}
        ${group('proper-nouns', `${trUi('m295')} <span class="caption">（<span id="properNounCount"></span>${trUi('m293')}</span>`, `
          <p class="caption">${trUi('m296')}</p>
          <div id="properNounRows" class="stack"></div>
          <div class="row"><fluent-button id="addProperNoun" type="button" size="small">${trUi('m297')}</fluent-button><fluent-button id="saveProperNouns" type="button" appearance="primary" size="small">${trUi('m277')}</fluent-button></div>
          <div id="properNounsMsg" role="status" aria-live="polite"></div>`,
          { open: false, id: 'properNounsDetails', titleId: 'proper-nouns-heading' })}
        ${group('sound', trUi('m178'), `
          <label class="caption">BGM <select class="native" id="bgm">
            <option value="auto" ${opts.bgm === 'auto' ? 'selected' : ''}>${trUi('m215')}</option><option value="none" ${opts.bgm === 'none' ? 'selected' : ''}>${trUi('m041')}</option>
            <option value="scene" ${opts.bgm === 'scene' ? 'selected' : ''}>${trUi('m216', [registeredBgm.length ? trUi('m198', [registeredBgm.length]) : trUi('m199')])}</option>
            ${bgmList.map(b => `<option value="${esc(b.id)}" ${opts.bgm === b.id ? 'selected' : ''}>${trUi('m201', [esc(b.name), b.source === 'user' ? trUi('m200') : b.source === 'shared' ? trUi('bgm.sharedTag') : '', b.bpm ? ` ${Math.round(b.bpm)}BPM` : ''])}</option>`).join('')}
          </select></label>
          <p class="caption">${trUi('m217')}</p>
          ${field(trUi('m202'), `<fluent-switch slot="input" id="sfx" ${opts.sfx ? 'checked' : ''}></fluent-switch>`)}
          <label class="caption">${trUi('m219')}<input type="text" class="native" id="maskWords" maxlength="400" style="display:block;width:100%;margin-top:4px" value="${esc(opts.mask_words.join('、'))}" placeholder="${trUi('m220')}"></label>
          ${gapRelevant ? `<div id="gapCutBox">
            <label class="caption">${trUi('gapCut.title')} <select class="native" id="gapCut">
              ${['keep', 'all', 'selected'].map(m => `<option value="${m}" ${opts.audio_gap_cut === m ? 'selected' : ''}>${{ keep: trUi('gapCut.keep'), all: trUi('gapCut.all'), selected: trUi('gapCut.selected') }[m]}</option>`).join('')}
            </select></label>
            <p class="caption">${trUi('gapCut.help')}</p>
            <div id="gapList" ${opts.audio_gap_cut === 'selected' ? '' : 'hidden'}>${gapList.length ? gapList.map(x => `<label class="caption" style="display:block"><input type="checkbox" data-gap="${esc(x.id)}" ${opts.audio_gap_ids.includes(x.id) ? 'checked' : ''}> ${esc(trUi('gapCut.item', [assets.length > 1 ? x.a.path.split(/[\\/]/).pop() : '', x.g.channel === 0 ? 'L' : 'R', gapClock(x.g.t0), Math.round((x.g.t1 - x.g.t0) * 1000)]))}</label>`).join('') : `<p class="caption">${trUi('gapCut.none')}</p>`}</div>
          </div>` : ''}
          <details ${userBgm.length ? 'open' : ''}><summary class="caption">${trUi('m221', [userBgm.length ? trUi('m207', [userBgm.length]) : trUi('m208')])}</summary>
            ${userBgm.length ? `<ul class="notes bgm-list">${userBgm.map(b => `<li>${bgmItem(b)}
              <fluent-button size="small" appearance="subtle" data-share-bgm="${esc(b.id)}" aria-label="${trUi('bgm.shareLabel', [esc(b.name)])}">${trUi('bgm.share')}</fluent-button>
              <fluent-button size="small" appearance="subtle" data-del-bgm="${esc(b.id)}" aria-label="${trUi('m212', [esc(b.name)])}">${trUi('m213')}</fluent-button></li>`).join('')}</ul>` : ''}
            <form id="bgmForm" class="stack" style="margin-top:8px">
              ${filePicker(`<input type="file" id="bgmFile" accept="audio/*,.mp3,.wav,.m4a,.aac,.flac,.ogg" multiple aria-label="${trUi('m222')}">`)}
              ${field(trUi('m214'), '<fluent-checkbox slot="input" id="bgmRights"></fluent-checkbox>')}
              <div><fluent-button type="submit" size="small">${trUi('m223')}</fluent-button></div>
              <p class="caption">${trUi('m224')}</p>
              <div id="bgmMsg" aria-live="polite"></div>
            </form></details>
          ${field(trUi('bgm.useShared', [sharedBgm.length]), `<fluent-switch slot="input" id="useSharedBgm" ${opts.use_shared_bgm ? 'checked' : ''}></fluent-switch>`)}
          <details ${sharedBgm.length && opts.use_shared_bgm ? 'open' : ''}><summary class="caption">${trUi('bgm.sharedTitle', [sharedBgm.length ? trUi('m207', [sharedBgm.length]) : trUi('m208')])}</summary>
            <p class="caption">${trUi('bgm.sharedHelp')}</p>
            ${sharedBgm.length ? `<ul class="notes bgm-list">${sharedBgm.map(b => `<li>${bgmItem(b)}
              <fluent-button size="small" appearance="subtle" data-del-shared="${esc(b.id)}" aria-label="${trUi('bgm.sharedRemoveLabel', [esc(b.name)])}">${trUi('bgm.sharedRemove')}</fluent-button></li>`).join('')}</ul>` : ''}
            <form id="sharedBgmForm" class="stack" style="margin-top:8px">
              ${filePicker(`<input type="file" id="sharedBgmFile" accept="audio/*,.mp3,.wav,.m4a,.aac,.flac,.ogg" multiple aria-label="${trUi('bgm.sharedFile')}">`)}
              ${field(trUi('m214'), '<fluent-checkbox slot="input" id="sharedBgmRights"></fluent-checkbox>')}
              <div><fluent-button type="submit" size="small">${trUi('bgm.sharedAdd')}</fluent-button></div>
              <div id="sharedBgmMsg" aria-live="polite"></div>
            </form></details>`)}
        ${group('speaker', trUi('speaker.sectionTitle'), `
          <div id="speakerIntroduction" class="stack"></div>`, { open: false })}
        ${group('engage', trUi('engageImage.title'), `
          ${field(trUi('engageImage.choice'), `<fluent-switch slot="input" id="engageImageChoice" aria-describedby="engage-image-help" ${opts.make_engage_image ? 'checked' : ''}></fluent-switch>`)}
          <p class="caption" id="engage-image-help">${trUi('engageImage.help')}</p>`, { titleId: 'engage-image-title' })}
        ${group('pack', trUi('m225'), `
          ${(() => {
            const sign = (v, d) => v == null || Number.isNaN(v) ? '—' : `${v >= 0 ? '+' : ''}${Number(v).toFixed(d)}`;
            const enh = (x) => {
              const e = x?.enhancement; if (!e) return '';
              const g = e.gain ? trUi('m226', [sign(e.gain.vmaf, 1), sign(e.gain.xpsnr, 2)]) : '';
              return e.path ? `<br><span class="caption pass">${trUi('m227', [e.width, e.height, esc(e.device), Math.round(e.seconds), esc(g)])}</span>` : `<br><span class="caption">→ ${esc(serverText(e.note))}（${esc(g)}）</span>`;
            };
            const f = (x) => x ? trUi('m229', [esc(x.path.split(/[\\/]/).pop()), x.width, x.height, Number(x.duration).toFixed(1), x.upscale > 1.05 && !x.enhancement?.path ? trUi('m228', [x.upscale]) : '', enh(x)]) : trUi('m230');
            // a kit can hold 9:16 and 16:9 bumpers; the export picks the one closest to the output shape
            const land = (x, y) => y && y.path !== x?.path ? `<br>${trUi('kit.landscape')}: ${f(y)}` : '';
            const pending = [kitView.opening, kitView.closing, kitView.opening_landscape, kitView.closing_landscape].filter(x => x?.needs && !x.enhancement?.path);
            return `<p class="caption" id="kitInfo">${trUi('m235', [f(kitView.opening)])}${land(kitView.opening, kitView.opening_landscape)}<br>${trUi('m236', [f(kitView.closing)])}${land(kitView.closing, kitView.closing_landscape)}<br>${trUi('m237', [kitView.card_images ? trUi('m231', [kitView.card_images]) : trUi('m232')])}</p>
              <div id="enhStatus" aria-live="polite"></div>
              ${pending.length && kitView.enhance?.state !== 'running' && !pending.every(x => x.enhancement) ? `<p class="caption warnc">${trUi('m233')}<fluent-button size="small" id="enhanceBtn">${trUi('m234')}</fluent-button></p>` : ''}`;
          })()}
          <div class="stack" id="shortBumpers">
          ${field(trUi('m238'), `<fluent-switch slot="input" id="openingSw" ${opts.opening ? 'checked' : ''} ${kitView.opening ? '' : 'disabled'}></fluent-switch>`)}
          ${field(trUi('m239'), `<fluent-switch slot="input" id="closingSw" ${opts.closing ? 'checked' : ''} ${kitView.closing ? '' : 'disabled'}></fluent-switch>`)}
          ${field(trUi('m240'), `<fluent-switch slot="input" id="cardsSw" ${opts.scene_cards ? 'checked' : ''}></fluent-switch>`)}
          </div>
          ${field(trUi('sceneDescription.title'), `<fluent-switch slot="input" id="sceneDescriptionsSw" aria-describedby="sceneDescriptionsHelp" ${opts.scene_descriptions ? 'checked' : ''}></fluent-switch>`)}
          <p class="caption" id="sceneDescriptionsHelp">${trUi('sceneDescription.help')}</p>
          <label class="caption" id="programNameRow" style="margin-left:16px" ${opts.scene_descriptions ? '' : 'hidden'}>${trUi('sceneDescription.program')}<input type="text" class="native" id="programName" maxlength="40" style="display:block;width:100%;margin-top:4px" value="${esc(opts.program_name)}" placeholder="${trUi('sceneDescription.programPlaceholder')}"></label>
          ${field(trUi('agenda.title'), `<fluent-switch slot="input" id="todayAgendaSw" aria-describedby="todayAgendaHelp" ${opts.today_agenda ? 'checked' : ''}></fluent-switch>`)}
          <p class="caption" id="todayAgendaHelp">${trUi('agenda.help')}</p>
          ${field(trUi('recap.title'), `<fluent-switch slot="input" id="chapterRecapSw" aria-describedby="chapterRecapHelp" ${opts.chapter_recap ? 'checked' : ''}></fluent-switch>`)}
          <p class="caption" id="chapterRecapHelp">${trUi('recap.help')}</p>
          ${field(trUi('m203'), `<fluent-switch slot="input" id="tsukkomi" ${opts.tsukkomi ? 'checked' : ''}></fluent-switch>`)}
          <div class="stack" id="tsukkomiStyleBox" style="margin-left:16px" ${opts.tsukkomi ? '' : 'hidden'}>
            <span class="caption" id="tsukkomiStyleLabel">${trUi('m218')}</span>
            <fluent-radio-group id="tsukkomiStyle" orientation="vertical" aria-labelledby="tsukkomiStyleLabel" value="${esc(opts.tsukkomi_style)}" ${opts.tsukkomi ? '' : 'disabled'}>
              ${field(trUi('m204'), '<fluent-radio slot="input" value="auto"></fluent-radio>')}
              ${field(trUi('m205'), '<fluent-radio slot="input" value="telop"></fluent-radio>')}
              ${field(trUi('m206'), '<fluent-radio slot="input" value="card"></fluent-radio>')}
            </fluent-radio-group>
          </div>
          <details id="shortKit"><summary class="caption">${kitView.registered ? trUi('m241') : trUi('m242')}</summary>
            <form id="kitForm" class="stack" style="margin-top:8px">
              <p class="caption">${trUi('m265')}</p>
              <fluent-text-input id="kitPath" placeholder="C:\\Work\\HubRadio\\OpeningClosing" value="${esc(kitView.kit?.sources?.[0] ?? '')}" aria-label="${trUi('m266')}"></fluent-text-input>
              <fluent-button id="kitBrowse" type="button" size="small">${trUi('m088')}</fluent-button>
              <label class="caption">${trUi('m267')} <input class="native" type="number" id="kitCardSec" min="2" max="3" step="0.1" value="${esc(Math.max(2, Math.min(3, kitView.kit?.card_sec ?? 2.5)))}" style="width:72px"></label>
              ${field(trUi('m243'), `<fluent-checkbox slot="input" id="kitUpscale" ${kitView.kit?.upscale === false ? '' : 'checked'}></fluent-checkbox>`)}
              ${field(trUi('m244'), '<fluent-checkbox slot="input" id="kitRights"></fluent-checkbox>')}
              <div class="row"><fluent-button type="submit" size="small">${trUi('m268')}</fluent-button>${kitView.registered ? `<fluent-button size="small" id="kitClear" type="button">${trUi('m245')}</fluent-button>` : ''}</div><div id="kitMsg"></div>
            </form></details>
          <div class="stack" id="shortCardImages" style="margin-top:4px">
            <b id="cardMakeLabel">${trUi('m269')}</b>
            <details class="help"><summary class="caption">${trUi('m270')}</summary>
            <p class="caption">${trUi('m271')}</p></details>
            ${(() => {
              if (kitView.card_images) return `<p class="caption">${trUi('m246')}</p>`;
              const made = d.project.scene_card_images ?? [];
              const make = d.project.make_scene_card_images ?? made.length > 0;
              const name = (p) => esc(p.split(/[\\/]/).pop());
              const bumpers = (kitView.kit?.files ?? []).filter(f => f.kind === 'opening' || f.kind === 'closing');
              const videos = assets.filter(a => a.media.duration > 0);
              const previousSource = made[0]?.brand_path ? `brand:${made[0].brand_path}` : made[0]?.asset_id ? `asset:${made[0].asset_id}` : null;
              const sources = [
                ...videos.map(a => ({ value: `asset:${a.id}`, label: `${name(a.path)}${rights.has(a.id) ? '' : trUi('m253')}`, group: 'project' })),
                ...bumpers.map(f => ({ value: `brand:${f.path}`, label: trUi('m257', [f.kind === 'opening' ? trUi('m255') : trUi('m256'), name(f.path), f.width, f.height, Number(f.duration).toFixed(1)]), group: 'brand' })),
              ];
              const sourceOptions = ['project', 'brand'].map(group => {
                const items = sources.filter(source => source.group === group);
                if (!items.length) return '';
                const label = group === 'project' ? trUi('m254') : trUi('m258');
                return `<optgroup label="${label}">${items.map(source => `<option value="${esc(source.value)}" ${source.value === previousSource ? 'selected' : ''}>${esc(source.label)}</option>`).join('')}</optgroup>`;
              }).join('');
              return `<fluent-radio-group id="cardMake" orientation="horizontal" aria-labelledby="cardMakeLabel" value="${make ? 'make' : 'skip'}">
                  ${field(trUi('m249'), '<fluent-radio slot="input" value="make"></fluent-radio>')}
                  ${field(trUi('m250'), '<fluent-radio slot="input" value="skip"></fluent-radio>')}
                </fluent-radio-group>
                <p class="caption" id="cardSkipNote" ${make ? 'hidden' : ''}>${cardSkipNote(made)}</p>
                <div class="stack" id="cardMakeBody" ${make ? '' : 'hidden'}>
                <div class="stack" id="cardThumbs" ${made.length ? '' : 'hidden'}>${cardThumbs(made)}</div>
                  <label class="caption">${trUi('m260')}
                    <select class="native" id="cardSource" aria-label="${trUi('m261')}">
                      ${sourceOptions}
                    </select>
                  </label>
                  <label class="caption">${trUi('m262')} <input class="native" type="number" id="cardCount" min="2" max="6" step="1" value="${made.length ? Math.max(2, made.length) : 4}" style="width:72px"></label>
                  <fluent-button id="makeCards" size="small" ${sources.length ? '' : 'disabled'}>${trUi(made.length ? 'card.recreate' : 'm263')}</fluent-button>
                  <p class="caption" id="cardRecreateHelp" ${made.length ? '' : 'hidden'}>${trUi('card.recreateHelp')}</p>
                  ${sources.length ? '' : `<p class="caption">${trUi('m259')}</p>`}
                </div>`;
            })()}
            <div id="cardImageMsg" aria-live="polite"></div>
          </div>`, { open: false })}
        ${group('analysis', trUi('m272'), `
          <fluent-radio-group id="analysisReuse" orientation="vertical" aria-labelledby="analysisLabel" aria-describedby="analysisInfo" value="reuse">
            ${field(trUi('m273'), '<fluent-radio slot="input" value="reuse"></fluent-radio>')}
            ${field(trUi('m274'), '<fluent-radio slot="input" value="redo"></fluent-radio>')}
            ${field(trUi('analysis.none'), '<fluent-radio slot="input" value="none"></fluent-radio>')}
          </fluent-radio-group>
          <p class="caption" id="analysisInfo" aria-live="polite"></p>`, { id: 'analysisBox', titleId: 'analysisLabel' })}
        </div>
        <div class="col-foot">
          <div id="transmission">${transmissionCompact(settings)}</div>
          ${estimate ? `<details class="help" id="costInfo"><summary class="caption">${trUi('m275')}</summary><p class="caption" id="costLine"></p></details>` : ''}
          <p class="caption" id="clarityEstimate" role="status" hidden></p>
          <div id="genMsg"></div>
          <div class="row">
            <fluent-button appearance="primary" id="gen" ${notReady ? 'aria-describedby="genHint"' : ''}>${trUi('m291')}</fluent-button>
            ${estimate ? '<span class="caption" id="costShort"></span>' : ''}
            ${notReady ? `<span class="caption warnc" id="genHint">${notReady}</span>` : ''}
          </div>
        </div>
        </div>
      </section>
    </div>
    </div>
    <section class="card" id="patterns" aria-labelledby="patterns-h" style="margin-top:16px">
      <h2 id="patterns-h">${trUi('m292')} <span class="caption">（<span id="patternCount">0</span>${trUi('m293')}</span></h2>
      <p class="caption">${trUi('m294')}</p>
      <div id="patternList"></div>
      <div id="patternMsg" role="status" aria-live="polite"></div>
    </section>`;
  document.body.classList.add('fit');
  const panels = $$('.cols-steps > .step-col');
  const saveGroupState = () => {
    try { localStorage.setItem('vc.genGroups', JSON.stringify(groupState)); }
    catch (error) { console.warn('Could not save project panel state:', error); }
  };
  const setPanelOpen = (panel, open, persist = true) => {
    const button = $('.step-toggle', panel);
    panel.classList.toggle('is-collapsed', !open);
    button.setAttribute('aria-expanded', String(open));
    $('.step-content', panel).hidden = !open;
    groupState[`panel-${panel.dataset.panel}`] = open;
    $('.fit-top').classList.toggle('all-collapsed', panels.every(p => p.classList.contains('is-collapsed')));
    if (persist) saveGroupState();
  };
  panels.forEach(panel => {
    const button = $('.step-toggle', panel);
    setPanelOpen(panel, groupState[`panel-${panel.dataset.panel}`] !== false, false);
    button.addEventListener('click', () => setPanelOpen(panel, button.getAttribute('aria-expanded') !== 'true'));
  });
  const hasUnsavedTrim = () => {
    if (!trimMain) return false;
    const trim = d.project.body_trim, start = $('#trim-start').value, end = $('#trim-end').value;
    return !!(trim && trim.asset_id !== trimMain.id) || start === '' || end === '' ||
      !Number.isFinite(Number(start)) || !Number.isFinite(Number(end)) ||
      Number(start) !== (trim?.start ?? 0) || Number(end) !== (trim?.end ?? trimMain.media.duration);
  };
  loadPatterns(id, presets, patterns);
  $('#project-video-language').addEventListener('change', async e => {
    const select = e.currentTarget, previous = d.project.language ?? 'ja-JP';
    select.disabled = true;
    try {
      const p = await api(`/api/projects/${id}`, { method: 'PATCH', body: { language: select.value } });
      d.project.language = p.language;
      if (p.directory !== d.project.directory) { d.project.directory = p.directory; $('#pdir').textContent = trUi('m280', [p.directory]); }
      $('#video-language-message').innerHTML = info(trUi('video.saved'), 'success');
    } catch (err) {
      select.value = previous;
      $('#video-language-message').innerHTML = errorBar(err);
    } finally { select.disabled = false; }
  });

  let properNouns = (localeDraft?.projectId === id ? localeDraft.properNouns : d.project.proper_nouns ?? []).map(n => ({ ...n, variants: n.variants ?? [] }));
  localeDraft = null;
  const properNounTypes = { person: trUi('m298'), place: trUi('m299'), organization: trUi('m300'), product: trUi('m301'), other: trUi('m302') };
  const renderProperNouns = () => {
    $('#properNounCount').textContent = String(properNouns.length);
    $('#properNounRows').innerHTML = properNouns.length ? properNouns.map((n, i) => `
      <fieldset class="proper-noun-row">
        <legend class="caption">${trUi('m303', [i + 1])}</legend>
        <div class="row">
          <label class="caption">${trUi('m304')} <select class="native" data-proper-index="${i}" data-proper-field="type">${Object.entries(properNounTypes).map(([v, label]) => `<option value="${v}" ${n.type === v ? 'selected' : ''}>${label}</option>`).join('')}</select></label>
          <label class="caption">${trUi('m305')} <input class="native" data-proper-index="${i}" data-proper-field="display_text" maxlength="100" value="${esc(n.display_text)}" placeholder="${trUi('m306')}"></label>
          <label class="caption">${trUi('m307')} <input class="native" data-proper-index="${i}" data-proper-field="reading" maxlength="100" value="${esc(n.reading)}" placeholder="${trUi('m308')}"></label>
          <label class="caption">${trUi('m309')} <input class="native proper-variants" data-proper-index="${i}" data-proper-field="variants" maxlength="1000" value="${esc(n.variants.join('、'))}" placeholder="${trUi('m310')}"></label>
          <fluent-button type="button" size="small" appearance="subtle" class="removeProperNoun" data-proper-index="${i}" aria-label="${trUi('m311', [i + 1])}">${trUi('m122')}</fluent-button>
        </div>
      </fieldset>`).join('') : `<p class="caption">${trUi('m312')}</p>`;
  };
  renderProperNouns();
  $('#addProperNoun').addEventListener('click', () => {
    properNouns.push({ display_text: '', reading: '', variants: [], type: 'person' });
    renderProperNouns();
    $('#properNounRows fieldset:last-child [data-proper-field="display_text"]')?.focus();
  });
  const updateProperNoun = e => {
    const el = e.target.closest('[data-proper-index][data-proper-field]');
    if (!el) return;
    const row = properNouns[Number(el.dataset.properIndex)];
    row[el.dataset.properField] = el.dataset.properField === 'variants'
      ? el.value.split(/[,、，\n]/).map(v => v.trim()).filter(Boolean)
      : el.value;
  };
  $('#properNounRows').addEventListener('input', updateProperNoun);
  $('#properNounRows').addEventListener('change', updateProperNoun);
  $('#properNounRows').addEventListener('click', e => {
    const button = e.target.closest('.removeProperNoun');
    if (!button) return;
    properNouns.splice(Number(button.dataset.properIndex), 1);
    renderProperNouns();
  });
  $('#saveProperNouns').addEventListener('click', async () => {
    const button = $('#saveProperNouns'), msg = $('#properNounsMsg');
    button.disabled = true;
    try {
      const p = await api(`/api/projects/${encodeURIComponent(id)}/proper-nouns`, { method: 'PUT', body: { proper_nouns: properNouns } });
      properNouns = (p.proper_nouns ?? []).map(n => ({ ...n, variants: n.variants ?? [] }));
      d.project.proper_nouns = properNouns;
      renderProperNouns();
      msg.innerHTML = info(trUi('m313'), 'success');
    } catch (e) { msg.innerHTML = errorBar(e); }
    finally { button.disabled = false; }
  });

  const titleView = $('#title-view'), titleEdit = $('#title-edit'), nameInput = $('#rename-input');
  let renaming = false;
  const showTitleEditor = (on) => {
    titleView.hidden = on; titleEdit.hidden = !on;
    if (on) { nameInput.value = d.project.name; requestAnimationFrame(() => { nameInput.focus(); nameInput.select?.(); }); }
    else { $('#renameMsg').innerHTML = ''; $('#rename').focus(); }
  };
  const saveName = async () => {
    if (renaming) return;
    renaming = true;
    try {
      const p = await api(`/api/projects/${id}`, { method: 'PATCH', body: { name: nameInput.value ?? '' } });
      d.project.name = p.name;
      d.project.directory = p.directory;
      $('#pname').textContent = p.name;
      $('#pdir').textContent = trUi('m280', [p.directory]);
      showTitleEditor(false);
    } catch (e) { $('#renameMsg').innerHTML = errorBar(e); nameInput.focus(); }
    finally { renaming = false; }
  };
  $('#rename').addEventListener('click', () => showTitleEditor(true));
  $('#rename-cancel').addEventListener('click', () => showTitleEditor(false));
  titleEdit.addEventListener('submit', (ev) => { ev.preventDefault(); saveName(); });
  nameInput.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') { e.preventDefault(); showTitleEditor(false); }
    else if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); saveName(); }
  });

  let saveChain = Promise.resolve(), saveRevision = 0, maskSaveTimer;
  flushLocaleWrites = async () => { clearTimeout(maskSaveTimer); return await saveOpts(); };
  const saveOpts = (delay = 0) => {
    updateSums();
    const revision = ++saveRevision;
    const settings = { ...opts, speaker_introduction: structuredClone(opts.speaker_introduction), preset_id: selected, preset_ids: [...selectedIds] };
    const status = $('#settingsSaveMsg');
    status.textContent = trUi('m314');
    const save = async () => {
      if (delay) await new Promise(resolve => setTimeout(resolve, delay));
      try {
        await api(`/api/projects/${id}/generation-settings`, { method: 'PUT', body: settings });
        if (revision === saveRevision) status.textContent = trUi('m315');
        return true;
      } catch (e) {
        if (revision === saveRevision) {
          if (!gone()) setPanelOpen($('.step-col[data-panel="settings"]'), true);
          status.innerHTML = errorBar(e);
        }
        return false;
      }
    };
    saveChain = saveChain.then(save, save);
    return saveChain;
  };
  // not saved with the settings: redoing the analysis costs time (and the transcript again), so every generation starts from "reuse"
  let reuseAnalysis = true, skipAnalysis = false;
  const showClarityEstimate = () => {
    const el = $('#clarityEstimate');
    el.hidden = !opts.speech_clarity || skipAnalysis;
    if (el.hidden) { el.textContent = ''; return; }
    const c = estimate?.clarity;
    const device = c?.device === 'cuda' ? 'GPU (CUDA)' : 'CPU';
    const deviceLabel = c?.emulated ? trUi('clarity.emulatedDevice', [device]) : c?.arch === 'arm64' ? `${device} (ARM64)` : device;
    const args = c?.seconds > 0
      ? [deviceLabel, formatNumber(Math.max(1, Math.ceil(c.seconds / 60)))]
      : null;
    el.textContent = c?.device === 'cached' ? trUi('clarity.cached')
      : args ? (c.measured ? trUi('clarity.measuredEstimate', args) : trUi('clarity.standardEstimate', args))
      : trUi('clarity.noEstimate');
    if (c?.setup_pending) el.textContent += ` ${trUi('clarity.setupEstimate')}`;
  };
  const updateSums = () => {
    const set = (k, t) => { const el = $(`#sum-${k}`); if (el) el.textContent = t; };
    const trim = d.project.body_trim, currentTrim = trim?.asset_id === trimMain?.id ? trim : null;
    set('trim', trim && !currentTrim ? trUi('trim.mainChanged') : hasUnsavedTrim() ? trUi('trim.unsavedShort') :
      currentTrim ? trUi('trim.range', [currentTrim.start, currentTrim.end]) : trUi('trim.off'));
    set('clarity', opts.speech_clarity ? trUi('clarity.on') : trUi('clarity.off'));
    showClarityEstimate();
    set('output', isShortOnly() ? trUi('out.portrait') : orientationLabel(opts.orientation));
    set('series', isShortOnly() ? trUi('short.notUsed') : !opts.series ? trUi('m316') : opts.series_by === 'parts' ? trUi('m317', [opts.parts]) : trUi('m318', [opts.part_minutes]));
    set('scope', opts.series && !isShortOnly() ? trUi('scope.seriesSum', [scopeLabel[opts.scope]?.[0] ?? '']) : `${scopeLabel[opts.scope]?.[0] ?? ''}${$('#scopes .selected .scope-cost')?.textContent ? trUi('m031', [$('#scopes .selected .scope-cost').textContent]) : ''}`);
    const bgm = $('#bgm'), bgmName = opts.bgm === 'auto' ? trUi('m169') : opts.bgm === 'none' ? trUi('m041') : opts.bgm === 'scene' ? trUi('m320') : bgm?.selectedOptions[0]?.textContent.trim() ?? trUi('m321');
    set('sound', [`BGM ${bgmName}`, trUi('m324', [opts.sfx ? trUi('m322') : trUi('m323')]), ...(opts.mask_words.length ? [trUi('m328', [opts.mask_words.length])] : [])].join(trUi('m329')));
    const shortOnly = isShortOnly(), unusedPack = shortOnly ? trUi('short.notUsed') : null;
    set('pack', [
      trUi('m331', [unusedPack ?? (!kitView.opening ? trUi('m230') : opts.opening ? trUi('m330') : trUi('m041'))]),
      trUi('m332', [unusedPack ?? (!kitView.closing ? trUi('m230') : opts.closing ? trUi('m330') : trUi('m041'))]),
      trUi('m333', [unusedPack ?? (opts.scene_cards ? trUi('m330') : trUi('m041'))]),
      trUi('sceneDescription.summary', [opts.scene_descriptions ? (opts.program_name ? `${trUi('m330')} (${trUi('sceneDescription.programSummary', [opts.program_name])})` : trUi('m330')) : trUi('m041')]),
      trUi('agenda.summary', [opts.today_agenda ? trUi('m330') : trUi('m041')]),
      trUi('recap.summary', [unusedPack ?? (opts.chapter_recap ? trUi('m330') : trUi('m041'))]),
      shortOnly && !shortPreset.telop.types.includes('tsukkomi') ? trUi('m326', [unusedPack]) :
        opts.tsukkomi ? trUi('m326', [shortOnly ? trUi('m177') : { telop: trUi('m177'), card: trUi('m325') }[opts.tsukkomi_style] ?? trUi('m169')]) : trUi('m327'),
    ].join(trUi('m329')));
    set('speaker', isShortOnly() ? trUi('short.notUsed') : opts.speaker_introduction.enabled ? trUi('speaker.summary', [opts.speaker_introduction.people.length]) : trUi('m323'));
    set('engage', opts.make_engage_image ? trUi('engageImage.on') : trUi('engageImage.off'));
    set('analysis', skipAnalysis ? trUi('analysis.noneShort') : reuseAnalysis ? trUi('m334') : trUi('m335'));
  };
  $$('.setgroup').forEach(g => g.addEventListener('toggle', () => {
    groupState[g.dataset.group] = g.open;
    saveGroupState();
  }));
  const scopeCost = (list) => (list.find(s => s.scope === (opts.series && !isShortOnly() ? 'full' : opts.scope)) ?? list[1]).cost;
  const showAnalysis = () => {
    const el = $('#analysisInfo'); if (!el) return;
    if (skipAnalysis) { el.textContent = trUi('analysis.noneInfo'); return; }
    const a = estimate?.analysis;
    if (!a?.cached) { el.textContent = trUi('m336'); return; }
    const when = formatDate(a.updated_at);
    const extra = scopeCost(a.redo_scopes).estimated_jpy - scopeCost(estimate.scopes).estimated_jpy;
    el.textContent = reuseAnalysis
      ? trUi('m337', [when])
      : trUi('m340', [when, extra > 0.05 ? trUi('m338', [extra.toFixed(1)]) : '', a.transcript_cached ? trUi('m339') : '']);
  };
  const showCost = () => {
    showAnalysis(); updateSums();
    const el = $('#costLine'); if (!el || !estimate) return;
    const list = reuseAnalysis || !estimate.analysis ? estimate.scopes : estimate.analysis.redo_scopes;
    $$('#scopes [data-scope]').forEach(card => { const b = $('.scope-cost', card), sc = list.find(s => s.scope === card.dataset.scope); if (b && sc) b.textContent = trUi('m193', [jpy(sc.cost)]); });
    const c = skipAnalysis ? { ...scopeCost(list), estimated_jpy: 0, asr_minutes: 0, llm_input_tokens: 0 } : scopeCost(list);
    const multiple = isShortOnly() ? false : selectedIds.length + (opts.short === 'with' && shortPreset ? 1 : 0) > 1;
    $('#costShort').textContent = multiple ? trUi('patterns.costNote') : trUi('m341', [jpy(c)]);
    el.textContent = `${trUi('m343', [jpy(c), c.asr_minutes, reuseAnalysis && estimate.analysis?.transcript_cached ? trUi('m342') : '', formatNumber(c.llm_input_tokens), serverText(c.basis)])}${multiple ? ` ${trUi('patterns.costNote')}` : ''}`;
    updateSums();
  };
  showCost();
  $('#analysisReuse').addEventListener('change', () => {
    const mode = $$('#analysisReuse fluent-radio').find(r => r.checked)?.value;
    reuseAnalysis = mode !== 'redo'; skipAnalysis = mode === 'none';
    showCost();
  });
  const seriesLabels = (n) => n === 2 ? [trUi('m344'), trUi('m345')] : n === 3 ? [trUi('m344'), trUi('m346'), trUi('m345')] : Array.from({ length: n }, (_, i) => trUi('m347', [i + 1]));
  const shortCountValid = () => {
    const input = $('#shortCount'), n = Number(input?.value);
    return !!input && input.value !== '' && Number.isInteger(n) && n >= 1 && n <= 30;
  };
  const showShortCountError = () => {
    const input = $('#shortCount'); if (!input) return;
    const invalid = opts.short !== 'off' && !shortCountValid();
    input.setAttribute('aria-invalid', String(invalid));
    $('#shortCountError').hidden = !invalid;
    const message = $('#genMsg');
    if (!invalid && message.dataset.shortCountError) { message.innerHTML = ''; delete message.dataset.shortCountError; }
  };
  const showSeries = () => {
    const only = isShortOnly(), on = opts.series && !only, byParts = opts.series_by === 'parts', min = Number(opts.part_minutes), parts = Number(opts.parts);
    $('#partMin').disabled = !on || byParts; $('#partCount').disabled = !on || !byParts;
    $$('input[name=seriesBy]').forEach(r => { r.disabled = !on; });
    $('#seriesHow').hidden = !on; updateSums();
    const el = $('#seriesInfo');
    if (!on) {
      $('#gen').textContent = only ? (shortCountValid() ? trUi('short.generateCount', [opts.short_count]) : trUi('short.generate')) : trUi('m291');
      el.textContent = only ? trUi('short.seriesUnavailable') : trUi('m348');
      return;
    }
    $('#gen').textContent = byParts && parts >= 2 ? trUi('m349', [seriesLabels(parts).length, seriesLabels(parts).slice(0, 3).join(trUi('m329')), parts > 3 ? '…' : '']) : trUi('m350');
    if (!estimate) { el.textContent = trUi('m351'); return; }
    // the length after jump cuts is known once the video has been transcribed (any earlier generation); otherwise the raw length is used
    const se = estimate.series ?? {}, edited = se.edited_sec, duration = se.duration ?? estimate.duration, base = edited ?? duration;
    const basis = edited != null ? trUi('m352', [fmt(edited)]) : trUi('m353', [fmt(duration)]);
    const max = se.max_parts ?? 0;
    $('#partCount').max = String(Math.max(2, max));
    if (byParts) {
      if (!(Number.isInteger(parts) && parts >= 2 && parts <= 20)) { el.textContent = trUi('m354'); return; }
      if (max < 2) { el.textContent = trUi('m355', [basis]); return; }
      if (parts > max) { el.textContent = trUi('m356', [parts, basis, max]); return; }
      el.textContent = trUi('m357', [parts, seriesLabels(parts).join(trUi('m329')), fmt(base / parts), basis, parts]);
      return;
    }
    if (!(min >= 1 && min <= 60)) { el.textContent = trUi('m358'); return; }
    const n = Math.round(base / (min * 60));
    el.textContent = n < 2
      ? trUi('m359', [basis, min])
      : trUi('m360', [n, seriesLabels(n).join(trUi('m329')), fmt(base / n), basis]);
  };
  showSeries();
  $('#seriesSw').addEventListener('change', () => { opts.series = $('#seriesSw').checked; saveOpts(); showSeries(); showCost(); });
  $('#partMin').addEventListener('input', () => { opts.part_minutes = Number($('#partMin').value); saveOpts(); showSeries(); });
  $('#partCount').addEventListener('input', () => { opts.parts = Number($('#partCount').value); saveOpts(); showSeries(); });
  $$('input[name=seriesBy]').forEach(r => r.addEventListener('change', () => { if (r.checked) { opts.series_by = r.value; saveOpts(); showSeries(); } }));
  const scopeRadios = $$('#scopes [role=radio]');
  radioGroup(scopeRadios, (el) => { opts.scope = el.dataset.scope; scopeRadios.forEach(c => { c.classList.toggle('selected', c === el); c.setAttribute('aria-checked', String(c === el)); }); $('#scopeDesc').textContent = scopeLabel[opts.scope][1]; saveOpts(); showCost(); });
  $('#bgm').addEventListener('change', () => { opts.bgm = $('#bgm').value; saveOpts(); });
  $('#engageImageChoice').addEventListener('change', () => {
    opts.make_engage_image = $('#engageImageChoice').checked;
    saveOpts();
  });
  $('#sfx').addEventListener('change', () => { opts.sfx = $('#sfx').checked; saveOpts(); });
  $('#peopleFocus').addEventListener('change', () => { opts.people_focus = $('#peopleFocus').checked; saveOpts(); });
  $('#speechClarity').addEventListener('change', () => { opts.speech_clarity = $('#speechClarity').checked; saveOpts(); });
  $('#orientation').addEventListener('change', async () => {
    const v = $$('#orientation fluent-radio').find(r => r.checked)?.value;
    if (!v || v === opts.orientation) return;
    opts.orientation = v; saveOpts();
    layouts = await fetchLayouts();
    if (gone()) return;
    $$('#presets .preset').forEach((card, i) => { const icon = card.querySelector('.lp-card-icon'), html = layoutIcon(mainPresets[i]); if (icon && html) icon.outerHTML = html; });
    showLayout();
  });
  let refreshSpeakerAvailability = () => {};
  const showShort = () => {
    const only = isShortOnly(), grid = $('#presets');
    grid.classList.toggle('muted-box', only); grid.inert = only; $('#shortOnlyNote').hidden = !only;
    $('#shortSettingsNote').hidden = !only;
    $('#seriesSw').disabled = only;
    if ($('#enhanceBtn')) $('#enhanceBtn').disabled = only;
    showShortCountError();
    const unused = [
      $('[data-group="output"]'), $('[data-group="series"]'), $('[data-group="speaker"]'),
      $('#shortBumpers'), $('#shortKit'), $('#shortCardImages'), $('#tsukkomiStyleBox'),
      ...(!shortPreset?.telop.types.includes('tsukkomi') ? [$('#tsukkomi').closest('fluent-field')] : []),
    ];
    for (const el of unused) {
      // Inert also covers Fluent shadow controls and controls updated by pending async work.
      const body = el.classList.contains('setgroup') ? $('.setgroup-body', el) : el;
      body.inert = only;
      el.classList.toggle('muted-box', only);
      if (only) el.setAttribute('aria-disabled', 'true');
      else el.removeAttribute('aria-disabled');
    }
    refreshSpeakerAvailability();
    showSeries();
  };
  showShort();
  $('#shortMode')?.addEventListener('change', () => { const v = $$('#shortMode fluent-radio').find(r => r.checked)?.value; if (v && v !== opts.short) { opts.short = v; $('#shortCountRow').hidden = v === 'off'; saveOpts(); showShort(); showCost(); } });
  $('#shortCount')?.addEventListener('input', () => {
    if (shortCountValid()) { opts.short_count = Number($('#shortCount').value); saveOpts(); }
    showShortCountError(); showSeries();
  });
  $('#maskWords').addEventListener('input', () => {
    opts.mask_words = $('#maskWords').value.split(/[,、，\n]/).map(s => s.trim()).filter(Boolean);
    clearTimeout(maskSaveTimer); maskSaveTimer = setTimeout(saveOpts, 250);
  });
  $('#gapCut')?.addEventListener('change', (e) => { opts.audio_gap_cut = e.target.value; $('#gapList').hidden = opts.audio_gap_cut !== 'selected'; saveOpts(); });
  $$('#gapList input[data-gap]').forEach(i => i.addEventListener('change', () => {
    opts.audio_gap_ids = $$('#gapList input[data-gap]').filter(x => x.checked).map(x => x.dataset.gap); saveOpts();
  }));
  $('#openingSw').addEventListener('change', (e) => { opts.opening = e.target.checked; saveOpts(); });
  $('#closingSw').addEventListener('change', (e) => { opts.closing = e.target.checked; saveOpts(); });
  $('#cardsSw').addEventListener('change', (e) => { opts.scene_cards = e.target.checked; saveOpts(); });
  $('#sceneDescriptionsSw').addEventListener('change', (e) => { opts.scene_descriptions = e.target.checked; $('#programNameRow').hidden = !opts.scene_descriptions; saveOpts(); refreshLayout(); });
  $('#programName').addEventListener('input', () => {
    opts.program_name = $('#programName').value.trim();
    refreshLayout();
    clearTimeout(maskSaveTimer); maskSaveTimer = setTimeout(saveOpts, 250);
  });
  $('#todayAgendaSw').addEventListener('change', (e) => { opts.today_agenda = e.target.checked; saveOpts(); });
  $('#chapterRecapSw').addEventListener('change', (e) => { opts.chapter_recap = e.target.checked; saveOpts(); });
  refreshSpeakerAvailability = wireSpeakerIntroduction($('#speakerIntroduction'), {
    value: opts.speaker_introduction, assets, esc, api, errorMessage, onChange: () => saveOpts(),
    landscape: () => {
      const media = (assets.find(a => a.audio_ref && a.media.audio_channels > 0) ?? assets.find(a => a.role === 'main') ?? assets[0])?.media;
      return opts.orientation === 'landscape' || opts.orientation === 'auto' && media?.width > media?.height * 1.05;
    },
  });
  $('#tsukkomi').addEventListener('change', () => { opts.tsukkomi = $('#tsukkomi').checked; $('#tsukkomiStyle').disabled = !opts.tsukkomi; $('#tsukkomiStyleBox').hidden = !opts.tsukkomi; saveOpts(); });
  $('#tsukkomiStyle').addEventListener('change', () => { const v = $$('#tsukkomiStyle fluent-radio').find(r => r.checked)?.value; if (v) { opts.tsukkomi_style = v; saveOpts(); } });
  const cardRequests = new AbortController();
  { const prev = cleanup; cleanup = () => { cardRequests.abort(); prev?.(); }; }
  $('#kitBrowse').addEventListener('click', async () => {
    const button = $('#kitBrowse'), input = $('#kitPath'), msg = $('#kitMsg');
    button.disabled = true;
    msg.innerHTML = info(trUi('m092'));
    try {
      const r = await api('/api/dialogs/folder', { method: 'POST', body: { initial_path: input.value ?? '' }, signal: cardRequests.signal });
      if (r.path != null) input.value = r.path;
      msg.innerHTML = r.path == null ? info(trUi('m093')) : info(trUi('m361'));
    } catch (e) { if (e.name !== 'AbortError') msg.innerHTML = errorBar(e); }
    finally { button.disabled = false; }
  });
  $('#cardMake')?.addEventListener('change', async () => {
    const group = $('#cardMake'), radios = $$('#cardMake fluent-radio');
    const make = radios.find(r => r.checked)?.value === 'make';
    const saved = d.project.make_scene_card_images ?? (d.project.scene_card_images?.length ?? 0) > 0;
    if (make === saved) return;
    radios.forEach(r => { r.disabled = true; });
    try {
      const p = await api(`/api/projects/${id}/scene-cards/settings`, { method: 'PUT', body: { make }, signal: cardRequests.signal });
      d.project.make_scene_card_images = p.make_scene_card_images;
      $('#cardMakeBody').hidden = !make; $('#cardSkipNote').hidden = make;
      $('#cardImageMsg').innerHTML = info(make ? trUi('m362') : trUi('m363'));
    } catch (e) {
      if (e.name === 'AbortError') return;
      group.value = saved ? 'make' : 'skip';
      $('#cardImageMsg').innerHTML = errorBar(e);
    } finally { radios.forEach(r => { r.disabled = false; }); }
  });
  $('#makeCards')?.addEventListener('click', async () => {
    const button = $('#makeCards'), msg = $('#cardImageMsg'), [kind, ...rest] = $('#cardSource').value.split(':'), ref = rest.join(':');
    const replace = (d.project.scene_card_images?.length ?? 0) > 0;
    if (replace && !confirm(trUi('card.recreateConfirm'))) return;
    if (kind === 'asset' && !rights.has(ref)) { msg.innerHTML = info(trUi('m364'), 'warning'); return; }
    const count = Number($('#cardCount').value);
    if (!Number.isInteger(count) || count < 2 || count > 6) { msg.innerHTML = info(trUi('m365'), 'warning'); return; }
    button.disabled = true; $('#gen').disabled = true; $$('#cardMake fluent-radio').forEach(r => { r.disabled = true; });
    msg.innerHTML = `<fluent-spinner size="small"></fluent-spinner> ${trUi('m367', [kind === 'brand' ? trUi('m366') : trUi('m248')])}`;
    try {
      const r = await api(`/api/projects/${id}/scene-cards`, { method: 'POST', body: kind === 'brand' ? { brand_path: ref, count, replace } : { asset_id: ref, count, replace }, signal: cardRequests.signal });
      d.project.scene_card_images = r.images;
      d.project.make_scene_card_images = true;
      opts.scene_cards = true; saveOpts();
      const cardsSw = $('#cardsSw'); if (cardsSw) cardsSw.checked = true;
      const thumbs = $('#cardThumbs'); if (thumbs) { thumbs.innerHTML = cardThumbs(r.images); thumbs.hidden = !r.images.length; }
      const skip = $('#cardSkipNote'); if (skip) skip.textContent = cardSkipNote(r.images);
      const help = $('#cardRecreateHelp'); if (help) help.hidden = !r.images.length;
      button.textContent = trUi(r.images.length ? 'card.recreate' : 'm263');
      msg.innerHTML = info(serverText(r.message), 'success');
    } catch (e) { if (e.name !== 'AbortError') msg.innerHTML = errorBar(e); }
    finally { button.disabled = false; const gen = $('#gen'); if (gen) gen.disabled = false; $$('#cardMake fluent-radio').forEach(r => { r.disabled = false; }); }
  });
  $('#kitForm').addEventListener('submit', async (ev) => {
    ev.preventDefault();
    if (!$('#kitRights').checked) { $('#kitMsg').innerHTML = info(trUi('m368'), 'warning'); $('#kitRights').focus(); return; }
    $('#kitMsg').innerHTML = `<fluent-spinner size="small"></fluent-spinner> ${trUi('m369')}`;
    try {
      const r = await api('/api/brandkit', { method: 'PUT', body: { paths: [$('#kitPath').value ?? ''], rights_confirmed: true, card_sec: Number($('#kitCardSec').value) || 2.5, upscale: !!$('#kitUpscale').checked } });
      opts.opening = !!r.opening; opts.closing = !!r.closing; saveOpts();
      sessionStorage.setItem('kitProblems', JSON.stringify(r.problems ?? []));
      router();
    } catch (e) { $('#kitMsg').innerHTML = errorBar(e); }
  });
  $('#kitClear')?.addEventListener('click', async () => {
    try { await api('/api/brandkit', { method: 'DELETE' }); opts.opening = false; opts.closing = false; saveOpts(); router(); } catch (e) { $('#kitMsg').innerHTML = errorBar(e); }
  });
  { const probs = JSON.parse(sessionStorage.getItem('kitProblems') ?? '[]'); sessionStorage.removeItem('kitProblems'); if (probs.length) { $('#kitForm').closest('details').open = true; $('#kitMsg').innerHTML = probs.map(p => info(serverText(p), 'warning')).join(''); } }
  $('#enhanceBtn')?.addEventListener('click', async () => { try { await api('/api/brandkit/enhance', { method: 'POST' }); router(); } catch (e) { $('#kitMsg').innerHTML = errorBar(e); } });
  // registration-time upscale runs in the background: show its progress, then redraw with the measured result
  const showEnh = (s) => {
    const el = $('#enhStatus'); if (!el || !s) return;
    if (s.state === 'running') el.innerHTML = `<p class="caption">${trUi('m370', [esc(serverText(s.message))])}</p><fluent-progress-bar max="100" value="${Math.round((s.progress ?? 0) * 100)}" aria-label="${trUi('m371')}"></fluent-progress-bar>`;
    else if (s.state === 'failed') el.innerHTML = info(serverText(s.message), 'warning');
    else el.innerHTML = '';
  };
  showEnh(kitView.enhance);
  if (kitView.enhance?.state === 'running') {
    const t = setInterval(async () => {
      let v; try { v = await api('/api/brandkit'); } catch { return; }
      if (!document.body.contains($('#enhStatus'))) { clearInterval(t); return; }
      if (v.enhance?.state === 'running') showEnh(v.enhance); else { clearInterval(t); router(); }
    }, 2000);
    const prev = cleanup; cleanup = () => { clearInterval(t); prev?.(); };
  }
  const uploadBgm = async (url, fileInput, rightsInput, msg, flashKey) => {
    const files = [...fileInput.files];
    if (!files.length) { msg.innerHTML = info(trUi('m372'), 'warning'); return; }
    const fd = new FormData(); files.forEach(f => fd.append('file', f)); fd.append('rights_confirmed', rightsInput.checked ? 'true' : 'false');
    msg.innerHTML = info(trUi('m373', [files.length]));
    try {
      const r = await fetch(url, { method: 'POST', body: fd, headers: { 'X-VideoCreator': '1' } });
      const data = await r.json(); if (!r.ok) throw Object.assign(new Error(data?.error?.message ?? r.statusText), { code: data?.error?.code });
      const skipped = data.skipped.length ? trUi('m374', [data.skipped.map(s => `${s.name}（${s.reason}）`).join('、')]) : '';
      // registering tracks this project chooses from means choosing per scene from them
      if (flashKey === 'm375') { opts.bgm = 'scene'; await saveOpts(); }
      sessionStorage.setItem(flashKey === 'm375' ? 'vc.bgmFlash' : 'vc.sharedBgmFlash', trUi(flashKey, [data.tracks.length, skipped]));
      router();
    } catch (e) { msg.innerHTML = errorBar(e); }
  };
  $('#bgmForm').addEventListener('submit', (ev) => { ev.preventDefault(); uploadBgm(`/api/projects/${id}/bgm`, $('#bgmFile'), $('#bgmRights'), $('#bgmMsg'), 'm375'); });
  $('#sharedBgmForm').addEventListener('submit', (ev) => {
    ev.preventDefault();
    uploadBgm('/api/bgm/shared', $('#sharedBgmFile'), $('#sharedBgmRights'), $('#sharedBgmMsg'), opts.use_shared_bgm ? 'm375' : 'bgm.sharedAddedOff');
  });
  $('#useSharedBgm').addEventListener('change', async (e) => {
    opts.use_shared_bgm = e.target.checked;
    // a specific app-wide track can no longer be chosen by this project
    if (!opts.use_shared_bgm && sharedBgm.some(b => b.id === opts.bgm)) opts.bgm = userBgm.length ? 'scene' : 'auto';
    if (await saveOpts()) router();
  });
  $$('[data-del-bgm]').forEach(b => b.addEventListener('click', async () => {
    try {
      await api(`/api/projects/${id}/bgm/${encodeURIComponent(b.dataset.delBgm)}`, { method: 'DELETE' });
      if (opts.bgm === b.dataset.delBgm) { opts.bgm = registeredBgm.length > 1 ? 'scene' : 'auto'; await saveOpts(); }
      router();
    } catch (e) { $('#bgmMsg').innerHTML = errorBar(e); }
  }));
  $$('[data-share-bgm]').forEach(b => b.addEventListener('click', async () => {
    try {
      const t = await api(`/api/projects/${id}/bgm/${encodeURIComponent(b.dataset.shareBgm)}/share`, { method: 'POST' });
      sessionStorage.setItem('vc.sharedBgmFlash', trUi(opts.use_shared_bgm ? 'bgm.shared' : 'bgm.sharedOff', [t.name]));
      router();
    } catch (e) { $('#bgmMsg').innerHTML = errorBar(e); }
  }));
  $$('[data-del-shared]').forEach(b => b.addEventListener('click', async () => {
    try {
      await api(`/api/bgm/shared/${encodeURIComponent(b.dataset.delShared)}`, { method: 'DELETE' });
      if (opts.bgm === b.dataset.delShared) { opts.bgm = registeredBgm.length > 1 ? 'scene' : 'auto'; await saveOpts(); }
      router();
    } catch (e) { $('#sharedBgmMsg').innerHTML = errorBar(e); }
  }));
  { const flash = sessionStorage.getItem('vc.bgmFlash'); if (flash) { sessionStorage.removeItem('vc.bgmFlash'); $('#bgmMsg').innerHTML = info(flash, 'success'); } }
  { const flash = sessionStorage.getItem('vc.sharedBgmFlash'); if (flash) { sessionStorage.removeItem('vc.sharedBgmFlash'); $('#sharedBgmMsg').innerHTML = info(flash, 'success'); $('#sharedBgmForm').closest('details').open = true; } }
  const patchAsset = async (aid, body) => {
    // router() keeps the page where it was; anchor it on the control used so text appearing above it (role notes) doesn't move it either
    const used = document.activeElement, key = `[data-asset="${CSS.escape(aid)}"]`;
    const anchor = body.role ? `.role-pick${key}` : used?.matches?.(`input${key}`) ? `input.${[...used.classList].at(-1)}${key}` : `#asset-name-${CSS.escape(aid)}`;
    try { await api(`/api/assets/${aid}`, { method: 'PATCH', body }); scrollAnchor = anchor; await router(); } catch (e) { $('#assetMsg').innerHTML = errorBar(e); return; }
    if (!body.role) return;
    // the server gives a role only one asset may hold to the picked asset and moves the other holder to the role it gave up: say so next to the pick
    const roleNow = id => $$('.role-pick').find(g => g.dataset.asset === id)?.querySelector('[aria-checked="true"]')?.dataset.role;
    const moved = assets.map((o, i) => ({ o, i, now: roleNow(o.id) })).filter(x => x.o.id !== aid && x.now && x.now !== x.o.role);
    const field = $$('.role-pick').find(g => g.dataset.asset === aid)?.closest('.role-field');
    if (moved.length && field) field.insertAdjacentHTML('beforeend', moved.map(x => info(trUi('role.swapped', [roleLabel[x.o.role], assetLetter(x.i), roleLabel[x.now]]), 'warning')).join(''));
  };
  $$('.role-pick').forEach(group => {
    const aid = group.dataset.asset, saved = assets.find(a => a.id === aid)?.role;
    const radios = $$('[role=radio]', group);
    let timer = 0;
    radioGroup(radios, (el, browsing) => {
      radios.forEach(r => { r.setAttribute('aria-checked', String(r === el)); if (r !== el) r.classList.remove('picked'); });
      // replay the pick feedback right away; after the save re-renders the card it resumes from the same point (--since)
      el.classList.remove('picked'); el.style.removeProperty('--since'); void el.offsetWidth; el.classList.add('picked');
      rolePicked = { asset: aid, role: el.dataset.role, t: performance.now() };
      clearTimeout(timer);
      const save = () => { if (el.dataset.role === saved) return; roleFocus = group.contains(document.activeElement) ? aid : null; patchAsset(aid, { role: el.dataset.role }); };
      // arrow keys select as they move, so only the role the user stops on is saved
      if (browsing) timer = setTimeout(save, 450); else save();
    });
    // router() focuses main once this route returns, so give focus back to the role buttons after that
    if (roleFocus === aid) { roleFocus = null; setTimeout(() => { if (!gone()) group.querySelector('[aria-checked="true"]')?.focus({ preventScroll: true }); }); }
  });
  $$('input.aref').forEach(i => i.addEventListener('change', () => patchAsset(i.dataset.asset, { audio_ref: i.checked })));
  // the sound check of a just-registered file runs in the background: show its warnings when it is done (damaged sound is repaired automatically when a video is made)
  $$('.audio-health[data-pending="true"]').forEach(async box => {
    for (let i = 0; i < 40 && !gone(); i++) {
      await new Promise(resolve => setTimeout(resolve, 3000));
      if (gone()) return;
      let h; try { h = await api('/api/assets/' + encodeURIComponent(box.dataset.asset) + '/audio-health'); } catch { return; }
      if (h.checking) continue;
      box.innerHTML = (h.warnings ?? []).map(w => '<div class="caption warn">' + esc(serverText(w)) + '</div>').join('');
      return;
    }
  });
  $$('input.meeting').forEach(i => i.addEventListener('change', () => patchAsset(i.dataset.asset, { meeting_recording: i.checked })));
  $$('input.removeTiles').forEach(i => i.addEventListener('change', () => patchAsset(i.dataset.asset, { keep_participants: !i.checked })));
  $$('input.spk').forEach(i => i.addEventListener('change', () => patchAsset(i.dataset.asset, i.value ? { speaker: Number(i.value) } : { clear_speaker: true })));
  $$('input.off').forEach(i => i.addEventListener('change', () => patchAsset(i.dataset.asset, { sync_offset: Number(i.value) })));
  if (trimMain) {
    const requests = new AbortController(), player = $('#trim-player'), message = $('#trim-message');
    { const prev = cleanup; cleanup = () => { requests.abort(); player.pause(); player.removeAttribute('src'); player.load(); prev?.(); }; }
    let analysis = null, stopAt = null;
    const markUnsaved = () => { message.innerHTML = info(trUi('trim.unsaved'), 'warning'); updateSums(); };
    $('#trim-start').addEventListener('input', markUnsaved);
    $('#trim-end').addEventListener('input', markUnsaved);
    const showAnalysis = a => {
      analysis = a;
      $('#trim-analysis').innerHTML = `<p class="caption">${esc(trUi('trim.candidates', [trimMain.path.split(/[\\/]/).pop(), a.suggested.t0, a.suggested.t1, a.automatic.t0, a.automatic.t1]))}</p>
        <p class="caption">${trUi('trim.reason')}</p>
        ${a.first_speech ? `<p class="caption">${esc(trUi('trim.speech', [a.first_speech, a.last_speech ?? '']))}</p>` : info(trUi('trim.noSpeech'), 'warning')}
        ${a.sound_before >= 1 || a.sound_after >= 1 ? info(trUi('trim.sound', [a.sound_before, a.sound_after]), 'warning') : ''}
        ${a.automatic.t0 === 0 && a.automatic.t1 === a.duration ? info(trUi('trim.noAuto'), 'warning') : ''}`;
      $('#trim-suggest').disabled = false;
    };
    const action = async work => {
      const buttons = ['#trim-analyze', '#trim-auto', '#trim-save', '#trim-reset'].map(s => $(s));
      buttons.forEach(b => { b.disabled = true; });
      message.textContent = trUi('pip.scan');
      try { await work(); }
      catch (e) { if (!gone() && e.name !== 'AbortError') message.innerHTML = errorBar(e); }
      finally { if (!gone()) buttons.forEach(b => { b.disabled = false; }); }
    };
    const readRange = () => {
      const start = $('#trim-start'), end = $('#trim-end');
      const lo = Number(start.value), hi = Number(end.value);
      if (!start.value || !end.value || !Number.isFinite(lo) || !Number.isFinite(hi) || lo < 0 || hi > trimMain.media.duration || hi - lo < 0.1) {
        message.innerHTML = info(trUi('trim.invalid'), 'warning'); return null;
      }
      return { start: lo, end: hi };
    };
    const save = async mode => {
      const range = mode === 'manual' ? readRange() : {};
      if (!range) return;
      await action(async () => {
        if (mode === 'auto' || mode === 'manual' && !analysis) {
          const a = await api(`/api/projects/${id}/body-trim/analyze`, { method: 'POST', signal: requests.signal });
          if (gone()) return;
          showAnalysis(a);
        }
        const r = await api(`/api/projects/${id}/body-trim`, { method: 'PUT', body: { mode, asset_id: trimMain.id, ...range }, signal: requests.signal });
        if (gone()) return;
        d.project.body_trim = r.body_trim;
        $('#trim-start').value = r.body_trim?.start ?? 0;
        $('#trim-end').value = r.body_trim?.end ?? trimMain.media.duration;
        message.innerHTML = info(r.body_trim ? trUi('trim.saved', [r.body_trim.start, r.body_trim.end]) : trUi('trim.cleared'), 'success');
        updateSums();
        const nextEstimate = await api(`/api/projects/${id}/estimate?preset=${encodeURIComponent(selected)}`, { signal: requests.signal });
        if (gone()) return;
        estimate = nextEstimate;
        showSeries();
      });
    };
    $('#trim-analyze').addEventListener('click', () => action(async () => {
      const a = await api(`/api/projects/${id}/body-trim/analyze`, { method: 'POST', signal: requests.signal });
      if (gone()) return;
      showAnalysis(a); message.textContent = '';
    }));
    $('#trim-suggest').addEventListener('click', () => {
      if (analysis) { $('#trim-start').value = analysis.suggested.t0; $('#trim-end').value = analysis.suggested.t1; markUnsaved(); }
    });
    $('#trim-auto').addEventListener('click', () => save('auto'));
    $('#trim-save').addEventListener('click', () => save('manual'));
    $('#trim-reset').addEventListener('click', () => save('off'));
    $('#trim-current-start').addEventListener('click', () => { $('#trim-start').value = player.currentTime.toFixed(2); markUnsaved(); });
    $('#trim-current-end').addEventListener('click', () => { $('#trim-end').value = player.currentTime.toFixed(2); markUnsaved(); });
    player.addEventListener('error', () => { if (!gone()) message.innerHTML = info(trUi('trim.playerError'), 'warning'); });
    player.addEventListener('timeupdate', () => { if (stopAt != null && player.currentTime >= stopAt) { player.pause(); stopAt = null; } });
    const preview = async tail => {
      const range = readRange(); if (!range) return;
      stopAt = tail ? range.end : Math.min(range.end, range.start + 4);
      try { player.currentTime = tail ? Math.max(range.start, range.end - 4) : range.start; await player.play(); }
      catch { if (!gone()) message.innerHTML = info(trUi('trim.playerError'), 'warning'); }
    };
    $('#trim-preview-start').addEventListener('click', () => preview(false));
    $('#trim-preview-end').addEventListener('click', () => preview(true));
  }
  $$('.pip-scenes').forEach(button => button.addEventListener('click', async () => {
    const aid = button.dataset.asset, asset = assets.find(a => a.id === aid);
    const box = $$('.pip-scene-list').find(el => el.dataset.asset === aid);
    button.disabled = true;
    box.textContent = trUi('pip.scan');
    try {
      const candidates = await api(`/api/assets/${aid}/pip-scenes`, { method: 'POST' });
      if (gone()) return;
      const savedScenes = asset.pip_scenes ?? [];
      const scenes = [...savedScenes, ...candidates.filter(s => !savedScenes.some(w => s.t0 < w.t1 && s.t1 > w.t0))].sort((a, b) => a.t0 - b.t0);
      // with nothing saved yet, the suggested scenes (deck slides, or a full-screen app) start checked; the editor confirms by saving
      const checked = s => savedScenes.length ? savedScenes.includes(s) : !!s.suggested;
      const kindLabel = { slide: trUi('pip.kind.slide'), fullscreen: trUi('pip.kind.fullscreen'), screen: trUi('pip.kind.screen') };
      const kind = s => s.kind ? `<fluent-badge appearance="tint" color="${s.suggested ? 'brand' : 'subtle'}">${kindLabel[s.kind] ?? kindLabel.screen}</fluent-badge>` : '';
      const slides = s => s.slides?.length ? `<span class="caption">${trUi('pip.slides', [s.slides.join(', ')])}</span>
          <div class="row" style="flex-wrap:wrap">${s.slides.slice(0, 6).map(n => `<img loading="lazy" src="/api/assets/${encodeURIComponent(aid)}/slides/${n}" alt="${esc(trUi('pip.slide', [n]))}" style="width:120px">`).join('')}</div>` : '';
      box.innerHTML = `<p class="caption">${trUi('pip.sceneHelp')}</p>${scenes.map((s, i) => `
        <div class="pip-scene stack">
          <img loading="lazy" src="/api/assets/${encodeURIComponent(aid)}/frame?t=${(s.t0 + s.t1) / 2}" alt="${esc(trUi('pip.use', [i + 1]))}" style="width:100%;max-width:480px">
          <div class="row"><label><input type="checkbox" class="pip-use" ${checked(s) ? 'checked' : ''}> ${trUi('pip.use', [i + 1])}</label>${kind(s)}</div>
          ${slides(s)}
          <div class="row"><label>${trUi('pip.start')} <input class="native pip-start" type="number" step="0.01" min="0" max="${asset.media.duration}" value="${s.t0}"></label>
          <label>${trUi('pip.end')} <input class="native pip-end" type="number" step="0.01" min="0" max="${asset.media.duration}" value="${s.t1}"></label></div>
        </div>`).join('')}<fluent-button class="pip-save">${trUi('pip.save')}</fluent-button><div class="pip-message" role="status"></div>`;
      $('.pip-save', box).addEventListener('click', async () => {
        const message = $('.pip-message', box);
        const selectedScenes = $$('.pip-scene', box).filter(row => $('.pip-use', row).checked)
          .map(row => ({ t0: Number($('.pip-start', row).value), t1: Number($('.pip-end', row).value) }));
        try {
          await api(`/api/assets/${aid}`, { method: 'PATCH', body: { pip_scenes: selectedScenes } });
          if (gone()) return;
          asset.pip_scenes = selectedScenes;
          message.innerHTML = info(trUi('pip.saved'), 'success');
        } catch (e) { if (!gone()) message.innerHTML = errorBar(e); }
      });
    } catch (e) { if (!gone()) box.innerHTML = errorBar(e); }
    finally { if (!gone()) button.disabled = false; }
  }));
  // optional presentation file: its slides are rendered to sharp images that replace the recorded slide wherever they match
  $$('input.deck-file').forEach(input => input.addEventListener('change', async () => {
    const file = input.files?.[0]; if (!file) return;
    const message = $('.deck-msg', input.closest('.deck-box'));
    input.disabled = true;
    message.innerHTML = `<span class="caption">${trUi('deck.rendering', [esc(file.name)])}</span><fluent-progress-bar></fluent-progress-bar>`;
    try {
      const fd = new FormData(); fd.append('file', file);
      const res = await fetch(`/api/assets/${encodeURIComponent(input.dataset.asset)}/deck`, { method: 'POST', headers: { 'X-VideoCreator': '1' }, body: fd });
      const data = await res.json().catch(() => ({}));
      if (!res.ok) throw Object.assign(new Error(data?.error?.message ?? res.statusText), { code: data?.error?.code });
      if (gone()) return;
      router();
    } catch (e) { if (!gone()) { message.innerHTML = errorBar(e); input.disabled = false; } }
  }));
  $$('.deck-del').forEach(b => b.addEventListener('click', async () => {
    try { await api(`/api/assets/${encodeURIComponent(b.dataset.asset)}/deck`, { method: 'DELETE' }); if (!gone()) router(); }
    catch (e) { if (!gone()) $('.deck-msg', b.closest('.deck-box')).innerHTML = errorBar(e); }
  }));

  // file input / drag & drop upload with progress (streams into the project folder)
  const upload = (file) => new Promise((resolve, reject) => {
    const fd = new FormData(); fd.append('file', file); fd.append('meeting_recording', $('#meetingNew').checked ? 'true' : 'false');
    const xhr = new XMLHttpRequest();
    xhr.open('POST', `/api/projects/${id}/assets/upload`); xhr.setRequestHeader('X-VideoCreator', '1');
    $('#upload').innerHTML = `<span class="caption">${trUi('m376', [esc(file.name)])}</span><fluent-progress-bar id="up" max="100" value="0"></fluent-progress-bar>`;
    xhr.upload.onprogress = (e) => { if (e.lengthComputable) $('#up')?.setAttribute('value', String(Math.round(e.loaded / e.total * 100))); };
    xhr.onload = () => { const data = xhr.responseText ? JSON.parse(xhr.responseText) : {}; xhr.status < 300 ? resolve(data) : reject(Object.assign(new Error(data?.error?.message ?? xhr.statusText), { code: data?.error?.code })); };
    xhr.onerror = () => reject(new Error(trUi('m377')));
    xhr.send(fd);
  });
  const handle = async (file) => { try { await upload(file); router(); } catch (e) { $('#assetMsg').innerHTML = errorBar(e); $('#upload').innerHTML = ''; } };
  $('#pick').addEventListener('click', () => $('#file').click());
  $('#file').addEventListener('change', () => $('#file').files[0] && handle($('#file').files[0]));
  const drop = $('#drop');
  drop.addEventListener('dragover', (e) => { e.preventDefault(); drop.classList.add('over'); });
  drop.addEventListener('dragleave', () => drop.classList.remove('over'));
  drop.addEventListener('drop', (e) => { e.preventDefault(); drop.classList.remove('over'); const f = e.dataTransfer.files[0]; if (f) handle(f); });
  $('#byPath').addEventListener('submit', async (ev) => {
    ev.preventDefault();
    try { await api(`/api/projects/${id}/assets`, { method: 'POST', body: { path: $('#path').value, meeting_recording: $('#meetingNew').checked } }); router(); }
    catch (e) { $('#assetMsg').innerHTML = errorBar(e); }
  });
  $$('.rights').forEach(cb => cb.addEventListener('change', async () => {
    if (!cb.checked) return;
    try { await api(`/api/projects/${id}/rights`, { method: 'POST', body: { asset_id: cb.dataset.asset, confirmed: true } }); router(); }
    catch (e) { $('#assetMsg').innerHTML = errorBar(e); }
  }));
  const presetChecks = $$('#presets [role=checkbox]');
  const showLayout = () => {
    const el = $('#layoutPreview'), lp = layouts.find(l => l.preset_id === selected), p = presets.find(x => x.id === selected);
    // A single video still needs a layout preview when the scene card is enabled.
    if (el) el.innerHTML = lp && p && (assets.length > 1 || opts.scene_descriptions) ? layoutPanel(opts.scene_descriptions ? { ...lp, scene: { enabled: true, program: opts.program_name } } : lp, p, assets, roleLabel) : '';
  };
  refreshLayout = showLayout;
  showLayout();
  const choose = (el) => {
    if (el.getAttribute('aria-disabled') === 'true') return;
    const pid = el.dataset.id;
    if (selectedIds.includes(pid)) {
      selectedIds = selectedIds.filter(id => id !== pid);
      if (selected === pid && selectedIds.length) selected = selectedIds.at(-1);
    } else { selectedIds.push(pid); selected = pid; }
    presetChecks.forEach(c => {
      const checked = selectedIds.includes(c.dataset.id);
      c.closest('.preset').classList.toggle('selected', checked); c.setAttribute('aria-checked', String(checked));
    });
    saveOpts(); showLayout(); showCost();
    const estimatePreset = selected;
    if (assets.length) api(`/api/projects/${id}/estimate?preset=${encodeURIComponent(estimatePreset)}`).then(e => { if (!gone() && selected === estimatePreset) { estimate = e; showSeries(); showCost(); showClarityEstimate(); } }).catch(() => { });
  };
  presetChecks.forEach(el => {
    el.addEventListener('click', () => choose(el));
    el.addEventListener('keydown', e => { if (e.key === ' ' || e.key === 'Enter') { e.preventDefault(); choose(el); } });
  });
  // The example links are outside the checkbox and remain independently usable.
  $$('#presets .preset').forEach(card => card.addEventListener('click', (e) => {
    const r = $('[role=checkbox]', card);
    if (e.target.closest('a') || r.contains(e.target) || r.getAttribute('aria-disabled') === 'true') return;
    choose(r);
  }));
  $('#gen').addEventListener('click', async () => {
    delete $('#genMsg').dataset.shortCountError;
    if (notReady) {
      $('#genMsg').innerHTML = info(`${notReady}。`, 'warning');
      setPanelOpen($('.step-col[data-panel="source"]'), true);
      (!assets.length ? $('#pick') : $$('.rights').find(c => !c.checked))?.focus();
      return;
    }
    if (hasUnsavedTrim()) {
      const mainChanged = d.project.body_trim && d.project.body_trim.asset_id !== trimMain.id;
      $('#genMsg').innerHTML = info(mainChanged ? trUi('trim.mainChanged') : trUi('trim.unsaved'), 'warning');
      $('[data-group="trim"]').open = true;
      $('#trim-save').focus();
      return;
    }
    const { series, series_by, parts, part_minutes, short, ...rest } = opts;
    if (shortPreset && short !== 'off' && !shortCountValid()) {
      showShortCountError();
      $('#genMsg').innerHTML = info(trUi('short.countInvalid'), 'warning');
      $('#genMsg').dataset.shortCountError = 'true';
      setPanelOpen($('.step-col[data-panel="pattern"]'), true);
      $('#shortCount').focus();
      return;
    }
    const only = isShortOnly();
    const options = { ...rest, parts: !only && series && series_by === 'parts' ? Number(parts) : null, part_minutes: !only && series && series_by !== 'parts' ? Number(part_minutes) : null,
      tsukkomi: only && !shortPreset.telop.types.includes('tsukkomi') ? false : rest.tsukkomi,
      speaker_introduction: only ? null : rest.speaker_introduction, reuse_analysis: reuseAnalysis, skip_analysis: skipAnalysis };
    if (skipAnalysis && ((shortPreset && short !== 'off') || (series && !only))) {
      $('#genMsg').innerHTML = info(trUi('analysis.noneUnsupported'), 'warning');
      $('[data-group="analysis"]').open = true;
      return;
    }
    if ((!shortPreset || short !== 'only') && !selectedIds.length) {
      $('#genMsg').innerHTML = info(trUi('patterns.required'), 'warning');
      setPanelOpen($('.step-col[data-panel="pattern"]'), true);
      presetChecks.find(c => c.getAttribute('aria-disabled') !== 'true')?.focus();
      return;
    }
    const presetIds = !shortPreset || short === 'off' ? [...selectedIds] : short === 'only' ? [shortPreset.id] : [...selectedIds, shortPreset.id];
    const button = $('#gen'); button.disabled = true;
    try {
      clearTimeout(maskSaveTimer);
      if (!await saveOpts()) return;
      const r = await api(`/api/projects/${id}/jobs`, { method: 'POST', body: { preset_ids: presetIds, options, derived_from_job_id: derivedFrom?.project === id ? derivedFrom.job : null } }); derivedFrom = null; location.hash = `#/job/${r.job_id}`;
    }
    catch (e) { $('#genMsg').innerHTML = errorBar(e); }
    finally { button.disabled = false; }
  });
}

// ---------------- patterns: every generation of a project, side by side ----------------
let derivedFrom = null;   // { project, job }: the pattern whose settings were carried over; sent with the next generation
const JOB_STATE = { ready: 'm378', done: 'm378', failed: 'm379', cancelled: 'm380' };
function patternSummary(j, presets) {
  const o = j.options ?? {};
  const scope = { economy: trUi('m158'), balanced: trUi('m160'), full: trUi('m162') }[o.scope] ?? o.scope;
  const bits = [trUi('m381', [scope])];
  if (o.parts) bits.push(trUi('m382', [o.parts])); else if (o.part_minutes) bits.push(trUi('m383', [o.part_minutes]));
  bits.push(`BGM: ${o.bgm === 'auto' ? trUi('m169') : o.bgm === 'none' ? trUi('m041') : trUi('m321')}`);
  if (o.opening) bits.push(trUi('m255')); if (o.closing) bits.push(trUi('m256'));
  if (o.scene_cards) bits.push(trUi('m384')); if (o.tsukkomi) bits.push(trUi('m385', [{ telop: trUi('m177'), card: trUi('m325') }[o.tsukkomi_style] ?? trUi('m169')]));
  if (o.scene_descriptions) bits.push(o.program_name ? `${trUi('sceneDescription.title')} (${trUi('sceneDescription.programSummary', [o.program_name])})` : trUi('sceneDescription.title'));
  if (o.today_agenda) bits.push(trUi('agenda.title'));
  if (o.chapter_recap) bits.push(trUi('recap.title'));
  if (o.speaker_introduction?.enabled) bits.push(trUi('speaker.summary', [o.speaker_introduction.people.length]));
  if (o.people_focus) bits.push(trUi('peopleFocus.label'));
  if (o.speech_clarity) bits.push(trUi('clarity.title'));
  if (o.orientation === 'portrait') bits.push(trUi('out.portrait')); else if (o.orientation === 'landscape') bits.push(trUi('out.landscape'));
  if (o.mask_words?.length) bits.push(trUi('m386', [o.mask_words.length]));
  if (o.make_engage_image) bits.push(trUi('engageImage.title'));
  if (j.instruction) bits.push(trUi('m387', [j.instruction]));
  if (o.skip_analysis) bits.push(trUi('analysis.noneShort'));
  else if (o.reuse_analysis === false) bits.push(trUi('m388'));
  return bits.join(' · ');
}
async function loadPatterns(projectId, presets, patterns) {
  const gone = routeGuard();
  const box = $('#patternList'); if (!box) return;
  let items;
  try { items = await patterns; }
  catch (error) { if (!gone()) $('#patternMsg').innerHTML = errorBar(error); return; }
  if (gone() || !$('#patternList')) return;
  for (const x of items) {
    x.preset_names = x.job.preset_ids.map((id, i) => presets.find(p => p.id === id)?.name ?? x.preset_names[i] ?? id);
  }
  $('#patternCount').textContent = String(items.length);
  const ids = new Set(items.map(x => x.job.id));
  box.innerHTML = items.length ? items.map(x => {
    const j = x.job, finished = j.status in JOB_STATE;
    const state = JOB_STATE[j.status] ? trUi(JOB_STATE[j.status]) : trUi('m389');
    const parent = j.derived_from_job_id && ids.has(j.derived_from_job_id) ? `<span class="caption">${trUi('m390', [esc(items.find(y => y.job.id === j.derived_from_job_id).preset_names.join(trUi('m329')))])}</span>` : '';
    return `<div class="pattern" data-job="${esc(j.id)}">
      <div>
        <div><b>${esc(x.preset_names.join(trUi('m329')))}</b> <fluent-badge appearance="tint" color="${j.status === 'failed' ? 'danger' : finished ? 'success' : 'informative'}">${state}</fluent-badge>
          <span class="caption">${esc(formatDate(j.created_at))}</span> ${parent}</div>
        <div class="caption">${esc(patternSummary(j, presets))}</div>
        <div class="caption">${trUi('m393', [x.candidates, x.approved, x.exported])}</div>
      </div>
      <div class="row">
        <fluent-anchor-button size="small" href="${canOpenReview(j) && finished ? `#/job/${esc(j.id)}` : analysisHref(j.id)}">${finished ? trUi('m391') : trUi('m392')}</fluent-anchor-button>
        <fluent-button size="small" class="reuse" data-job="${esc(j.id)}" ${finished ? '' : 'disabled'} aria-label="${trUi('m394', [esc(x.preset_names.join(trUi('m329')))])}">${trUi('m395')}</fluent-button>
        <fluent-button size="small" appearance="subtle" class="rm" data-job="${esc(j.id)}" ${x.busy ? 'disabled' : ''} aria-label="${trUi('m396', [esc(x.preset_names.join(trUi('m329')))])}">${trUi('m122')}</fluent-button>
      </div>
      <div class="rm-confirm" hidden style="grid-column:1/-1"></div>
    </div>`;
  }).join('') : `<p class="caption">${trUi('m397')}</p>`;
  $$('#patternList .reuse').forEach(b => b.addEventListener('click', async () => {
    const x = items.find(y => y.job.id === b.dataset.job);
    const isShort = (job) => presets.find(p => p.id === job?.preset_ids[0])?.short === true;
    // a short runs with normalized options (portrait, no series/inserts): take the settings from the pattern made with it, else keep the saved ones
    const companion = items.find(y => y.job.id === x.job.companion_job_id)?.job;
    const base = isShort(x.job) ? companion : x.job;
    const short = isShort(x.job) ? (companion ? 'with' : 'only') : companion && isShort(companion) ? 'with' : 'off';
    try {
      const kept = base ? null : (await api(`/api/projects/${projectId}`)).project.generation_settings ?? {};
      const o = base ? base.options ?? {} : { ...kept, ...(x.job.options ?? {}), orientation: kept.orientation, people_focus: kept.people_focus, opening: kept.opening, closing: kept.closing, scene_cards: kept.scene_cards, speaker_introduction: kept.speaker_introduction, tsukkomi_style: kept.tsukkomi_style, parts: kept.series && kept.series_by === 'parts' ? kept.parts : null, part_minutes: kept.series && kept.series_by !== 'parts' ? kept.part_minutes : null };
      await api(`/api/projects/${projectId}/generation-settings`, { method: 'PUT', body: {
        preset_id: base ? base.preset_ids[0] : kept.preset_id ?? 'P4', preset_ids: base ? [base.preset_ids[0]] : kept.preset_ids, short, short_count: o.short_count ?? kept.short_count ?? 3, scope: o.scope ?? 'balanced', bgm: o.bgm ?? 'auto', sfx: o.sfx ?? true, tsukkomi: !!o.tsukkomi, tsukkomi_style: o.tsukkomi_style ?? 'auto', orientation: o.orientation ?? 'auto',
        series: !!(o.parts || o.part_minutes), series_by: o.parts ? 'parts' : 'minutes', parts: o.parts ?? 2, part_minutes: o.part_minutes ?? 15,
        opening: !!o.opening, closing: !!o.closing, scene_cards: !!o.scene_cards, scene_descriptions: !!o.scene_descriptions, program_name: typeof o.program_name === 'string' ? o.program_name : '', today_agenda: !!o.today_agenda, chapter_recap: !!o.chapter_recap, speaker_introduction: o.speaker_introduction ?? null, people_focus: !!o.people_focus, speech_clarity: !!o.speech_clarity, mask_words: o.mask_words ?? [],
        audio_gap_cut: ['keep', 'all', 'selected'].includes(o.audio_gap_cut) ? o.audio_gap_cut : 'keep', audio_gap_ids: o.audio_gap_ids ?? [],
        make_engage_image: o.make_engage_image ?? false, engage_image_deployment: o.engage_image_deployment ?? '' } });
      derivedFrom = { project: projectId, job: x.job.id };
      await router();
      // router() puts the page back where it was (also on the next frame); move to the generate button after that
      requestAnimationFrame(() => $('#gen')?.scrollIntoView({ block: 'center' }));
      $('#genMsg').innerHTML = info(trUi('m398'), 'success');
    } catch (e) { $('#patternMsg').innerHTML = errorBar(e); }
  }));
  $$('#patternList .rm').forEach(b => b.addEventListener('click', () => {
    const row = b.closest('.pattern'), box = $('.rm-confirm', row), x = items.find(y => y.job.id === b.dataset.job);
    box.hidden = false;
    box.innerHTML = `<fluent-message-bar intent="warning" layout="multiline">${trUi('delete.patternLine', [esc(x.preset_names.join(trUi('m329')))])}</fluent-message-bar>
      <div class="row"><fluent-button size="small" appearance="primary" class="rm-ok">${trUi('m401')}</fluent-button><fluent-button size="small" class="rm-cancel">${trUi('m402')}</fluent-button></div>`;
    $('.rm-cancel', box).addEventListener('click', () => { box.hidden = true; box.innerHTML = ''; b.focus(); });
    $('.rm-ok', box).addEventListener('click', async () => {
      $('.rm-ok', box).disabled = true;
      try {
        await api(`/api/jobs/${encodeURIComponent(b.dataset.job)}`, { method: 'DELETE' });
        if (derivedFrom?.job === b.dataset.job) derivedFrom = null;
        await router();
        $('#patternMsg').innerHTML = info(trUi('m403', [x.preset_names.join(trUi('m329'))]), 'success');
      } catch (e) { box.insertAdjacentHTML('beforeend', errorBar(e)); $('.rm-ok', box).disabled = false; }
    });
    $('.rm-cancel', box).focus();
  }));
}

// ---------------- job: progress (SSE) + candidates ----------------
// a short made together with another pattern (and that pattern) link to each other
const companionLink = (j) => j.companion_job_id ? `<fluent-anchor-button href="#/job/${esc(j.companion_job_id)}" appearance="subtle">${trUi('short.companion')}</fluent-anchor-button>` : '';
async function job(jobId, showAnalysis = false) {
  const gone = routeGuard();
  const j = await api(`/api/jobs/${jobId}`);
  if (gone()) return;
  let complete = jobReady(j);
  let reviewUnlocked = canOpenReview(j);
  if (reviewUnlocked && !showAnalysis) return candidates(j);
  await saveWorkflowState(j.project_id, { step: 'job', job_id: j.id });
  if (gone()) return;
  const setAnalysisSteps = () => setSteps(1, reviewUnlocked ? 2 : 1, withStepCtx({
    0: `#/p/${j.project_id}/settings`, ...(reviewUnlocked ? { 2: `#/job/${j.id}` } : {}),
  }, j.project_id, j.id));
  setAnalysisSteps();
  const started = Date.now();
  const stages = jobStages().map(([key, label, start], i, all) => ({ key, label, start, span: (all[i + 1]?.[2] ?? 100) - start }));
  const analysisMode = j.options?.skip_analysis ? trUi('analysis.noneShort') : j.options?.reuse_analysis === false ? trUi('m408') : trUi('m409');
  const skeleton = (failed) => {
    main.innerHTML = `
      <h1 id="jobTitle">${failed ? (failed.code === 'CANCELLED' ? trUi('m380') : trUi('m379')) : complete ? `${trUi('m006')} — ${trUi('m378')}` : trUi('m411')}</h1>
      <div class="grid cols-2 job-layout">
        <section class="card">
          ${failed ? errorBar(failed) : `
            <div class="job-progress-head"><strong id="jobPct" class="job-progress-pct">0%</strong><strong id="jobStage"></strong></div>
            <div id="jobBar" class="job-progress-track" role="progressbar" aria-label="${trUi('m405')}" aria-valuemin="0" aria-valuemax="100" aria-valuenow="0">
              ${stages.map(({ span }) => `<span class="job-progress-segment" style="flex-grow:${span}"><span></span></span>`).join('')}
            </div>`}
          <p class="caption job-progress-meta">${complete ? '' : `${trUi('m412')} <span id="elapsed">0:00</span><span id="eta"></span>${j.cost ? trUi('m407', [j.cost.estimated_jpy.toFixed(1)]) : ''} · `}${analysisMode}</p>
          ${failed ? '' : `<p id="jobMsg" aria-live="polite"></p>
            <div id="stepBox" class="progress-row" hidden><span id="stepLabel" class="caption"></span><fluent-progress-bar id="stepBar" max="100" aria-label="${trUi('m406')}"></fluent-progress-bar><span id="stepPct" class="caption pct"></span></div>`}
          <ol id="stages" class="job-stages" role="list">${stages.map(({ key, label }) => `<li class="stage" data-stage="${key}"><span class="dot" aria-hidden="true"></span><span>${label}</span><span class="caption stage-status"></span></li>`).join('')}</ol>
          <div class="row" style="margin-top:12px">
            <fluent-anchor-button id="jobReview" href="#/job/${esc(j.id)}" appearance="primary" ${reviewUnlocked ? '' : 'hidden'}>${trUi('m008')}</fluent-anchor-button>
            ${failed ? `<fluent-anchor-button href="#/p/${esc(j.project_id)}/settings">${trUi('m410')}</fluent-anchor-button>` : `
            ${complete ? '' : `<fluent-button id="pause">${trUi('act.pause')}</fluent-button><fluent-button id="resume" appearance="primary" hidden>${trUi('act.resume')}</fluent-button><fluent-button id="cancel">${trUi('m278')}</fluent-button>`}`}${companionLink(j)}</div>
          ${failed || complete ? '' : '<div id="cancelMsg" role="status" aria-live="polite"></div>'}
          ${failed || complete ? '' : `<section id="firstSeriesPreview" hidden>
            <h2>${trUi('job.firstPreview')}</h2><p id="firstSeriesHint" class="caption">${trUi('job.firstPreviewWait')}</p>
            <div id="firstSeriesPlayer"></div>
          </section>`}
        </section>
        <section class="card"><h2>${trUi('m413')}</h2>
          <ul class="caption" style="line-height:20px">
            <li>${trUi('m414')}</li>
            <li>${trUi('m415')}</li>
            <li>${trUi('m416')}</li>
            <li>${trUi('m417')}</li>
            <li>${trUi('m418')}</li>
            <li>${trUi('m419')}</li>
            <li>${trUi('m420')}</li>
          </ul></section>
      </div>`;
    const cancel = $('#cancel');
    cancel?.addEventListener('click', async () => {
      cancel.disabled = true;
      const notice = $('#cancelMsg');
      notice.innerHTML = '';
      try {
        await api(`/api/jobs/${jobId}/cancel`, { method: 'POST' });
        if (!gone() && cancel.isConnected) notice.innerHTML = info(trUi('job.cancelling'));
      } catch (e) {
        if (!gone() && cancel.isConnected) { notice.innerHTML = errorBar(e); cancel.disabled = false; }
      }
    });
    for (const act of ['pause', 'resume']) {
      const btn = $(`#${act}`);
      btn?.addEventListener('click', async () => {
        btn.disabled = true;
        const notice = $('#cancelMsg');
        notice.innerHTML = '';
        try {
          await api(`/api/jobs/${jobId}/${act}`, { method: 'POST' });
          if (!gone() && btn.isConnected && act === 'pause' && !paused) notice.innerHTML = info(trUi('job.pausing'));
        } catch (e) {
          if (!gone() && btn.isConnected) notice.innerHTML = errorBar(e);
        } finally { if (btn.isConnected) btn.disabled = false; }
      });
    }
    if (!showAnalysis) $('#jobReview')?.addEventListener('click', event => { event.preventDefault(); router(); });
  };
  const showFirstPreview = (id) => {
    const panel = $('#firstSeriesPreview'), player = $('#firstSeriesPlayer');
    if (!panel || (player.dataset.renderId ?? '') === (id ?? '')) return;
    player.dataset.renderId = id ?? '';
    player.innerHTML = id ? phone(`/api/media/${encodeURIComponent(id)}`) : '';
    panel.hidden = !id;
  };
  // A paused job shows where it stopped: the stage its progress had reached, marked as paused.
  let paused = false;
  const stageAt = progress => stages.findLast(({ start }) => (progress ?? 0) * 100 >= start)?.key ?? stages[0]?.key;
  const setPaused = (p, u) => {
    paused = p;
    const pause = $('#pause'), resume = $('#resume'), notice = $('#cancelMsg');
    if (pause) pause.hidden = p;
    if (resume) resume.hidden = !p;
    if (notice) notice.innerHTML = p ? info(trUi('act.pausedHere')) : '';
    if (p) update({ ...u, stage: last.stage && stages.some(s => s.key === last.stage) ? last.stage : stageAt(u.progress) }, trUi('act.s.paused'));
  };
  // Keep the progress elements mounted between SSE updates.
  let stepKey = null, stepT0 = 0;
  const updateElapsed = () => { const el = $('#elapsed'); if (el) el.textContent = fmt((Date.now() - started) / 1000); };
  const update = (u, stopped = '') => {
    const idx = stages.findIndex(s => s.key === u.stage);
    const message = jobMessage(u), label = complete ? trUi('m378') : stages[idx]?.label ?? message;
    const detail = label === message ? '' : message, msg = $('#jobMsg');
    if (msg && msg.textContent !== detail) msg.textContent = detail;
    const pct = Math.round((u.progress ?? 0) * 100);
    const track = $('#jobBar');
    if (track) {
      track.setAttribute('aria-valuenow', String(pct));
      $('#jobPct').textContent = `${pct}%`;
      $('#jobStage').textContent = label;
      [...track.children].forEach((el, i) => {
        const { start, span } = stages[i];
        el.style.setProperty('--job-fill', `${Math.max(0, Math.min(100, (pct - start) / span * 100))}%`);
        el.classList.toggle('active', i === idx);
      });
    }
    const step = u.step_progress;
    const stepPct = typeof step === 'number' ? Math.round(step * 100) : null;
    const box = $('#stepBox');
    if (box) {
      box.hidden = idx < 0;
      $('#stepLabel').textContent = u.step ? serverText(u.step, label) : label;
      const bar = $('#stepBar');
      if (stepPct !== null) { bar.setAttribute('value', String(stepPct)); $('#stepPct').textContent = `${stepPct}%`; }
      else { bar.removeAttribute('value'); $('#stepPct').textContent = ''; }
    }
    // An average of overlapping renders does not predict when the last one will finish.
    const key = `${u.stage}|${(u.step ?? '').split(':')[0]}`;
    if (key !== stepKey) { stepKey = key; stepT0 = Date.now(); }
    const stepElapsed = (Date.now() - stepT0) / 1000;
    const eta = $('#eta');
    if (eta) eta.textContent = !stopped && u.step !== parallelPreviewStep && typeof step === 'number' && step >= 0.05 && step < 1 && stepElapsed > 3 ? trUi('m421', [fmt(stepElapsed * (1 - step) / step)]) : '';
    // Face analysis can revisit "analyzing" after selection without undoing completed work.
    const furthest = stages.findLastIndex(({ start }) => (u.progress ?? 0) * 100 >= start);
    const completedBefore = complete ? stages.length : idx >= 0 && idx < furthest ? furthest + 1 : idx;
    $$('#stages .stage').forEach((el, i) => {
      const current = i === idx;
      const done = !current && i < completedBefore;
      el.classList.toggle('done', done);
      el.classList.toggle('active', current && !stopped);
      el.classList.toggle('stopped', current && !!stopped);
      if (current && !stopped) el.setAttribute('aria-current', 'step');
      else el.removeAttribute('aria-current');
      el.lastElementChild.textContent = done ? trUi('m378') : current ? stopped || trUi('m423') : '';
    });
  };
  let last = { stage: j.status, progress: j.progress, message: j.message, first_preview_id: j.first_preview_id };
  const unlockReview = (id) => {
    if (!id) return;
    showFirstPreview(id);
    if (reviewUnlocked) return;
    reviewUnlocked = true;
    $('#jobReview').hidden = false;
    setAnalysisSteps();
  };
  const showStopped = (cur) => {
    reviewUnlocked = canOpenReview(cur);
    setAnalysisSteps();
    skeleton({ message: cur.message, code: cur.error_code ?? (cur.status === 'cancelled' ? 'CANCELLED' : '') });
    update(last, cur.status === 'cancelled' ? trUi('m380') : trUi('m379'));
  };
  if (jobStopped(j)) { showStopped(j); return; }
  skeleton(null);
  if (complete) { update({ ...last, progress: 1 }); return; }
  unlockReview(j.first_preview_id);
  if (j.status === 'paused') setPaused(true, last); else update(last);
  const timer = setInterval(updateElapsed, 1000);
  const es = new EventSource(`/api/jobs/${jobId}/events`);
  es.onmessage = async (ev) => {
    if (gone()) return;
    const u = JSON.parse(ev.data);
    if (u.stage === 'ready' || u.stage === 'done') {
      es.close(); clearInterval(timer);
      unlockReview(u.first_preview_id);
      // Do not unmount the video while someone is watching the first episode.
      if ($('#firstSeriesPlayer video')) {
        complete = true;
        $('#jobTitle').textContent = `${trUi('m006')} — ${trUi('m378')}`;
        $('#firstSeriesHint').textContent = trUi('job.firstPreviewDone');
        $('#jobReview').hidden = false;
        for (const selector of ['#pause', '#resume', '#cancel', '#cancelMsg']) $(selector).hidden = true;
        update(u);
        return;
      }
      if (showAnalysis) { location.hash = `#/job/${jobId}`; return; }
      await router();
      return;
    }
    if (u.stage === 'failed' || u.stage === 'cancelled') {
      es.close(); clearInterval(timer);
      try {
        const cur = await api(`/api/jobs/${jobId}`);
        if (!gone()) showStopped(cur);
      } catch (e) {
        if (!gone()) { showStopped({ status: u.stage, message: u.message, first_preview_id: u.first_preview_id }); main.insertAdjacentHTML('afterbegin', errorBar(e)); }
      }
      return;
    }
    unlockReview(u.first_preview_id);
    if (u.stage === 'paused') { setPaused(true, u); return; }
    if (paused) setPaused(false);
    last = u;
    update(u);
  };
  cleanup = () => { es.close(); clearInterval(timer); };
}

async function candidates(j) {
  const gone = routeGuard();
  setSteps(2, 2, { 0: `#/p/${j.project_id}/settings`, 1: analysisHref(j.id) });
  const list = await api(`/api/jobs/${j.id}/candidates`);
  if (gone()) return;
  await saveWorkflowState(j.project_id, { step: 'candidates', job_id: j.id });
  if (gone()) return;
  setSteps(2, 2, jobStepLinks(j));
  if (list.length && list[0].candidate.series) return seriesView(j, list);
  const bar = (label, v) => `<span>${label}</span><span class="bar"><span style="width:${v * 10}%"></span></span><span>${Number(v).toFixed(v % 1 ? 1 : 0)}</span>`;
  main.innerHTML = `
    <div class="row" style="justify-content:space-between"><h1>${trUi('m443', [list.length])}</h1>
      <div class="row">${safeToggle()}${companionLink(j)}<fluent-anchor-button href="#/p/${esc(j.project_id)}/settings" appearance="subtle">${trUi('m444')}</fluent-anchor-button></div></div>
    ${(j.warnings ?? []).map(w => info(serverText(w), 'warning')).join('')}
    <p class="caption">${trUi('m445', [esc(j.llm_model ?? ''), esc(j.prompt_version ?? ''), (j.cost?.estimated_jpy ?? 0).toFixed(2), Object.values(j.stage_seconds ?? {}).reduce((a, b) => a + b, 0).toFixed(0)])}</p>
    <div id="candidateRefreshError" aria-live="polite"></div>
    ${workProgress(j, list)}
    <div class="grid cols-cands">
      ${list.map(x => { const c = x.candidate; return `
        <article class="card stack" aria-label="${trUi('m436', [c.rank])}">
          <div class="card-head"><b>#${c.rank}</b><span class="badges"><span data-preview-badges></span><fluent-badge appearance="tint" color="brand">${trUi('m437', [(c.segments.reduce((a, s) => a + s.t1 - s.t0, 0)).toFixed(0)])}</fluent-badge>${c.source === 'fallback' ? `<fluent-badge appearance="tint" color="warning">${trUi('m425')}</fluent-badge>` : ''}</span></div>
          <div data-candidate-preview></div>
          <div class="headline">${esc(c.headline || c.hook_text || trUi('m427'))}</div>
          <div class="caption">${c.segments.map(s => `${fmt(s.t0)}–${fmt(s.t1)}`).join(' + ')}</div>
          <p>${esc(c.reason)}</p>
          <div class="scores">${bar(trUi('m428'), c.scores.hook)}${bar(trUi('m429'), c.scores.standalone)}${bar(trUi('m430'), c.scores.payoff)}${bar(trUi('m431'), c.scores.emotion)}${bar(trUi('m432'), c.scores.signal)}${bar(trUi('m433'), c.scores.final)}</div>
          ${c.notes?.length ? `<details><summary class="caption">${trUi('m434', [c.notes.length])}</summary><ul class="notes">${c.notes.map(n => `<li>${esc(serverText(n))}</li>`).join('')}</ul></details>` : ''}
          <fluent-anchor-button data-review-link href="#/ep/${esc(c.edit_plan_id)}">${trUi('m438')}</fluent-anchor-button>
          ${approvalBlock(x, trUi('m435', [c.rank]))}
        </article>`; }).join('')}
    </div>
    ${batchBox()}
    <section class="card" id="regenBox" style="margin-top:16px" ${jobReady(j) ? '' : 'hidden'}>
      <h2>${trUi('m446')}</h2>
      <div class="chips" id="chips">${[trUi('m439'), trUi('m440'), trUi('m441'), trUi('m442')].map(t => `<fluent-button size="small" data-t="${esc(t)}">${esc(t)}</fluent-button>`).join('')}</div>
      <div class="row" style="margin-top:8px"><fluent-text-input id="instr" maxlength="200" placeholder="${trUi('m447')}" style="flex:1" aria-label="${trUi('m448')}"></fluent-text-input><fluent-button id="regen">${trUi('m449')}</fluent-button></div>
      <div id="regenMsg"></div>
    </section>`;
  wireSafeToggle();
  wireApprovals(j, list);
  $$('#chips fluent-button').forEach(b => b.addEventListener('click', () => { $('#instr').value = b.dataset.t; }));
  $('#regen').addEventListener('click', async () => {
    try { const r = await api(`/api/jobs/${j.id}/regenerate`, { method: 'POST', body: { instruction: $('#instr').value || null, exclude_candidate_ids: [] } }); location.hash = `#/job/${r.job_id}`; }
    catch (e) { $('#regenMsg').innerHTML = errorBar(e); }
  });
}

// ---------------- series (前編/後編): the parts in order ----------------
function seriesView(j, list) {
  const first = list[0].candidate.series;
  main.innerHTML = `
    <div class="row" style="justify-content:space-between"><h1>${trUi('m459', [list.length, first.series_title ? `: ${esc(first.series_title)}` : ''])}</h1>
      <div class="row">${safeToggle()}${companionLink(j)}<fluent-anchor-button href="#/p/${esc(j.project_id)}/settings" appearance="subtle">${trUi('m444')}</fluent-anchor-button></div></div>
    ${(j.warnings ?? []).map(w => info(serverText(w), 'warning')).join('')}
    <p class="caption" id="seriesSummary"></p>
    <div id="candidateRefreshError" aria-live="polite"></div>
        ${workProgress(j, list)}
        <div class="grid cols-cands">
          ${list.map(x => {
            const c = x.candidate, se = c.series;
        return `
        <article class="card stack" aria-label="${esc(se.label)}">
          <div class="card-head"><b>${esc(se.label)}</b><span class="badges"><span data-preview-badges></span><fluent-badge data-preview-duration appearance="tint" color="brand">—</fluent-badge></span></div>
          <div data-candidate-preview></div>
          <div class="headline">${esc(c.hook_text)}</div>
          <div class="caption">${trUi('m457', [fmt(se.body.t0), fmt(se.body.t1)])}</div>
          <p class="caption">${se.part < se.parts ? trUi('m453', [esc(se.boundary)]) : trUi('m454')}</p>
          ${se.chapters?.length ? `<details open><summary class="caption">${trUi('m455', [se.chapters.length])}</summary><ul class="notes">${se.chapters.map(ch => `<li>${fmt(ch.start)} ${esc(ch.title)}</li>`).join('')}</ul></details>` : ''}
          ${c.notes?.length ? `<details><summary class="caption">${trUi('m456', [c.notes.length])}</summary><ul class="notes">${c.notes.map(n => `<li>${esc(serverText(n))}</li>`).join('')}</ul></details>` : ''}
          <fluent-anchor-button data-review-link href="#/ep/${esc(c.edit_plan_id)}">${trUi('m458', [esc(se.label)])}</fluent-anchor-button>
          ${approvalBlock(x, se.label)}
        </article>`;
      }).join('')}
    </div>
    ${batchBox()}
    <p class="caption" style="margin-top:16px">${trUi('m461')}</p>`;
  wireSafeToggle();
  wireApprovals(j, list);
}

// ---------------- approval & export of one or more candidates (review list / series), and their results (deliverables) ----------------
// One job can yield several videos: each is reviewed, approved and exported in step 3; step 4 only shows what was exported.
function videoName(x) { return x.candidate.series?.label ?? trUi('m435', [x.candidate.rank]); }
// once exported, the summary in the file name ({subtitle}); before that, the candidate's headline
function deliverableTitle(x) { return x.subtitle || x.candidate.headline || x.candidate.hook_text || trUi('m427'); }
function pendingPreview(j) {
  return j.status === 'failed' ? trUi('job.previewFailed') : j.status === 'cancelled' ? trUi('job.previewCancelled')
    : j.status === 'paused' ? trUi('act.s.paused') : trUi('job.previewPending');
}
function videoStatus(x, j) {
  if (!reviewAvailable(x)) return { key: j.status, label: pendingPreview(j), color: jobStopped(j) ? 'warning' : 'informative' };
  const e = x.export;
  if (e && (e.state === 'queued' || e.state === 'rendering')) return { key: 'exporting', label: trUi('m462'), color: 'informative' };
  if (e?.state === 'paused') return { key: 'exportPaused', label: trUi('act.s.paused'), color: 'warning' };
  if (x.approval?.stale) return { key: 'stale', label: trUi('m463'), color: 'warning' };
  if (x.final_render_id && !x.final_render_stale) return { key: 'exported', label: trUi('m464'), color: 'success' };
  if (e?.state === 'failed') return { key: 'exportFailed', label: trUi('m493'), color: 'danger' };
  if (e?.state === 'cancelled') return { key: 'exportCancelled', label: trUi('m380'), color: 'warning' };
  if (x.approval) return { key: 'approved', label: trUi('m465'), color: 'brand' };
  return { key: 'todo', label: trUi('m466'), color: 'informative' };
}
const isReviewed = (x) => reviewAvailable(x) && !!x.approval && !x.approval.stale;
// the review queue: the next unapproved video after the current one (wrapping), never the current one itself; null = back to the list to export
function nextToReview(list, epId) {
  const i = list.findIndex(x => x.candidate.edit_plan_id === epId);
  return [...list.slice(i + 1), ...list.slice(0, Math.max(0, i))].find(x => x.candidate.edit_plan_id !== epId && reviewAvailable(x) && !isReviewed(x)) ?? null;
}
function jobStepLinks(j) {
  return withStepCtx({ 0: `#/p/${j.project_id}/settings`, 1: analysisHref(j.id), 2: `#/job/${j.id}`, 3: `#/job/${j.id}/exports` }, j.project_id, j.id);
}
function generationProgress(j, list) {
  if (jobReady(j)) return '';
  return `<p class="caption" role="status">${trUi('job.previewCount', [list.filter(reviewAvailable).length, list.length])} ·
    ${pendingPreview(j)} · <a href="${analysisHref(j.id)}">${trUi('m006')}</a></p>`;
}
// "n of N reviewed" + where to go next; shown on the review list and the deliverables screen
function workProgress(j, list, onExports = false) {
  if (list.length < 2) return '';
  const reviewed = list.filter(isReviewed).length, exported = list.filter(x => x.final_render_id && !x.final_render_stale).length;
  const next = list.find(x => reviewAvailable(x) && !isReviewed(x));
  return `<section class="card work-progress" id="workProgress" aria-label="${trUi('m470')}">
    <div class="row" style="justify-content:space-between;flex-wrap:wrap;gap:8px">
      <div class="stack" style="gap:4px"><b>${trUi('m471', [reviewed, list.length, exported, list.length])}</b>
        ${onExports ? '' : `<span class="caption">${trUi('m472')}</span>`}</div>
      <div class="row">${next ? `<fluent-anchor-button id="nextReview" href="#/ep/${esc(next.candidate.edit_plan_id)}">${trUi('m467', [esc(videoName(next))])}</fluent-anchor-button>` : ''}
        ${onExports ? '' : `<fluent-anchor-button id="toExports" href="#/job/${esc(j.id)}/exports" ${exported ? 'appearance="primary"' : ''}>${trUi('m469', [exported ? trUi('m468', [exported]) : ''])}</fluent-anchor-button>`}</div>
    </div>
    ${generationProgress(j, list)}
    <ol class="video-status">${list.map(x => {
      const s = videoStatus(x, j), name = esc(videoName(x));
      return `<li>${reviewAvailable(x) ? `<a href="#/ep/${esc(x.candidate.edit_plan_id)}">${name}</a>` : name} <fluent-badge appearance="tint" color="${s.color}">${s.label}</fluent-badge></li>`;
    }).join('')}</ol>
  </section>`;
}
function approvalBadge(a) {
  if (!a) return `<fluent-badge appearance="tint" color="informative">${trUi('m473')}</fluent-badge>`;
  if (a.stale) return `<fluent-badge appearance="tint" color="warning">${trUi('m474')}</fluent-badge>`;
  return `<fluent-badge appearance="tint" color="success">${trUi('m465')}</fluent-badge><span class="caption">${esc(formatDate(a.at, { dateStyle: 'short', timeStyle: 'short' }))}${a.by ? ` · ${esc(a.by)}` : ''}</span>`;
}
// readOnly: the deliverables screen shows the state and results only; approving and exporting stay in "review & edit"
function approvalBlock(x, name, readOnly = false) {
  const id = esc(x.candidate.id);
  return `<div class="stack approval" data-cand="${id}" data-name="${esc(name)}">
    <div class="row" style="align-items:center;gap:8px;flex-wrap:wrap"><span class="row appr-badge" style="gap:8px;align-items:center">${approvalBadge(x.approval)}</span></div>
    ${readOnly ? '' : `<div class="row" style="align-items:center;gap:8px;flex-wrap:wrap">
      <fluent-button size="small" class="appr-btn"></fluent-button>
      ${field(trUi('m475'), `<fluent-checkbox slot="input" class="exp-pick" aria-label="${trUi('m476', [esc(name)])}"></fluent-checkbox>`)}
    </div>`}
    <div class="appr-msg" aria-live="polite"></div>
    <div class="progress-row exp-row" hidden><span class="caption exp-label"></span><fluent-progress-bar max="100" aria-label="${trUi('m477', [esc(name)])}"></fluent-progress-bar><span class="caption pct exp-pct"></span></div>
    <p class="caption exp-text" aria-live="polite"></p>
    <div class="act-ctl exp-ctl"></div>
  </div>`;
}
function batchBox() {
  return `<section class="card stack" id="batchBox" style="margin-top:16px">
    <h2>${trUi('m478')}</h2>
    <p class="caption">${trUi('m479')}</p>
    <div class="row"><fluent-button id="pickAll">${trUi('m480')}</fluent-button><fluent-button appearance="primary" id="batchExport" disabled>${trUi('m481')}</fluent-button></div>
    <div class="progress-row" id="batchRow" hidden><span class="caption" id="batchLabel"></span><fluent-progress-bar id="batchBar" max="100" aria-label="${trUi('m482')}"></fluent-progress-bar><span class="caption pct" id="batchPct"></span></div>
    <div id="batchMsg" aria-live="polite"></div>
  </section>`;
}
function wireApprovals(j, list, deliverables = false) {
  const gone = routeGuard();
  const items = new Map(list.map(x => [x.candidate.id, x]));
  const approving = new Set();
  const key = `exportBatch:${j.id}`;
  let batch = JSON.parse(sessionStorage.getItem(key) ?? '[]'); // render ids of the last batch started here
  let timer = null;
  let refreshing = null;
  const block = (cid) => main.querySelector(`.approval[data-cand="${CSS.escape(cid)}"]`);
  const approved = isReviewed;
  // a paused export still holds its request: the video cannot be re-approved or exported again until it is resumed or cancelled
  const active = (x) => x.export && ['queued', 'rendering', 'paused'].includes(x.export.state);
  const setHtml = (el, html) => { if (el.innerHTML !== html) el.innerHTML = html; };
  let progressKey;
  const renderProgress = () => {
    const box = $('#workProgress'), all = [...items.values()];
    const summary = $('#seriesSummary'), first = all[0]?.candidate.series;
    if (summary && first) setHtml(summary, trUi('m460', [first.requested_parts ? trUi('m450', [first.requested_parts, (first.target_sec / 60).toFixed(1)])
      : trUi('m451', [(first.target_sec / 60).toFixed(1)]), fmt(all.reduce((a, x) => a + (x.preview?.duration ?? 0), 0)),
      esc(j.llm_model && j.llm_model !== 'none' ? j.llm_model : trUi('m452')), (j.cost?.estimated_jpy ?? 0).toFixed(2),
      Object.values(j.stage_seconds ?? {}).reduce((a, b) => a + b, 0).toFixed(0)]));
    if ($('#regenBox')) $('#regenBox').hidden = !jobReady(j);
    const k = `${j.status}|${all.map(x => `${videoStatus(x, j).key}:${isReviewed(x)}:${x.final_render_id}:${x.final_render_stale}`).join(',')}`;
    if (k === progressKey) return;
    if (progressKey !== undefined && box) box.outerHTML = workProgress(j, all, deliverables);
    progressKey = k;
  };
  const picked = () => [...items.values()].filter(x => block(x.candidate.id)?.querySelector('.exp-pick')?.checked && approved(x) && !active(x));
  const updateButton = () => {
    const n = picked().length, b = $('#batchExport');
    if (!b) return;
    b.disabled = n === 0;
    b.textContent = n ? trUi('m483', [n]) : trUi('m481');
  };
  const show = (x) => {
    const el = block(x.candidate.id); if (!el) return;
    const card = el.closest('article'), ready = reviewAvailable(x);
    for (const link of card.querySelectorAll('[data-review-link]')) link.hidden = !ready;
    const pv = card.querySelector('[data-candidate-preview]');
    if (pv) {
      const src = ready ? x.preview_url : null, text = ready ? trUi('m426') : pendingPreview(j);
      const sig = src ?? text;
      if (pv.dataset.preview !== sig) {
        pv.dataset.preview = sig;
        pv.innerHTML = src ? phone(src) : `<p class="muted">${esc(text)}</p>`;
      }
    }
    const pending = card.querySelector('[data-preview-pending]');
    if (pending) { pending.hidden = ready; pending.textContent = ready ? '' : pendingPreview(j); }
    const badges = card.querySelector('[data-preview-badges]');
    if (badges) setHtml(badges, x.preview_stale ? `<fluent-badge appearance="tint" color="warning">${trUi('m424')}</fluent-badge>` : qaBadges(x.preview?.qa));
    const duration = card.querySelector('[data-preview-duration]');
    if (duration) duration.textContent = x.preview ? fmt(x.preview.duration) : '—';
    el.hidden = !ready;
    if (!ready) return;
    const headline = deliverables && card.querySelector('.headline');
    if (headline && headline.textContent !== deliverableTitle(x)) headline.textContent = deliverableTitle(x);
    setHtml(el.querySelector('.appr-badge'), approvalBadge(x.approval));
    const btn = el.querySelector('.appr-btn'), pick = el.querySelector('.exp-pick');
    if (btn) {
      btn.textContent = approved(x) ? trUi('m484') : x.approval?.stale ? trUi('m485') : trUi('m486');
      if (approved(x)) btn.removeAttribute('appearance'); else btn.setAttribute('appearance', 'primary');
      btn.disabled = active(x) || approving.has(x.candidate.id);
    }
    if (pick) {
      pick.disabled = !approved(x) || active(x);
      if (pick.disabled && pick.checked) pick.checked = false;
    }
    const e = x.export, row = el.querySelector('.exp-row'), bar = row.querySelector('fluent-progress-bar');
    row.hidden = !active(x) || e.state === 'paused';
    if (active(x) && e.state !== 'paused') {
      const pct = e.state === 'rendering' && typeof e.progress === 'number' ? Math.round(e.progress * 100) : 0;
      bar.setAttribute('value', String(pct));
      el.querySelector('.exp-label').textContent = e.state === 'queued' ? trUi('m487') : trUi('m462');
      el.querySelector('.exp-pct').textContent = `${pct}%`;
    }
    const last = x.final_render_id ? `<a href="#/render/${esc(x.final_render_id)}">${trUi('m488')}</a>` : '';
    setHtml(el.querySelector('.exp-text'),
      e?.state === 'queued' ? trUi('m489')
      : e?.state === 'paused' ? esc(trUi('act.exportPausedHere'))
      : e?.state === 'rendering' ? esc(e.step ? trUi('m491', [serverText(e.step)]) : jobMessage(e))
      : e?.state === 'failed' ? `<span class="fail">${trUi('m493')}</span> <a href="#/render/${esc(e.render_id)}">${trUi('m494')}</a>${last ? trUi('m492', [last]) : ''}`
      : e?.state === 'cancelled' ? trUi('m496', [last ? trUi('m495', [last]) : ''])
      : x.final_render_stale ? `<span class="warnc">${trUi('m497')}</span>`
      : last ? trUi('m498', [last])
      : deliverables ? trUi('deliverables.notYet', [`<a href="#/ep/${esc(x.candidate.edit_plan_id)}">${trUi('m008')}</a>`]) : '');
    const ctl = el.querySelector('.exp-ctl');
    if (ctl) {
      const acts = e?.state === 'paused' ? ['resume', 'cancel'] : active(x) ? ['pause', 'cancel'] : [];
      const sig = `${e?.render_id ?? ''}:${acts.join(',')}`;
      if (ctl.dataset.sig !== sig && !(ctl.dataset.confirm === '1' && acts.includes('cancel'))) {
        const hadFocus = ctl.contains(document.activeElement) ? document.activeElement.dataset.act : null;
        ctl.dataset.sig = sig;
        delete ctl.dataset.confirm;
        ctl.innerHTML = jobControlsHtml(acts, `${trUi('act.k.export')} ${el.dataset.name}`);
        if (hadFocus) (ctl.querySelector(`[data-act="${hadFocus}"]`) ?? ctl.querySelector('button'))?.focus();
      }
      ctl.dataset.render = e?.render_id ?? '';
    }
    const result = el.closest('.export-item')?.querySelector('.export-result');
    if (result) {
      const id = x.final_render_stale ? '' : x.final_render_id ?? '';
      if (result.dataset.render !== id) {
        result.dataset.render = id;
        result.innerHTML = id ? '<div class="stack artifact-body"></div>' : '';
        if (id) exportArtifacts(id, result.firstElementChild);
      }
    }
  };
  const showBatch = () => {
    const xs = [...items.values()].filter(x => x.export && batch.includes(x.export.render_id));
    const row = $('#batchRow');
    if (!row) return;
    if (!xs.length) { row.hidden = true; return; }
    const val = (x) => x.export.state === 'rendering' ? (x.export.progress ?? 0) : ['queued', 'paused'].includes(x.export.state) ? 0 : 1;
    // withdrawn items are not part of the work any more; failed ones are finished (shown separately)
    const work = xs.filter(x => x.export.state !== 'cancelled');
    const pct = work.length ? Math.round(100 * work.reduce((a, x) => a + val(x), 0) / work.length) : 0;
    const n = (s) => xs.filter(x => x.export.state === s).length;
    row.hidden = false;
    $('#batchBar').setAttribute('value', String(pct));
    $('#batchPct').textContent = `${pct}%`;
    const tail = [n('failed') ? trUi('m499', [n('failed')]) : '', n('cancelled') ? trUi('m500', [n('cancelled')]) : ''].filter(Boolean).join(trUi('m329'));
    $('#batchLabel').textContent = trUi('m501', [n('done'), work.length, tail ? `（${tail}）` : '']);
  };
  const follow = () => {
    const watching = analysisPending(j) || [...items.values()].some(active);
    if (!watching) { clearInterval(timer); timer = null; }
    else if (!timer) timer = setInterval(refresh, 1000);
  };
  const refresh = () => refreshing ??= (async () => {
    const job = analysisPending(j) ? await api(`/api/jobs/${j.id}`) : j;
    const fresh = await api(`/api/jobs/${j.id}/candidates`);
    if (gone()) return;
    j = job;
    $('#candidateRefreshError').innerHTML = '';
    for (const x of fresh) { items.set(x.candidate.id, x); show(x); }
    showBatch(); updateButton(); renderProgress();
    follow();
  })().catch(e => {
    if (!gone()) setHtml($('#candidateRefreshError'), errorBar(e));
  }).finally(() => { refreshing = null; });
  const refreshAfterAction = async () => { await refreshing; if (!gone()) await refresh(); };
  for (const x of items.values()) {
    show(x);
    const el = block(x.candidate.id);
    el.querySelector('.appr-btn')?.addEventListener('click', async () => {
      if (approving.has(x.candidate.id)) return;
      approving.add(x.candidate.id);
      const btn = el.querySelector('.appr-btn'); btn.disabled = true;
      el.querySelector('.appr-msg').innerHTML = '';
      try {
        const r = await api(`/api/jobs/${j.id}/candidates/${encodeURIComponent(x.candidate.id)}/approval`, { method: 'PUT', body: { approved: !approved(items.get(x.candidate.id)) } });
        if (gone()) return;
        const cur = { ...items.get(x.candidate.id), approval: r.approval ?? null };
        items.set(x.candidate.id, cur); renderProgress();
        if (approved(cur)) el.querySelector('.exp-pick').checked = true;
      } catch (e) {
        if (gone()) return;
        el.querySelector('.appr-msg').innerHTML = errorBar(e) + (e.detail ? qaList(e.detail) : '');
      } finally {
        approving.delete(x.candidate.id);
        if (!gone()) { show(items.get(x.candidate.id)); updateButton(); }
      }
    });
    el.querySelector('.exp-pick')?.addEventListener('change', updateButton);
    const ctl = el.querySelector('.exp-ctl');
    if (ctl) wireJobControls(ctl, {
      kind: 'export', target: () => ctl.dataset.render, confirmText: () => trUi('act.confirmExport'),
      onDone: () => { if (!gone()) { el.querySelector('.appr-msg').innerHTML = ''; refreshAfterAction(); } },
      onError: err => { if (!gone()) { el.querySelector('.appr-msg').innerHTML = errorBar(err); refresh(); } },
    });
  }
  $('#pickAll')?.addEventListener('click', () => {
    for (const x of items.values()) { const p = block(x.candidate.id)?.querySelector('.exp-pick'); if (p && approved(x) && !active(x)) p.checked = true; }
    updateButton();
  });
  $('#batchExport')?.addEventListener('click', async () => {
    const ids = picked().map(x => x.candidate.id);
    if (!ids.length) return;
    const b = $('#batchExport'); b.disabled = true; $('#batchMsg').innerHTML = '';
    try {
      const r = await api(`/api/jobs/${j.id}/exports`, { method: 'POST', body: { candidate_ids: ids, pattern_names: shownPatternNames(j.preset_ids) } });
      batch = r.exports.map(e => e.render_id);
      sessionStorage.setItem(key, JSON.stringify(batch));
      if (gone()) return;
      for (const x of items.values()) { const p = block(x.candidate.id)?.querySelector('.exp-pick'); if (p) p.checked = false; }
      $('#batchMsg').innerHTML = info(trUi('m502', [batch.length]), 'success');
      await refreshAfterAction();
    } catch (e) {
      if (gone()) return;
      // each item: video name and reason; for a hard QA failure also the failed checks (as in single export)
      const reasons = Array.isArray(e.detail) ? `<ul class="notes">${e.detail.map(d => `<li>${esc(d.name)}: ${esc(errorMessage({ code: d.code, message: d.reason }))}${d.code === 'E-QA-HARDFAIL' && Array.isArray(d.detail) ? qaList(d.detail) : ''}</li>`).join('')}</ul>` : '';
      $('#batchMsg').innerHTML = errorBar(e) + reasons;
      await refresh();
    }
  });
  // preselect what is approved and not yet exported, so one click exports it
  for (const x of items.values()) {
    const pick = block(x.candidate.id)?.querySelector('.exp-pick');
    if (pick && approved(x) && !active(x) && !x.final_render_id) pick.checked = true;
  }
  updateButton(); showBatch(); renderProgress(); follow();
  { const prev = cleanup; cleanup = () => { clearInterval(timer); prev?.(); }; }
}

// ---------------- review & edit ----------------
async function review(epId) {
  const gone = routeGuard();
  setSteps(2);
  let { plan, qa, plan_hash: planHash, approval, final_render_stale: finalStale } = await api(`/api/editplans/${epId}`);
  if (gone()) return;
  await saveWorkflowState(plan.project_id, { step: 'review', edit_plan_id: epId });
  let job = await api(`/api/jobs/${plan.provenance.job_id}`);
  let cands = await api(`/api/jobs/${job.id}/candidates`);
  if (gone()) return;
  setSteps(2, 2, jobStepLinks(job));
  const me = cands.find(x => x.candidate.edit_plan_id === epId);
  const bgmList = (await api(`/api/bgm?project_id=${encodeURIComponent(plan.project_id)}`)).map(b => ({ ...b, name: libraryTrackName(b) }));
  const projAssets = (await api(`/api/projects/${plan.project_id}`)).assets;
  const assetName = (aid) => (projAssets.find(a => a.id === aid)?.path ?? aid).split(/[\\/]/).pop();
  let tr = await api(`/api/assets/${plan.audio.master}/transcript`);
  const presetTelop = (await api('/api/presets')).find(x => x.id === plan.preset.id)?.telop ?? {};
  const capStyle = presetTelop.caption ?? {};
  if (gone()) return;
  const pendingWrites = new Set();
  const writeReview = action => {
    const pending = action();
    pendingWrites.add(pending);
    pending.finally(() => pendingWrites.delete(pending));
    return pending;
  };
  flushLocaleWrites = async () => (await Promise.all([...pendingWrites])).every(result => result !== false);
  const roleName = { teaser: trUi('m503'), reaction: trUi('m504'), wide: trUi('m505'), recap: trUi('m506'), next: trUi('m507') };
  let previewUrl = me?.preview_url, stale = me?.preview_stale ?? false;
  const typeLabel = { caption: trUi('m508'), emphasis: trUi('m509'), hook: trUi('m510'), headline: trUi('m511'), tsukkomi: trUi('m512'), sfx: trUi('m513'), counter: trUi('m514') };
  const width = (s) => [...s].reduce((a, c) => a + (c.charCodeAt(0) < 0x2e80 || (c.charCodeAt(0) >= 0xff61 && c.charCodeAt(0) <= 0xffdc) ? 0.5 : 1), 0);
  // body time → time in the rendered video (mirrors Planning.InsertMap: inserts push later content back)
  const kindOrder = { opening: 0, speaker: 1, recap: 2, card: 3, closing: 4 };
  const active = () => (plan.inserts ?? []).filter(i => i.enabled && i.duration > 0).sort((a, b) => a.at - b.at || kindOrder[a.kind] - kindOrder[b.kind]);
  const finalT = (t, end = false) => t + active().filter(i => i.at < t - 1e-3 || (!end && i.at <= t + 1e-3)).reduce((a, i) => a + i.duration, 0);
  const insertStart = (ins) => { let off = 0; for (const i of active()) { if (i.id === ins.id) break; off += i.duration; } return ins.at + off; };
  const insertName = { opening: trUi('m255'), speaker: trUi('speaker.title'), closing: trUi('m256'), card: trUi('m384'), recap: trUi('recap.name') };
  const llmDest = (await api('/api/settings').catch(() => null))?.transmission?.llm_destination ?? null;
  if (gone()) return;
  let lastRepair = null, repairing = false, approvingQa = false, optimizing = null, lastOpt = null;
  let registeringProperNoun = null, registeredProperNoun = null, properNounRegistrationError = null;
  // 区間を削除 / AIの編集提案 (suggestions keep master times so they stay valid after other cuts move the body timeline)
  let suggesting = false, suggest = null;
  const cutDraft = { start: '', end: '' };
  // 切り替え: candidates from speech are fetched per plan version (plan_hash)
  let switchCands = null, switchLoading = null;
  // timeline view state survives redraws (every edit re-renders the page)
  const tlState = { zoom: null, scrollLeft: 0, snap: true, time: 0, selected: null };
  let tl = null;
  Object.assign(typeLabel, insertName);
  // one list for telops and inserts; the type switches turn a whole type on/off (tsukkomi = overlay telops + pause cards)
  const isTsukkomiCard = (i) => i.kind === 'card' && i.id.startsWith('tsukkomi');
  const groupOf = (i) => isTsukkomiCard(i) ? 'tsukkomi' : i.kind;
  const filterTypes = ['caption', 'emphasis', 'headline', 'counter', 'sfx', 'tsukkomi', 'opening', 'speaker', 'card', 'recap', 'closing'];
  const textSearchState = { query: '', replacement: '', matchCase: false, last: null, result: null };
  const textSearchMarkup = () => `<div class="telop-search row" role="search" aria-label="${trUi('textSearch.label')}">
      <label class="caption">${trUi('textSearch.find')}<input class="native" id="telopFind" type="search" value="${esc(textSearchState.query)}"></label>
      <label class="caption">${trUi('textSearch.replaceWith')}<input class="native" id="telopReplace" value="${esc(textSearchState.replacement)}"></label>
      <label class="caption telop-search-case"><input id="telopFindCase" type="checkbox" ${textSearchState.matchCase ? 'checked' : ''}> ${trUi('textSearch.matchCase')}</label>
      <fluent-button size="small" id="telopFindPrev">${trUi('textSearch.previous')}</fluent-button>
      <fluent-button size="small" id="telopFindNext">${trUi('textSearch.next')}</fluent-button>
      <fluent-button size="small" id="telopReplaceOne">${trUi('textSearch.replace')}</fluent-button>
      <fluent-button size="small" id="telopReplaceAll">${trUi('textSearch.replaceAll')}</fluent-button>
      <span class="caption telop-search-status" id="telopSearchStatus" role="status" aria-live="polite"></span>
    </div>`;
  // Web-searched news items: each shows the page the search returned and when, and stays unapproved (H-08) until a person checks it.
  const tickerPanel = () => {
    const tk = plan.ticker;
    if (!tk?.items?.length) return '';
    const safeUrl = (u) => /^https?:\/\//i.test(u ?? '') ? u : '';
    return `<section class="stack ticker-panel" aria-labelledby="ticker-title">
      <h3 id="ticker-title">${trUi('ticker.title')}</h3>
      <p class="caption">${trUi('ticker.help', [esc(tk.provider ?? ''), tk.retrieved_at ? formatDate(tk.retrieved_at) : '—'])}</p>
      ${tk.queries?.length ? `<p class="caption">${trUi('ticker.queries', [esc(tk.queries.join(' / '))])}</p>` : ''}
      ${tk.items.some(x => x.enabled && !x.approved) ? `<div class="row"><fluent-button size="small" id="approveTicker">${trUi('ticker.approveAll')}</fluent-button></div>` : ''}
      <table class="list"><thead><tr><th class="telop-action-col">${trUi('m524')} / ${trUi('m646')}</th><th>${trUi('ticker.text')}</th><th>${trUi('ticker.source')}</th></tr></thead><tbody>
      ${tk.items.map(x => `<tr class="${x.enabled ? '' : 'off'}" data-ticker="${esc(x.id)}">
        <td><div class="row telop-actions">${x.approved ? `<span class="caption">${trUi('ticker.approved')}</span>` : `<fluent-button size="small" data-approve-ticker="${esc(x.id)}">${trUi('m524')}</fluent-button>`}<fluent-switch data-id="${esc(x.id)}" class="tk-en" ${x.enabled ? 'checked' : ''} aria-label="${trUi('m646')}"></fluent-switch></div></td>
        <td><input class="ticker-text" data-id="${esc(x.id)}" value="${esc(x.text)}" maxlength="60" aria-label="${trUi('ticker.textAria', [esc(x.id)])}"></td>
        <td class="caption">${safeUrl(x.source_url) ? `<a href="${esc(x.source_url)}" target="_blank" rel="noopener noreferrer">${esc(x.source_title || x.source_url)}</a>` : esc(x.source_url)}<br>${trUi('ticker.dates', [x.published ? esc(x.published) : '—', x.retrieved_at ? formatDate(x.retrieved_at) : '—'])}</td></tr>`).join('')}
      </tbody></table></section>`;
  };
  const itemsOf = (type) => [...plan.telops.filter(t => t.type === type), ...(plan.inserts ?? []).filter(i => groupOf(i) === type)];
  // chapter recap: the diagram's points, each with the transcript words it rests on and the Decision model's support score
  const recapLayoutName = { flow: trUi('recap.layout.flow'), list: trUi('recap.layout.list'), cause: trUi('recap.layout.cause'), compare: trUi('recap.layout.compare') };
  const recapVerifier = (i) => i.recap?.verifier ? trUi('recap.verifier', [i.recap.verifier]) : (i.recap ? trUi('recap.unverified') : '');
  const recapScore = (v) => v == null ? '-' : Number(v).toFixed(2);
  const recapDetails = (i) => !i.recap ? '' : `<details class="recap-details"><summary class="caption">${trUi('recap.detail', [esc(i.recap.title), recapLayoutName[i.recap.layout] ?? esc(i.recap.layout), i.recap.points.length, recapScore(i.recap.summary_support)])}</summary>
      <ol class="caption">${i.recap.points.map(p => `<li><b>${esc(p.text)}</b> <span class="${p.support != null && p.support < 0.6 ? 'warn' : ''}">(${trUi('recap.support', [recapScore(p.support)])})</span><br>${trUi('recap.evidence', [esc(p.evidence)])}</li>`).join('')}</ol></details>`;
  const insertRow = (i) => {
    const start = insertStart(i), end = start + Number(i.duration), name = isTsukkomiCard(i) ? trUi('m512') : insertName[i.kind] ?? i.kind;
    const file = (i.path ?? '').split(/[\\/]/).pop();
    const notes = i.kind === 'card'
      ? [isTsukkomiCard(i) ? trUi('m515') : '', i.path ? trUi('m516', [file]) : '', trUi('m517', [Number(i.duration).toFixed(1)]), i.text_source === 'ai' ? trUi('m518') : ''].filter(Boolean)
      : i.kind === 'recap' ? [trUi('m517', [Number(i.duration).toFixed(1)]), i.text_source === 'ai' ? trUi('m518') : '', recapVerifier(i)].filter(Boolean)
      : [file, trUi('m519', [Number(i.duration).toFixed(1)])];
    return `<tr class="insert ${i.enabled ? '' : 'off'}" data-insert="${esc(i.id)}">
      <td><div class="row telop-actions">${i.approved || !i.text ? '' : `<fluent-button size="small" data-approve-card="${esc(i.id)}">${trUi('m524')}</fluent-button>`}<fluent-switch class="ins-en" data-id="${esc(i.id)}" ${i.enabled ? 'checked' : ''} aria-label="${trUi('m525', [esc(name), esc(i.id)])}"></fluent-switch></div></td>
      <td><span class="tag ${esc(groupOf(i))}">${esc(name)}</span></td>
      <td>${i.enabled ? `<button class="timestamp-seek" type="button" data-time="${start.toFixed(3)}" aria-label="${trUi('m520', [start.toFixed(1), end.toFixed(1), esc(name)])}">${start.toFixed(1)}–${end.toFixed(1)}</button>` : `<span class="caption">${trUi('m521')}</span>`}</td>
      <td>${i.kind === 'card' ? `<input class="card-text" data-id="${esc(i.id)}" value="${esc(i.text)}" maxlength="20" aria-label="${trUi('m523', [esc(name), esc(i.id)])}" placeholder="${i.path ? trUi('m522') : ''}">` : ''}
        ${i.kind === 'speaker' ? `<p>${esc(i.text)}<br>${esc(i.speaker_title)}</p>` : ''}
        ${i.kind === 'recap' ? `<input class="card-text" data-id="${esc(i.id)}" value="${esc(i.text)}" maxlength="60" aria-label="${trUi('recap.summaryAria', [esc(i.id)])}">${recapDetails(i)}` : ''}
        <p class="caption insert-notes">${esc(notes.join(' · '))}</p></td>
      <td>${i.kind === 'card' ? [...(i.text ?? '')].length : i.kind === 'recap' ? width(i.text ?? '') : ''}</td><td></td></tr>`;
  };

  // ---- BGM: scene-by-scene music and the level automation (Planning.BgmPlanner) ----
  const trackOf = (id) => bgmList.find(b => b.id === id);
  const trackLabel = (id) => trackOf(id)?.name ?? id;
  const cueColors = ['#2f5fb3', '#8a5300', '#2b7a50', '#8a3f8a', '#a8322a', '#1f6f7a'];
  const cueSpans = () => {
    const cues = plan.audio.bgm_cues ?? [], total = totalDur();
    const starts = cues.map((c, i) => i === 0 ? 0 : finalT(c.t0));
    return cues.map((c, i) => ({ c, start: starts[i], end: i + 1 < cues.length ? starts[i + 1] : total }));
  };
  const lvlOpts = (values, cur, label) => [...new Set([...values, cur])].sort((a, b) => b - a).map(v => `<option value="${v}" ${Math.abs(v - cur) < 0.05 ? 'selected' : ''}>${label(v)}</option>`).join('');
  const usableBgm = () => bgmList.filter(b => b.analysis || b.source === 'library');
  const cueTrackOpts = (c) => `${c.auto ? '' : `<option value="auto">${trUi('m544')}</option>`}
                ${usableBgm().map(b => `<option value="${esc(b.id)}" ${c.track === b.id ? 'selected' : ''}>${esc(b.name)}${b.analysis ? `（${energyWord(b.analysis.energy)}）` : ''}</option>`).join('')}
                <option value="none" ${!c.track ? 'selected' : ''}>${trUi('m549')}</option>`;
  const cueTrimOpts = (c) => lvlOpts([6, 3, 0, -3, -6, -9, -12], c.trim_db, v => v === 0 ? '±0 dB' : `${v > 0 ? '+' : ''}${v} dB`);
  const cueTracks = () => [...new Set((plan.audio.bgm_cues ?? []).map(c => c.track).filter(Boolean))];
  const cueColor = (id) => cueColors[Math.max(0, cueTracks().indexOf(id)) % cueColors.length];
  const bgmPanel = () => {
    const a = plan.audio, cues = a.bgm_cues ?? [];
    const sfxSw = field(trUi('m526'), `<fluent-switch slot="input" id="sfxSw" ${a.sfx_enabled ? 'checked' : ''}></fluent-switch>`);
    if (!cues.length) return `<div class="row"><label class="caption">BGM <select class="native" id="bgmSel">
            <option value="none" ${!a.bgm ? 'selected' : ''}>${trUi('m041')}</option>${bgmList.map(b => `<option value="${esc(b.id)}" ${a.bgm === b.id ? 'selected' : ''}>${esc(b.name)}</option>`).join('')}</select></label>
            ${sfxSw}</div>
          <p class="caption">${trUi('m528', [a.sfx?.length ?? 0, a.bgm ? ` · BGM ${a.duck ? trUi('m527') : trUi('m330')}` : ''])}</p>`;
    const beat = a.bgm_mode === 'beat', on = !!a.bgm, spans = cueSpans();
    const color = cueColor;
    const single = cues.every(c => c.track === cues[0].track) && a.bgm_mode !== 'scene';
    const usable = usableBgm();
    const s15 = qa.map(localizeQa).find(q => q.check_id === 'S-15');
    const depths = (a.duck_spans ?? []).map(d => d.db);
    return `<div class="row"><label class="caption">BGM <select class="native" id="bgmSel" ${beat ? 'disabled' : ''}>
        <option value="none" ${!on ? 'selected' : ''}>${trUi('m041')}</option>
        <option value="scene" ${on && !single ? 'selected' : ''}>${trUi('m559')}</option>
        ${usable.map(b => `<option value="${esc(b.id)}" ${on && single && cues[0].track === b.id ? 'selected' : ''}>${trUi('m530', [esc(b.name)])}</option>`).join('')}</select></label>
        ${sfxSw}</div>
      ${beat ? `<p class="caption">${trUi('m531')}</p>` : ''}
      ${on ? `<p class="caption">${trUi('tl.bgmHint')}</p>
        <div class="row">
          <label class="caption">${trUi('m554')} <select class="native" id="bgmLd">${lvlOpts([10, 12, 14, 16, 18, 20, 24], a.bgm_speech_ld, v => trUi('m536', [v, v === 14 ? trUi('m534') : v === 10 ? trUi('m535') : '']))}</select></label>
          <label class="caption">${trUi('m555')} <select class="native" id="bgmGap">${lvlOpts([0, -4, -6, -8, -10, -12, -16, -20], a.bgm_gap_lu, v => v === 0 ? trUi('m537') : trUi('m538', [-v]))}</select></label>
        </div>
        <p class="caption">${trUi('m556', [depths.length, depths.length ? ` ${Math.min(...depths).toFixed(0)}〜${Math.max(...depths).toFixed(0)} dB` : ''])}</p>
        <p class="caption ${s15 ? (s15.status === 'pass' ? 'pass' : 'warnc') : ''}" id="bgmMeasured">${s15 ? trUi('m540', [s15.stage === 'final' ? trUi('stage.final') : trUi('m539'), esc(s15.measured)]) : trUi('m541')}</p>
        <div class="bgm-cues stack" role="list" aria-label="${trUi('m557')}">
          ${spans.map(({ c, start, end }) => `<div class="bgm-cue" role="listitem" data-cue="${esc(c.id)}">
            <div class="row"><span class="bgm-swatch" style="background:${c.track ? color(c.track) : 'transparent'}"></span>
              <button class="timestamp-seek" type="button" data-time="${start.toFixed(3)}" aria-label="${trUi('m545', [start.toFixed(1)])}">${tc(start)}–${tc(end)}</button>
              <b>${trUi('m546', [energyWord(c.scene_energy)])}</b><span class="caption">${c.auto ? trUi('m542') : trUi('m543')}</span></div>
            <p class="caption">${esc(getLanguage() === 'ja' ? c.scene : trUi('bgm.scene', [c.scene_energy?.toFixed(2) ?? '—']))}</p>
            <div class="row">
              <label class="caption">${trUi('m547')} <select class="native bgm-cue-track" data-id="${esc(c.id)}" aria-label="${trUi('m548', [tc(start)])}" ${beat ? 'disabled' : ''}>
                ${cueTrackOpts(c)}</select></label>
              <label class="caption">${trUi('m550')} <select class="native bgm-trim" data-id="${esc(c.id)}" aria-label="${trUi('m551', [tc(start)])}">${cueTrimOpts(c)}</select></label>
            </div>
            <p class="caption">${trUi('m552', [esc(getLanguage() === 'ja' ? c.reason : c.auto ? trUi('bgm.reasonAuto', [c.scene_energy?.toFixed(2) ?? '—', c.track_energy?.toFixed(2) ?? '—']) : trUi('bgm.reasonManual'))])}</p></div>`).join('')}
        </div>` : ''}
      <p class="caption">${trUi('m560', [a.sfx?.length ?? 0])}</p>`;
  };

  // ---- 自動チェック panel: findings on the rendered-file timeline, recommended fix, Copilot auto-repair ----
  const totalDur = () => plan.timeline.reduce((a, c) => a + (c.src_out - c.src_in) / (c.speed || 1), 0) + active().reduce((a, i) => a + i.duration, 0);
  const tc = (x) => `${Math.floor(x / 60)}:${(x % 60).toFixed(1).padStart(4, '0')}`;
  const statusName = { pass: trUi('m027'), fail: trUi('m028'), warn: trUi('m030'), not_run: trUi('m029') };
  const repairName = { rule: trUi('m561'), ai: trUi('m562'), manual: trUi('m563'), none: trUi('m564') };
  // findings 「Copilotで自動修復」 will fix (advice.fixable from the server; every item when not assessed)
  const fixableOf = (q) => !q.advice || q.advice.repair === 'manual' || q.advice.repair === 'none' ? 0 : q.advice.fixable ?? (q.items ?? []).length;
  // approval is a person's act: these ops are sent only from a button the reviewer presses after reading the listed text
  const approvalOps = (items) => [...new Map(items.map(it => {
    const find = (list) => (list ?? []).find(x => x.id === it.target && x.enabled && !x.approved);
    if (it.kind === 'telop' && find(plan.telops)) return [`t:${it.target}`, { op: 'approve', target: it.target }];
    if (it.kind === 'insert' && find(plan.inserts)) return [`i:${it.target}`, { op: 'approve_card', target: it.target }];
    if (it.kind === 'ticker' && find(plan.ticker?.items)) return [`k:${it.target}`, { op: 'approve_ticker', target: it.target }];
    return null;
  }).filter(Boolean)).values()];
  // after a repair, what it reported as left over is not offered as fixable again (only findings it stopped at the per-run bound are)
  const leftByRepair = (q) => new Map((lastRepair?.skipped ?? []).filter(s => s.check_id === q.check_id && !s.retry).map(s => [s.target, serverText(s.reason)]));
  const shownFixable = (q) => { const left = leftByRepair(q); return fixableOf(q) && q.advice?.fixable != null && left.size ? (q.items ?? []).filter(it => it.repair && !left.has(it.target)).length : fixableOf(q); };
  const targetText = (it) => {
    if (it.kind === 'telop') { const t = plan.telops.find(x => x.id === it.target); return t ? `${typeLabel[t.type] ?? t.type}「${t.text}」` : it.target; }
    if (it.kind === 'insert') { const i = (plan.inserts ?? []).find(x => x.id === it.target); return i ? `${isTsukkomiCard(i) ? trUi('m512') : insertName[i.kind] ?? i.kind}${i.text ? `「${i.text}」` : ''}` : it.target; }
    if (it.kind === 'clip') return trUi('m565', [it.target]);
    if (it.kind === 'asset') return assetName(it.target);
    return it.target;
  };
  const seekBtn = (it, check) => Number.isFinite(it.start)
    ? `<button class="qa-seek" type="button" data-time="${it.start.toFixed(3)}" data-target="${esc(it.target)}" data-kind="${esc(it.kind)}" aria-label="${trUi('m566', [esc(check), tc(it.start)])}">${tc(it.start)}</button>`
    : '<span class="qa-seek none" aria-hidden="true">—</span>';
  const properNounCandidates = (q, it) => {
    if (q.check_id !== 'H-07' || it.kind !== 'telop') return [];
    const text = plan.telops.find(t => t.id === it.target)?.text?.normalize('NFKC') ?? '';
    const rawDetail = qa.find(check => check.check_id === q.check_id)?.items?.find(item => item.target === it.target)?.detail ?? '';
    return [...new Set([...String(rawDetail).matchAll(/「([^」]+)」/g)].map(match => match[1]).filter(term =>
      term.length >= 2 && /^(?:[\u30A1-\u30F4\u30FC]+|[A-Za-z][A-Za-z0-9\-']+)$/u.test(term.normalize('NFKC')) &&
      text.includes(term.normalize('NFKC'))))];
  };
  const TAG = '<svg slot="start" class="ico" viewBox="0 0 16 16" width="16" height="16" aria-hidden="true" fill="currentColor"><path d="M1 2.5A1.5 1.5 0 0 1 2.5 1H8l7 7-7 7-7-7V2.5ZM4.5 3a1.5 1.5 0 1 0 0 3 1.5 1.5 0 0 0 0-3Z"/></svg>';
  const SPARKLE = '<svg slot="start" class="ico" viewBox="0 0 20 20" width="20" height="20" aria-hidden="true" fill="currentColor"><path d="M9 2.2l1.7 4.4c.2.6.7 1.1 1.3 1.3L16.4 9.6l-4.4 1.7c-.6.2-1.1.7-1.3 1.3L9 17l-1.7-4.4c-.2-.6-.7-1.1-1.3-1.3L1.6 9.6 6 7.9c.6-.2 1.1-.7 1.3-1.3z"/><path d="M15.5 1.5l.6 1.6c.1.2.2.3.4.4l1.6.6-1.6.6c-.2.1-.3.2-.4.4l-.6 1.6-.6-1.6c-.1-.2-.2-.3-.4-.4l-1.6-.6 1.6-.6c.2-.1.3-.2.4-.4z"/></svg>';
  const BULB = '<svg class="ico" viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" fill="currentColor"><path d="M8 1a5 5 0 0 0-3 9v1.5c0 .3.2.5.5.5h5c.3 0 .5-.2.5-.5V10a5 5 0 0 0-3-9zm2 8.4V11H6V9.4l-.2-.2A4 4 0 1 1 10.2 9.2zM6 13h4v1a1 1 0 0 1-1 1H7a1 1 0 0 1-1-1z"/></svg>';
  const resultBlock = (r) => {
    // the reasons, most frequent first, so a click that fixes little still says why
    const reasons = [...r.skipped.reduce((m, s) => { const reason = serverText(s.reason); return m.set(reason, (m.get(reason) ?? 0) + 1); }, new Map())].sort((a, b) => b[1] - a[1]);
    return `<div class="qa-result" role="status" tabindex="-1">
      <div class="row" style="justify-content:space-between"><b>${r.scope ? `${esc(r.scope)}: ` : ''}${r.fixed_count ? trUi('m567', [r.fixed_count]) : trUi('m568')}${r.skipped.length ? trUi('m569', [r.skipped.length]) : ''}</b>
        ${r.repair_id ? `<fluent-button size="small" id="qaUndo">${trUi('m570')}</fluent-button>` : ''}</div>
      ${r.changes.length ? `<ul class="qa-changes">${r.changes.map(c => `<li>${seekBtn(c, c.check_id)}<span><b>${esc(c.check_id)}</b> <span class="repair-tag ${esc(c.method)}">${c.method === 'ai' ? 'AI' : trUi('m571')}</span>${c.needs_approval ? ` <span class="repair-tag manual">${trUi('m572')}</span>` : ''}
        <span class="qa-diff"><del>${esc(c.method === 'rule' && c.check_id === 'H-11' ? serverText(c.before) : c.before ?? '')}</del> → <ins>${esc(c.method === 'rule' && c.check_id === 'H-11' ? serverText(c.after) : c.after ?? '')}</ins></span></span></li>`).join('')}</ul>` : ''}
      ${r.changes.some(c => c.needs_approval) ? `<p class="caption">${trUi('m573')}</p>` : ''}
      ${(() => { const ops = approvalOps(r.changes.filter(c => c.needs_approval)); return ops.length ? `<div class="row"><fluent-button size="small" id="qaApproveRepair" ${approvingQa ? 'disabled' : ''}>${trUi('qaFix.approveAi', [ops.length])}</fluent-button></div><p class="caption">${trUi('qaFix.approveAiHelp')}</p>` : ''; })()}
      ${reasons.length ? `<p class="caption"><b>${trUi('m575')}</b></p><ul class="qa-reasons">${reasons.slice(0, 4).map(([why, n]) => `<li><b>${trUi('m574', [n])}</b> ${esc(why)}</li>`).join('')}</ul>
        <details><summary class="caption">${trUi('m576', [r.skipped.length])}</summary><ul class="qa-changes">${r.skipped.map(s => `<li>${seekBtn(s, s.check_id)}<span><b>${esc(s.check_id)}</b> ${esc(s.target)} <span class="caption">${esc(serverText(s.reason))}</span></span></li>`).join('')}</ul></details>` : ''}
      <p class="caption">${trUi('m577')}</p></div>`;
  };
  const qaPanel = (open) => {
    const displayQa = qa.map(localizeQa);
    const reviewed = qa.filter(q => q.status !== 'not_run' && q.review_hash);
    const pending = reviewed.filter(q => !q.review_approval);
    const pendingContent = plan.telops.some(t => !t.approved) || (plan.inserts ?? []).some(i => (i.kind === 'card' || i.kind === 'recap') && !i.approved)
      || (plan.ticker?.items ?? []).some(i => !i.approved) || approval?.stale;
    const approvalControl = (q) => q.status === 'not_run' || !q.review_hash ? '' : `<div class="row qa-approval">
      <span class="caption">${q.review_approval ? trUi('m578', [esc(formatDate(q.review_approval.at))]) : trUi('m473')}</span>
      <fluent-button size="small" data-qa-approve="${esc(q.check_id)}" aria-label="${esc(q.check_id)} ${q.review_approval ? trUi('m484') : trUi('m524')}" ${approvingQa || repairing ? 'disabled' : ''}>${q.review_approval ? trUi('m484') : trUi('m524')}</fluent-button></div>`;
    const issues = displayQa.filter(q => q.status === 'fail' || q.status === 'warn').sort((a, b) => (a.status === 'fail' ? 0 : 1) - (b.status === 'fail' ? 0 : 1));
    const passed = displayQa.filter(q => q.status === 'pass' || q.status === 'not_run');
    const fails = issues.filter(q => q.status === 'fail').length, warns = issues.length - fails;
    const repairable = issues.filter(q => shownFixable(q) > 0), fixTotal = repairable.reduce((s, q) => s + shownFixable(q), 0);
    const issueCard = (q) => {
      const all = q.items ?? [], n = shownFixable(q), left = leftByRepair(q);
      // when the server assessed each item, fixable ones come first and the rest are grouped with their reason
      const assessed = q.advice?.fixable != null;
      const items = assessed ? all.filter(it => it.repair && !left.has(it.target)) : all, stays = assessed ? all.filter(it => !it.repair || left.has(it.target)) : [];
      const tag = assessed && n === 0 && left.size && q.advice.repair !== 'manual' ? 'none' : q.advice?.repair;
      const listed = q.check_id === 'H-08' ? approvalOps(all) : [];
      const row = (it) => { const note = left.has(it.target) ? trUi('qaFix.notFixed', [left.get(it.target)]) : it.note; const nouns = properNounCandidates(q, it); return `<li class="qa-item" data-start="${it.start ?? ''}" data-end="${it.end ?? it.start ?? ''}">${seekBtn(it, q.check_id)}<span><span class="qa-target">${esc(targetText(it))}</span> <span class="caption">${esc(it.detail)}</span>${note ? `<span class="caption qa-note">${esc(note)}</span>` : ''}${nouns.map(term => `<fluent-button size="small" appearance="subtle" data-register-proper-noun="${esc(term)}" data-register-target="${esc(it.target)}" ${registeringProperNoun ? 'disabled' : ''}>${TAG}${trUi('qa.properNoun.register', [esc(term)])}</fluent-button>`).join('')}</span></li>`; };
      return `<li class="qa-issue ${q.status}" data-check="${esc(q.check_id)}">
        <div class="qa-issue-head"><span class="qa-status ${q.status}">${statusName[q.status]}</span><b>${esc(q.check_id)}</b><span>${esc(q.message)}</span></div>
        <p class="caption qa-measure">${trUi('m586', [esc(q.measured), esc(q.threshold), q.stage ? trUi('m031', [esc(q.stage)]) : ''])}</p>
        ${approvalControl(q)}
        ${q.advice ? `<div class="qa-advice">${BULB}<div><b>${trUi('m583')}</b> <span class="repair-tag ${esc(tag)}">${repairName[tag] ?? ''}</span><p>${esc(q.advice.recommendation)}</p>
          ${n > 0 ? `<fluent-button size="small" appearance="subtle" data-repair-one="${esc(q.check_id)}" ${repairing ? 'disabled' : ''}>${SPARKLE}${repairing === q.check_id ? trUi('m579') : assessed && all.length > 1 ? trUi('m580', [n]) : trUi('m581')}</fluent-button>
            ${repairing === q.check_id ? `<fluent-progress-bar aria-label="${trUi('m582')}"></fluent-progress-bar>` : ''}` : ''}
          ${listed.length ? `<fluent-button size="small" data-approve-listed="${esc(q.check_id)}" ${repairing || approvingQa ? 'disabled' : ''}>${trUi('qaFix.approveListed', [listed.length])}</fluent-button>` : ''}
          ${q.advice.remaining && !left.size ? `<p class="caption">${esc(q.advice.remaining)}</p>` : ''}</div></div>` : ''}
        ${lastRepair && lastRepair.scope === q.check_id ? resultBlock(lastRepair) : ''}
        ${items.length ? `<ul class="qa-items">${items.slice(0, 12).map(row).join('')}</ul>${items.length > 12 ? `<details><summary class="caption">${trUi('m097', [items.length - 12])}</summary><ul class="qa-items">${items.slice(12).map(row).join('')}</ul></details>` : ''}` : ''}
        ${stays.length ? `<details class="qa-stays"><summary class="caption">${trUi('m585', [stays.length, /^S-0[128]$/.test(q.check_id) ? trUi('m584') : ''])}</summary><ul class="qa-items">${stays.map(row).join('')}</ul></details>` : ''}
      </li>`;
    };
    const r = lastRepair;
    const result = !r || issues.some(q => q.check_id === r.scope) ? '' : resultBlock(r);
    return `<details class="card review-panel qa-panel" ${open}>
      <summary><h2>${trUi('m596')}</h2></summary>
      <div class="row"><span class="qa-count fail">${trUi('m033', [fails])}</span><span class="qa-count warnc">${trUi('m036', [warns])}</span><span class="qa-count pass">${trUi('m597', [passed.filter(q => q.status === 'pass').length])}</span></div>
      <div class="qa-review">
        <div class="row"><fluent-button id="qaApproveAll" ${reviewed.length && (pending.length || pendingContent) && !approvingQa && !repairing ? '' : 'disabled'}>${trUi('m598', [pending.length ? trUi('m587', [pending.length]) : ''])}</fluent-button>
          <span class="caption" id="qaApprovalCount">${trUi('m599', [reviewed.length - pending.length, reviewed.length])}</span></div>
        <p class="caption">${trUi('m600')}</p>
        <div id="qaApprovalMsg" role="status"></div>
      </div>
      <p class="caption">${trUi('tl.qaHint')}</p>
      ${issues.length ? `<div class="qa-repair">
        <fluent-button appearance="primary" id="qaRepair" ${repairable.length && !repairing ? '' : 'disabled'} aria-describedby="qaRepairNote">${SPARKLE}${repairing === 'all' ? trUi('m579') : trUi('m588')}</fluent-button>
        ${repairing === 'all' ? `<fluent-progress-bar aria-label="${trUi('m589')}"></fluent-progress-bar>` : ''}
        <p class="caption" id="qaRepairNote">${repairable.length ? trUi('m590', [repairable.length, fixTotal]) : trUi('m591')}${llmDest ? trUi('m592', [esc(llmDest)]) : trUi('m593')}</p></div>` : `<p class="pass">${trUi('m594')}</p>`}
      <div id="qaRepairMsg">${properNounRegistrationError ? errorBar(properNounRegistrationError) : registeredProperNoun ? info(trUi('qa.properNoun.saved', [esc(registeredProperNoun)]), 'success') : result}</div>
      ${issues.length ? `<ul class="qa-issues">${issues.map(issueCard).join('')}</ul>` : ''}
      ${passed.length ? `<details class="qa-passed"><summary class="caption">${trUi('m595', [passed.length])}</summary>${passed.map(q => `<div data-check="${esc(q.check_id)}">${qaList([q])}${approvalControl(q)}</div>`).join('')}</details>` : ''}
    </details>`;
  };
  const focusTarget = (target, kind, scroll = true) => {
    $$('tr.qa-hit').forEach(tr => tr.classList.remove('qa-hit'));
    const row = kind === 'telop' ? $(`tr[data-telop="${CSS.escape(target)}"]`) : kind === 'insert' ? $(`tr[data-insert="${CSS.escape(target)}"]`) : null;
    if (!row) return;
    row.classList.add('qa-hit');
    if (scroll) {
      row.closest('.telop-panel').open = true;
      row.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
    }
  };
  // the timeline block of a finding / table row (telop, insert or clip)
  const keyOf = (kind, target) => ({
    telop: () => plan.telops.some(t => t.id === target),
    insert: () => (plan.inserts ?? []).some(i => i.id === target),
    clip: () => plan.timeline.some(c => c.clip_id === target),
  })[kind]?.() ? `${kind}:${target}` : null;
  const selectKey = (key, fromTimeline = false) => {
    if (!key) return;
    tlState.selected = key;
    if (!fromTimeline) tl?.select(key);
    const box = $('#inspector');
    if (box) { box.innerHTML = inspectorHtml(); wireInspector(); }
  };
  const runRepair = async (checkIds) => {
    if (optimizing || repairing || approvingQa) return;
    repairing = checkIds ? checkIds[0] : 'all'; draw();
    try {
      const r = await api(`/api/editplans/${epId}/qa/repair`, { method: 'POST', body: { check_ids: checkIds } });
      const v = r.result; plan = v.plan; qa = v.qa; planHash = v.plan_hash; approval = v.approval; finalStale = v.final_render_stale; stale = stale || v.preview_stale;
      lastRepair = { ...r.repair, scope: checkIds ? checkIds[0] : null };
    } catch (e) { lastRepair = null; repairing = false; draw(); $('#qaRepairMsg').innerHTML = errorBar(e); return; }
    repairing = false; draw();
    const res = $('.qa-panel[open] .qa-result');
    if (res) { res.scrollIntoView({ block: 'nearest' }); res.focus({ preventScroll: true }); }
  };
  const wireQaPanel = () => {
    const approveChecks = (checks, approved, approveAll = false) => writeReview(async () => {
      if (approvingQa || repairing || optimizing || !checks.length) return false;
      approvingQa = true;
      $$('[data-qa-approve], #qaApproveAll, #qaRepair, [data-repair-one], #qaUndo').forEach(b => b.setAttribute('disabled', ''));
      try {
        const v = await api(`/api/editplans/${epId}/qa/approval`, { method: 'PUT', body: {
          plan_hash: planHash, checks: checks.map(q => ({ check_id: q.check_id, result_hash: q.review_hash })), approved, approve_all: approveAll,
        } });
        if (gone()) return false;
        plan = v.plan; qa = v.qa; planHash = v.plan_hash; approval = v.approval; finalStale = v.final_render_stale;
        stale = stale || v.preview_stale;
        if (v.preview_stale) lastRepair = null;
        approvingQa = false; draw();
        const count = approveAll ? qa.filter(q => q.status !== 'not_run' && q.review_hash && q.review_approval).length : checks.length;
        $('#qaApprovalMsg').textContent = trUi('m604', [count, approved ? trUi('m602') : trUi('m603')]);
      } catch (e) { if (gone()) return false; approvingQa = false; draw(); $('#qaApprovalMsg').innerHTML = errorBar(e); return false; }
    });
    $('#qaApproveAll')?.addEventListener('click', () => approveChecks(qa.filter(q => q.status !== 'not_run' && q.review_hash), true, true));
    $$('[data-qa-approve]').forEach(b => b.addEventListener('click', () => {
      const q = qa.find(q => q.check_id === b.dataset.qaApprove);
      approveChecks([q], !q.review_approval);
    }));
    const video = $('#pv video');
    const seek = (el) => {
      const time = Number(el.dataset.time);
      if (video && Number.isFinite(time)) video.currentTime = Number.isFinite(video.duration) ? Math.min(time + 0.05, video.duration) : time + 0.05;
      focusTarget(el.dataset.target, el.dataset.kind);
      selectKey(keyOf(el.dataset.kind, el.dataset.target));
    };
    $$('.qa-panel .qa-seek[data-time]').forEach(b => b.addEventListener('click', () => seek(b)));
    $('#qaRepair')?.addEventListener('click', () => runRepair(null));
    $$('[data-repair-one]').forEach(b => b.addEventListener('click', () => runRepair([b.dataset.repairOne])));
    $$('[data-register-proper-noun]').forEach(button => button.addEventListener('click', async () => {
      if (registeringProperNoun || repairing || approvingQa || optimizing) return;
      const term = button.dataset.registerProperNoun, target = button.dataset.registerTarget;
      registeringProperNoun = term;
      registeredProperNoun = null;
      properNounRegistrationError = null;
      draw();
      try {
        const v = await api(`/api/editplans/${encodeURIComponent(epId)}/proper-nouns`, { method: 'POST', body: { target, display_text: term } });
        if (gone()) return;
        plan = v.plan; qa = v.qa; planHash = v.plan_hash; approval = v.approval; finalStale = v.final_render_stale; stale = stale || v.preview_stale;
        registeredProperNoun = term;
      } catch (e) {
        if (gone()) return;
        properNounRegistrationError = e;
      } finally {
        registeringProperNoun = null;
        if (!gone()) draw();
      }
    }));
    $('#qaUndo')?.addEventListener('click', async () => {
      try {
        const v = await api(`/api/editplans/${epId}/qa/repair/${encodeURIComponent(lastRepair.repair_id)}/undo`, { method: 'POST' });
        plan = v.plan; qa = v.qa; planHash = v.plan_hash; approval = v.approval; finalStale = v.final_render_stale; stale = stale || v.preview_stale; lastRepair = null; draw();
      } catch (e) { $('#qaRepairMsg').innerHTML = errorBar(e); }
    });
    if (!video) return;
    const spans = new Map(plan.telops.filter(x => x.enabled).map(x => [x.id, [finalT(x.start), finalT(x.end, true)]]));
    const rows = $$('tr[data-telop]'), items = $$('.qa-panel .qa-item');
    const sync = () => {
      const t = video.currentTime;
      // findings on screen now, and the telop row they point at
      items.forEach(li => { const s = Number(li.dataset.start), e = Number(li.dataset.end); li.classList.toggle('now', li.dataset.start !== '' && t >= s - 0.05 && t <= Math.max(e, s + 0.5)); });
      rows.forEach(tr => { const s = spans.get(tr.dataset.telop); tr.classList.toggle('playing', !!s && t >= s[0] && t < s[1]); });
    };
    video.addEventListener('timeupdate', sync);
    video.addEventListener('seeked', sync);
    sync();
  };

  // ---- AI analysis results beyond the telop list (scene changes, chapters, names, sound effects, demo steps), each with its own 「Copilotで最適化」 ----
  const optName = { telops: trUi('opt.s.telops'), scenes: trUi('opt.s.scenes'), chapters: trUi('opt.s.chapters'), names: trUi('opt.s.names'), sfx: trUi('opt.s.sfx'), demo: trUi('opt.s.demo') };
  const reframeName = { blur_bg: trUi('opt.rf.blur_bg'), fit: trUi('opt.rf.fit'), face: trUi('opt.rf.face'), screen: trUi('opt.rf.screen') };
  const optBtn = (section, primary) => `<fluent-button size="small" appearance="${primary ? 'primary' : 'subtle'}" data-optimize="${section}" ${optimizing || repairing || approvingQa ? 'disabled' : ''}>${SPARKLE}${optimizing === section ? trUi('opt.running') : section === 'all' ? trUi('opt.all') : trUi('opt.button')}</fluent-button>`;
  const optSection = (id, title, help, body, section) => `<section class="stack opt-section" aria-labelledby="opt-${id}">
      <div class="row" style="justify-content:space-between"><h3 id="opt-${id}">${title}</h3>${section ? optBtn(section) : ''}</div>
      <p class="caption">${help}</p>${body}${optimizing === section ? `<fluent-progress-bar aria-label="${trUi('opt.running')}"></fluent-progress-bar>` : ''}</section>`;
  const seekAt = (final) => `<button class="timestamp-seek" type="button" data-time="${final.toFixed(3)}" aria-label="${trUi('m566', ['', tc(final)])}">${tc(final)}</button>`;
  const scenesSection = () => {
    let at = 0;
    const rows = plan.timeline.map((c, i) => {
      const start = at; at += (c.src_out - c.src_in) / (c.speed || 1);
      const cur = Number(c.transition_sec ?? 0);
      const opts = [...new Set([0, 0.2, 0.3, 0.4, 0.5, 0.6, 0.8, 1, cur])].sort((a, b) => a - b)
        .map(v => `<option value="${v}" ${Math.abs(v - cur) < 0.01 ? 'selected' : ''}>${v === 0 ? trUi('opt.cut') : trUi('opt.sec', [v])}</option>`).join('');
      return `<tr><td>${seekAt(finalT(start))}</td><td>${esc(assetName(c.asset_id))}</td><td>${esc(c.role === 'body' ? trUi('opt.role.body') : roleName[c.role] ?? c.role)}</td>
        <td>${((c.src_out - c.src_in) / (c.speed || 1)).toFixed(1)}${c.speed && c.speed !== 1 ? ` ×${c.speed}` : ''}</td><td>${esc(reframeName[c.reframe?.mode] ?? c.reframe?.mode ?? '')}${c.pip ? ` + ${trUi('opt.pip')}` : ''}</td>
        <td>${i === 0 ? '—' : `<select class="native clip-tr" data-id="${esc(c.clip_id)}" aria-label="${trUi('opt.trAria', [esc(c.clip_id)])}">${opts}</select>`}</td></tr>`;
    }).join('');
    return optSection('scenes', trUi('opt.s.scenes'), trUi('opt.scenes.help'),
      `<div class="scroll"><table class="list"><thead><tr><th>${trUi('m655')}</th><th>${trUi('opt.col.source')}</th><th>${trUi('m304')}</th><th>${trUi('opt.col.len')}</th><th>${trUi('opt.col.frame')}</th><th>${trUi('opt.col.transition')}</th></tr></thead><tbody>${rows}</tbody></table></div>`, 'scenes');
  };
  const chaptersSection = () => {
    const group = (kind, label, list, onBody) => !list?.length ? '' : `<h4>${label}</h4>${list.map((c, i) => `<div class="row">${seekAt(onBody ? finalT(c.start) : c.start)}
      <input class="chapter-title" data-target="${kind}:${i}" value="${esc(c.title)}" maxlength="72" aria-label="${trUi('opt.chAria', [label, i + 1])}"></div>`).join('')}`;
    const body = group('agenda', trUi('opt.ch.agenda'), plan.today_agenda, true);
    return body ? optSection('chapters', trUi('opt.s.chapters'), trUi('opt.chapters.help'), body, 'chapters') : '';
  };
  const namesSection = () => optSection('names', trUi('opt.s.names'), trUi('opt.names.help'),
    `${plan.program_name != null ? `<label class="caption">${trUi('opt.program')} <input class="native" id="programName" value="${esc(plan.program_name)}" maxlength="30"></label>` : ''}
     <label class="caption">${trUi('opt.nouns')}<textarea class="native" id="properNouns" rows="4" aria-label="${trUi('opt.nouns')}">${esc((plan.proper_nouns ?? []).join('\n'))}</textarea></label>`, 'names');
  const sfxSection = () => {
    const list = plan.audio.sfx ?? [];
    if (!list.length) return '';
    const rows = list.map((e, i) => `<tr><td>${seekAt(finalT(e.t))}</td><td>${esc(e.kind)}</td>
      <td><input type="number" class="native sfx-gain" data-id="${i}" value="${Number(e.gain_db ?? 0)}" min="-30" max="6" step="0.5" aria-label="${trUi('opt.sfxAria', [i + 1])}"> dB</td>
      <td><fluent-button size="small" appearance="subtle" data-sfx-del="${i}">${trUi('opt.delete')}</fluent-button></td></tr>`).join('');
    return optSection('sfx', trUi('opt.s.sfx'), trUi('opt.sfx.help', [list.length]),
      `<details ${list.length <= 12 ? 'open' : ''}><summary class="caption">${trUi('opt.sfx.count', [list.length])}</summary><div class="scroll"><table class="list"><thead><tr><th>${trUi('m655')}</th><th>${trUi('m304')}</th><th>${trUi('opt.col.gain')}</th><th></th></tr></thead><tbody>${rows}</tbody></table></div></details>`, 'sfx');
  };
  const demoSection = () => {
    const d = plan.demo;
    if (!d) return '';
    return optSection('demo', trUi('opt.s.demo'), trUi('opt.demo.help', [d.fast?.length ?? 0, d.frames?.length ?? 0]),
      `<label class="caption">${trUi('opt.demo.title')} <input class="native demo-title" value="${esc(d.title)}" maxlength="30"></label>
       ${(d.steps ?? []).map(s => `<div class="row">${seekAt(finalT(s.start))}<span class="caption">STEP ${s.number}</span><input class="demo-step" data-id="${s.number}" value="${esc(s.title)}" maxlength="30" aria-label="${trUi('opt.demo.stepAria', [s.number])}"></div>`).join('')}`, 'demo');
  };
  const optResult = () => {
    const r = lastOpt;
    if (!r) return '';
    const reasons = [...r.skipped.reduce((m, s) => { const reason = serverText(s.reason); return m.set(reason, (m.get(reason) ?? 0) + 1); }, new Map())].sort((a, b) => b[1] - a[1]);
    return `<div class="qa-result" role="status" tabindex="-1">
      <div class="row" style="justify-content:space-between"><b>${esc(optName[r.section] ?? trUi('opt.all.name'))}: ${r.fixed_count ? trUi('opt.done', [r.fixed_count]) : trUi('opt.none')}${r.skipped.length ? trUi('opt.skipped', [r.skipped.length]) : ''}</b>
        ${r.repair_id ? `<fluent-button size="small" id="optUndo">${trUi('m570')}</fluent-button>` : ''}</div>
      ${r.changes.length ? `<ul class="qa-changes">${r.changes.map(c => `<li><span><b>${esc(optName[c.check_id] ?? c.check_id)}</b> <span class="caption">${esc(c.target)}</span> <span class="repair-tag ai">AI</span>${c.needs_approval ? ` <span class="repair-tag manual">${trUi('m572')}</span>` : ''}
        <span class="qa-diff"><del>${esc(c.before ?? '')}</del> → <ins>${esc(c.after ?? '')}</ins></span></span></li>`).join('')}</ul>` : ''}
      ${reasons.length ? `<details><summary class="caption">${trUi('m576', [r.skipped.length])}</summary><ul class="qa-reasons">${reasons.map(([why, n]) => `<li><b>${trUi('m574', [n])}</b> ${esc(why)}</li>`).join('')}</ul></details>` : ''}
      <p class="caption">${trUi('opt.after')}</p></div>`;
  };
  const analysisPanel = () => `<section class="stack opt-panel" aria-labelledby="opt-title">
      <div class="row" style="justify-content:space-between"><h2 id="opt-title">${trUi('opt.title')}</h2>${optBtn('all', true)}</div>
      <p class="caption">${trUi('opt.help')}${llmDest ? trUi('m592', [esc(llmDest)]) : trUi('m593')}</p>
      <div id="optMsg">${optResult()}</div>
      ${scenesSection()}${chaptersSection()}${namesSection()}${sfxSection()}${demoSection()}</section>`;
  const runOptimize = async (section) => {
    if (optimizing || repairing || approvingQa) return;
    optimizing = section; draw();
    try {
      const r = await api(`/api/editplans/${epId}/optimize`, { method: 'POST', body: { section } });
      const v = r.result; plan = v.plan; qa = v.qa; planHash = v.plan_hash; approval = v.approval; finalStale = v.final_render_stale; stale = stale || v.preview_stale;
      lastOpt = { ...r.repair, section }; lastRepair = null;
    } catch (e) { lastOpt = null; optimizing = null; draw(); $('#optMsg').innerHTML = errorBar(e); return; }
    optimizing = null; draw();
    const res = $('.telop-panel[open] #optMsg .qa-result');
    if (res) { res.scrollIntoView({ block: 'nearest' }); res.focus({ preventScroll: true }); }
  };

  // ---- 区間を削除 and AI edit suggestions: body-timeline seconds in the UI, master time in the plan (plan.cuts) ----
  const clipLen = (c) => (c.src_out - c.src_in) / (c.speed || 1);
  const bodyLen = () => plan.timeline.reduce((a, c) => a + clipLen(c), 0);
  const masterOf = (b) => {
    let off = 0;
    for (const c of plan.timeline) { const len = clipLen(c); if (b >= off - 1e-6 && b <= off + len + 1e-6) return (c.audio_in ?? c.src_in) + Math.min(len, Math.max(0, b - off)) * (c.speed || 1); off += len; }
    return -1;
  };
  const bodyOf = (m) => {
    let off = 0;
    for (const c of plan.timeline) { const m0 = c.audio_in ?? c.src_in; if (m >= m0 - 1e-6 && m <= m0 + (c.src_out - c.src_in) + 1e-6) return off + (m - m0) / (c.speed || 1); off += clipLen(c); }
    return -1;
  };
  const canCut = () => !!plan.body_range && !plan.series;
  const nowBody = () => { const v = $('#pv video'); return v ? Math.min(bodyLen(), Math.max(0, insertMap(plan.inserts).toBody(v.currentTime))) : null; };
  // where a suggestion lands on the current plan (null = no longer applicable: its range or its telop was changed since)
  const suggestionNow = (s) => {
    if (s.kind === 'cut') { const b0 = bodyOf(s.m0), b1 = bodyOf(s.m1); return b0 >= 0 && b1 - b0 >= 0.1 ? { b0, b1 } : null; }
    if (s.kind === 'switch') { const b = bodyOf(s.m); return b >= 0 && !nearCard(b) ? { b } : null; }
    const t = plan.telops.find(x => x.id === s.target && x.text === s.before) ?? plan.telops.find(x => x.text === s.before);
    return t ? { telop: t } : null;
  };
  const suggestionItem = (s, i) => {
    const at = s.applied ? null : suggestionNow(s);
    const state = s.applied ? `<span class="repair-tag rule">${trUi('suggest.applied')}</span>`
      : at ? `<fluent-button size="small" appearance="primary" data-suggest-apply="${i}" ${s.kind === 'cut' && !canCut() ? 'disabled' : ''}>${trUi('suggest.apply')}</fluent-button>`
        : `<span class="caption">${trUi('suggest.stale')}</span>`;
    const what = s.kind === 'cut'
      ? `<b>${trUi('suggest.kind.cut')}</b> ${at ? seekAt(finalT(at.b0)) : ''} <span class="caption">${trUi('cut.item', [tc(s.m0), tc(s.m1), (s.m1 - s.m0).toFixed(1)])}</span>${s.excerpt ? `<span class="qa-diff"><del>${esc(s.excerpt)}</del></span>` : ''}`
      : s.kind === 'switch'
        ? `<b>${trUi('suggest.kind.switch')}</b> ${at ? seekAt(finalT(at.b)) : ''}${s.excerpt ? `<span class="qa-diff"><ins>${esc(s.excerpt)}</ins></span>` : ''}`
        : `<b>${trUi('suggest.kind.text')}</b> <span class="caption">${esc(s.target)}</span><span class="qa-diff"><del>${esc(s.before ?? '')}</del> → <ins>${esc(s.text ?? '')}</ins></span>`;
    return `<li class="suggest-item"><span>${what}<span class="caption suggest-reason">${trUi('suggest.reason', [esc(s.reason)])}</span></span>${state}</li>`;
  };
  const suggestResult = () => {
    if (!suggest) return '';
    const reasons = suggest.skipped ?? [];
    return `<div class="qa-result" tabindex="-1">
      <b>${suggest.items.length ? trUi('suggest.count', [suggest.items.length, esc(suggest.llm ?? '')]) : trUi('suggest.none')}</b>
      ${suggest.truncated ? `<p class="caption">${trUi('suggest.truncated')}</p>` : ''}
      ${suggest.items.length ? `<ul class="qa-changes">${suggest.items.map(suggestionItem).join('')}</ul>` : ''}
      ${reasons.length ? `<details><summary class="caption">${trUi('suggest.skipped', [reasons.length])}</summary><ul class="qa-reasons">${reasons.map(r => `<li><b>${esc(r.detail)}</b> ${esc(serverText(r.reason))}</li>`).join('')}</ul></details>` : ''}
    </div>`;
  };
  // ---- 切り替え (FR-REV-20): scene cards on the body timeline; review switches (plan.switches) keep master time so they survive rebuilds ----
  const nearCard = (b) => (plan.inserts ?? []).some(i => i.enabled && (i.kind === 'card' || i.kind === 'recap') && Math.abs(i.at - b) < 1.5);
  const switchTag = { auto: trUi('switch.src.auto'), user: trUi('switch.src.user'), cue: trUi('switch.src.cue'), ai: trUi('switch.src.ai') };
  const switchCandList = () => {
    const c = switchCands?.hash === planHash ? switchCands : null;
    if (!c) return `<p class="caption">${trUi('switch.loading')}</p>`;
    if (c.error) return errorBar(c.error);
    if (!c.has_transcript) return `<p class="caption">${trUi('switch.noTranscript')}</p>`;
    if (!c.candidates.length) return `<p class="caption">${trUi('switch.noCands')}</p>`;
    return `<ul class="notes switch-cands">${c.candidates.map((x, k) => `<li>${seekAt(finalT(x.at))} <span class="repair-tag manual">${esc(x.cue)}</span> ${esc(x.sentence)}
      <span class="caption">${trUi('suggest.reason', [esc(trUi('switch.cueReason', [x.cue]))])}</span>
      <fluent-button size="small" appearance="subtle" data-switch-cand="${k}">${trUi('switch.add')}</fluent-button></li>`).join('')}</ul>`;
  };
  const switchPanel = () => {
    const own = new Map((plan.switches ?? []).map(s => [s.id, s]));
    const cards = (plan.inserts ?? []).filter(i => i.kind === 'card' && !isTsukkomiCard(i)).sort((a, b) => a.at - b.at);
    const rows = cards.map(i => {
      const s = own.get(i.id), src = s?.source ?? 'auto';
      const edit = i.enabled
        ? `<input type="number" class="native switch-at" data-id="${esc(i.id)}" min="0" step="0.1" value="${i.at.toFixed(1)}" style="width:80px" aria-label="${trUi('switch.atAria', [esc(i.text || i.id)])}">
          <fluent-button size="small" appearance="subtle" data-switch-now="${esc(i.id)}">${trUi('cut.now')}</fluent-button>
          <fluent-button size="small" appearance="subtle" data-switch-move="${esc(i.id)}">${trUi('switch.move')}</fluent-button>
          <fluent-button size="small" appearance="subtle" data-switch-del="${esc(i.id)}">${trUi('switch.remove')}</fluent-button>`
        : `<fluent-button size="small" appearance="subtle" data-switch-on="${esc(i.id)}">${trUi('switch.restore')}</fluent-button>`;
      return `<li class="switch-item ${i.enabled ? '' : 'off'}">${i.enabled ? seekAt(insertStart(i)) : `<span class="caption">${trUi('switch.off')}</span>`}
        <b>${esc(i.text || '—')}</b> <span class="repair-tag ${src === 'ai' ? 'ai' : src === 'auto' ? 'rule' : 'manual'}">${switchTag[src] ?? esc(src)}</span>${s?.reason ? ` <span class="caption">${trUi('suggest.reason', [esc(s.reason)])}</span>` : ''}
        <span class="row">${edit}</span></li>`;
    }).join('');
    return `<h3>${trUi('switch.title')}</h3><p class="caption">${trUi('switch.help')}</p>
      ${rows ? `<ul class="notes switch-list">${rows}</ul>` : `<p class="caption">${trUi('switch.none')}</p>`}
      <div class="row"><fluent-button size="small" appearance="primary" id="switchAddNow">${trUi('switch.addNow')}</fluent-button></div>
      <h4>${trUi('switch.cands')}</h4><div id="switchCands">${switchCandList()}</div>
      <div id="switchMsg" role="status"></div>`;
  };
  const wireSwitchCands = () => $$('[data-switch-cand]').forEach(b => b.addEventListener('click', () => {
    const x = switchCands?.hash === planHash ? switchCands.candidates[Number(b.dataset.switchCand)] : null;
    if (x) patch([{ op: 'add_switch', value: x.at, type: 'cue', text: trUi('switch.cueReason', [x.cue]) }], '#switchMsg');
  }));
  const loadSwitchCands = () => {
    const hash = planHash;
    if (!hash || switchCands?.hash === hash || switchLoading === hash) return;
    switchLoading = hash;
    api(`/api/editplans/${epId}/switch-candidates`)
      .then(r => ({ hash, candidates: r.candidates ?? [], has_transcript: !!r.has_transcript }), error => ({ hash, candidates: [], error }))
      .then(c => {
        if (gone()) return;
        if (switchLoading === hash) switchLoading = null;
        if (hash !== planHash) return;
        switchCands = c;
        const box = $('#switchCands');
        if (box) {
          box.innerHTML = switchCandList(); wireSwitchCands();
          $$('#switchCands button.timestamp-seek').forEach(b => b.addEventListener('click', () => {
            const time = Number(b.dataset.time), video = $('#pv video');
            if (tl) tl.seek(time); else if (video) video.currentTime = time;
          }));
        }
      });
  };
  const wireSwitchPanel = () => {
    const invalid = () => { $('#switchMsg').innerHTML = info(trUi('switch.invalid', [bodyLen().toFixed(1)]), 'warning'); };
    $('#switchAddNow')?.addEventListener('click', () => { const t = nowBody(); if (t != null) patch([{ op: 'add_switch', value: Math.round(t * 1000) / 1000 }], '#switchMsg'); });
    $$('[data-switch-now]').forEach(b => b.addEventListener('click', () => {
      const t = nowBody(), inp = $$('input.switch-at').find(x => x.dataset.id === b.dataset.switchNow);
      if (t != null && inp) inp.value = t.toFixed(1);
    }));
    $$('[data-switch-move]').forEach(b => b.addEventListener('click', () => {
      const inp = $$('input.switch-at').find(x => x.dataset.id === b.dataset.switchMove), v = Number(inp?.value);
      if (!inp || inp.value === '' || !(v >= 0 && v <= bodyLen())) { invalid(); return; }
      patch([{ op: 'move_switch', target: b.dataset.switchMove, value: v }], '#switchMsg');
    }));
    $$('[data-switch-del]').forEach(b => b.addEventListener('click', () => patch([{ op: 'remove_switch', target: b.dataset.switchDel }], '#switchMsg')));
    $$('[data-switch-on]').forEach(b => b.addEventListener('click', () => patch([{ op: 'set_insert_enabled', target: b.dataset.switchOn, enabled: true }], '#switchMsg')));
    wireSwitchCands();
    loadSwitchCands();
  };
  const cutPanel = () => {
    const cuts = plan.cuts ?? [];
    const form = canCut() ? `<p class="caption">${trUi('cut.help')}</p>
      <div class="row cut-form">
        <label class="caption">${trUi('cut.start')} <input type="number" class="native" id="cutStart" min="0" step="0.1" value="${esc(cutDraft.start)}" style="width:88px"></label>
        <fluent-button size="small" appearance="subtle" id="cutStartNow">${trUi('cut.now')}</fluent-button>
        <label class="caption">${trUi('cut.end')} <input type="number" class="native" id="cutEnd" min="0" step="0.1" value="${esc(cutDraft.end)}" style="width:88px"></label>
        <fluent-button size="small" appearance="subtle" id="cutEndNow">${trUi('cut.now')}</fluent-button>
        <fluent-button size="small" appearance="primary" id="cutApply">${trUi('cut.apply')}</fluent-button></div>
      <p class="caption">${trUi('cut.bodyLen', [bodyLen().toFixed(1)])}</p>
      ${cuts.length ? `<ul class="notes cut-list">${cuts.map(c => `<li>${trUi('cut.item', [tc(c.t0), tc(c.t1), (c.t1 - c.t0).toFixed(1)])}${c.source === 'ai' ? ' <span class="repair-tag ai">AI</span>' : ''}${c.reason ? ` <span class="caption">${esc(c.reason)}</span>` : ''}
        <fluent-button size="small" appearance="subtle" data-restore-cut="${esc(c.id)}">${trUi('cut.restore')}</fluent-button></li>`).join('')}</ul>` : ''}`
      : `<p class="caption">${trUi('cut.unavailable')}</p>`;
    return `<h3>${trUi('cut.title')}</h3>${form}<div id="cutMsg" role="status"></div>
      ${switchPanel()}
      <h3>${trUi('suggest.title')}</h3>
      <p class="caption">${trUi('suggest.help')}${llmDest ? trUi('suggest.dest', [esc(llmDest)]) : trUi('suggest.noLlm')}</p>
      <div class="row"><input class="native" id="suggestInstruction" maxlength="300" placeholder="${trUi('suggest.placeholder')}" aria-label="${trUi('suggest.placeholder')}" value="${esc(suggest?.instruction ?? '')}">
        <fluent-button size="small" appearance="primary" id="suggestRun" ${suggesting || !llmDest ? 'disabled' : ''}>${SPARKLE}${suggesting ? trUi('suggest.running') : trUi('suggest.run')}</fluent-button></div>
      ${suggesting ? `<fluent-progress-bar aria-label="${trUi('suggest.running')}"></fluent-progress-bar>` : ''}
      <div id="suggestMsg" role="status">${suggestResult()}</div>`;
  };
  const runSuggest = async () => {
    if (suggesting) return;
    const instruction = $('#suggestInstruction')?.value.trim() ?? '';
    suggesting = true; draw();
    try {
      const r = await api(`/api/editplans/${epId}/suggestions`, { method: 'POST', body: { instruction: instruction || null } });
      if (gone()) return;
      // pin each cut to master time now, while the body times still match this plan
      suggest = { ...r, instruction, items: r.suggestions.map(s => s.kind === 'cut' ? { ...s, m0: masterOf(s.start), m1: masterOf(s.end) } : s.kind === 'switch' ? { ...s, m: masterOf(s.start) } : { ...s }) };
    } catch (e) { if (gone()) return; suggesting = false; draw(); $('#suggestMsg').innerHTML = errorBar(e); return; }
    suggesting = false; draw();
    $('#suggestMsg .qa-result')?.focus({ preventScroll: true });
  };
  const applySuggestion = async (i) => {
    const s = suggest?.items[i], at = s && suggestionNow(s);
    if (!at) return;
    const op = s.kind === 'cut'
      ? { op: 'cut_range', value: Math.round(at.b0 * 1000) / 1000, value2: Math.round(at.b1 * 1000) / 1000, type: 'ai', text: s.reason }
      : s.kind === 'switch' ? { op: 'add_switch', value: Math.round(at.b * 1000) / 1000, type: 'ai', text: s.reason }
      : { op: 'replace_text', target: at.telop.id, text: s.text };
    s.applied = true;
    if (await patch([op], '#suggestMsg') === false) { s.applied = false; draw(); }
  };
  const wireCutPanel = () => {
    const start = $('#cutStart'), end = $('#cutEnd');
    start?.addEventListener('input', () => { cutDraft.start = start.value; });
    end?.addEventListener('input', () => { cutDraft.end = end.value; });
    $('#cutStartNow')?.addEventListener('click', () => { const t = nowBody(); if (t != null) start.value = cutDraft.start = t.toFixed(1); });
    $('#cutEndNow')?.addEventListener('click', () => { const t = nowBody(); if (t != null) end.value = cutDraft.end = t.toFixed(1); });
    $('#cutApply')?.addEventListener('click', async () => {
      const b0 = Number(start.value), b1 = Number(end.value);
      if (start.value === '' || end.value === '' || !(b1 - b0 >= 0.1) || b0 < 0 || b1 > bodyLen() + 1e-3) { $('#cutMsg').innerHTML = info(trUi('cut.invalid', [bodyLen().toFixed(1)]), 'warning'); return; }
      if (await patch([{ op: 'cut_range', value: b0, value2: b1 }], '#cutMsg') !== false) { cutDraft.start = cutDraft.end = ''; draw(); }
    });
    $$('[data-restore-cut]').forEach(b => b.addEventListener('click', () => patch([{ op: 'restore_cut', target: b.dataset.restoreCut }], '#cutMsg')));
    $('#suggestRun')?.addEventListener('click', runSuggest);
    $$('[data-suggest-apply]').forEach(b => b.addEventListener('click', () => applySuggestion(Number(b.dataset.suggestApply))));
    wireSwitchPanel();
  };

  const patch = (ops, msg = '#msg') => writeReview(async () => {
    try { const r = await api(`/api/editplans/${epId}`, { method: 'PATCH', body: { ops } }); if (gone()) return; plan = r.plan; qa = r.qa; planHash = r.plan_hash; approval = r.approval; finalStale = r.final_render_stale; stale = stale || r.preview_stale; lastRepair = null; draw(); }
    catch (e) { if (!gone()) ($(msg) ?? $('#msg')).innerHTML = errorBar(e); return false; }
  });
  const textSearchTargets = () => $$('.telop-panel input.telop, .telop-panel input.card-text, .telop-panel input.ticker-text');
  const textSearchKind = (input) => input.classList.contains('telop') ? 'telop' : input.classList.contains('card-text') ? 'card' : 'ticker';
  const textSearchPattern = () => textSearchState.query
    ? new RegExp(textSearchState.query.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), `gu${textSearchState.matchCase ? '' : 'i'}`)
    : null;
  const textSearchMatches = () => {
    const pattern = textSearchPattern();
    if (!pattern) return [];
    return textSearchTargets().flatMap(input => {
      const matches = [];
      for (const match of input.value.matchAll(pattern)) matches.push({
        input, kind: textSearchKind(input), id: input.dataset.id, start: match.index, end: match.index + match[0].length,
      });
      return matches;
    });
  };
  const textSearchStatus = () => {
    const status = $('#telopSearchStatus');
    if (!status) return;
    if (textSearchState.result) {
      status.textContent = trUi(textSearchState.result.key, textSearchState.result.args);
      return;
    }
    if (!textSearchState.query) { status.textContent = ''; return; }
    const count = textSearchMatches().length;
    status.textContent = count ? trUi('textSearch.matches', [count]) : trUi('textSearch.noMatches');
  };
  const selectTextSearchMatch = (match, index, count) => {
    textSearchState.last = { kind: match.kind, id: match.id, start: match.start };
    textSearchState.result = { key: 'textSearch.position', args: [index + 1, count] };
    match.input.focus();
    match.input.setSelectionRange(match.start, match.end);
    textSearchStatus();
  };
  const textSearchOp = (kind, id, text) => kind === 'telop'
    ? { op: 'replace_text', target: id, text }
    : kind === 'card' ? { op: 'replace_card_text', target: id, text }
      : { op: 'replace_ticker_text', target: id, text };
  const wireTextSearch = () => {
    const find = $('#telopFind'), replace = $('#telopReplace'), matchCase = $('#telopFindCase');
    if (!find || !replace || !matchCase) return;
    const resetSearch = () => { textSearchState.last = null; textSearchState.result = null; textSearchStatus(); };
    find.addEventListener('input', () => { textSearchState.query = find.value; resetSearch(); });
    replace.addEventListener('input', () => { textSearchState.replacement = replace.value; resetSearch(); });
    matchCase.addEventListener('change', () => { textSearchState.matchCase = matchCase.checked; resetSearch(); });
    const move = direction => {
      if (!textSearchState.query) { textSearchState.result = { key: 'textSearch.empty', args: [] }; textSearchStatus(); return; }
      const matches = textSearchMatches();
      if (!matches.length) { textSearchState.last = null; textSearchState.result = null; textSearchStatus(); return; }
      const current = matches.findIndex(m => m.kind === textSearchState.last?.kind && m.id === textSearchState.last?.id && m.start === textSearchState.last?.start);
      const index = current < 0 ? (direction > 0 ? 0 : matches.length - 1) : (current + direction + matches.length) % matches.length;
      selectTextSearchMatch(matches[index], index, matches.length);
    };
    $('#telopFindPrev').addEventListener('click', () => move(-1));
    $('#telopFindNext').addEventListener('click', () => move(1));
    find.addEventListener('keydown', event => {
      if (event.key === 'Enter') { event.preventDefault(); move(event.shiftKey ? -1 : 1); }
    });
    $('#telopReplaceOne').addEventListener('click', async () => {
      if (!textSearchState.query) { textSearchState.result = { key: 'textSearch.empty', args: [] }; textSearchStatus(); return; }
      const matches = textSearchMatches();
      const currentIndex = matches.findIndex(m => m.kind === textSearchState.last?.kind && m.id === textSearchState.last?.id && m.start === textSearchState.last?.start);
      const index = currentIndex < 0 ? 0 : currentIndex, match = matches[index];
      if (!match) { textSearchState.result = null; textSearchStatus(); return; }
      const value = match.input.value.slice(0, match.start) + textSearchState.replacement + match.input.value.slice(match.end);
      if (match.input.maxLength >= 0 && value.length > match.input.maxLength) {
        textSearchState.result = { key: 'textSearch.tooLong', args: [] }; textSearchStatus(); return;
      }
      textSearchState.last = null;
      textSearchState.result = { key: 'textSearch.replaceResult', args: [1, 0] };
      if (match.kind !== 'telop') stale = true;
      const result = await patch([textSearchOp(match.kind, match.id, value)]);
      if (result === false || gone()) { textSearchState.result = null; textSearchStatus(); return; }
      const updated = textSearchTargets().find(input => textSearchKind(input) === match.kind && input.dataset.id === match.id);
      if (updated) { updated.focus(); updated.setSelectionRange(match.start, match.start + textSearchState.replacement.length); }
    });
    $('#telopReplaceAll').addEventListener('click', async () => {
      if (!textSearchState.query) { textSearchState.result = { key: 'textSearch.empty', args: [] }; textSearchStatus(); return; }
      const matches = textSearchMatches();
      if (!matches.length) { textSearchState.last = null; textSearchState.result = null; textSearchStatus(); return; }
      const grouped = new Map();
      for (const match of matches) {
        if (!grouped.has(match.input)) grouped.set(match.input, { kind: match.kind, id: match.id, value: match.input.value });
      }
      let replaced = 0, skipped = 0;
      for (const [input, item] of grouped) {
        const inInput = matches.filter(match => match.input === input);
        for (const match of inInput.reverse()) {
          const value = item.value.slice(0, match.start) + textSearchState.replacement + item.value.slice(match.end);
          if (input.maxLength >= 0 && value.length > input.maxLength) { skipped++; continue; }
          item.value = value; replaced++;
        }
      }
      const ops = [...grouped.values()].filter(item => item.value !== textSearchTargets().find(input => textSearchKind(input) === item.kind && input.dataset.id === item.id)?.value)
        .map(item => textSearchOp(item.kind, item.id, item.value));
      textSearchState.last = null;
      textSearchState.result = { key: 'textSearch.replaceResult', args: [replaced, skipped] };
      if (!ops.length) { textSearchStatus(); return; }
      if (ops.some(op => op.op !== 'replace_text')) stale = true;
      const result = await patch(ops);
      if (result === false || gone()) { textSearchState.result = null; textSearchStatus(); return; }
      $('#telopFind')?.focus();
    });
    textSearchStatus();
  };

  // ---- inspector: the selected timeline block's state and the edits the review already offers for it ----
  const evidenceText = (t) => {
    if (!['emphasis', 'headline', 'hook', 'counter'].includes(t.type)) return '';
    if (t.summary_source) return trUi('summary.evidence', [t.summary_source.t0.toFixed(1), t.summary_source.t1.toFixed(1)]);
    const words = t.source_word_ids.map(id => tr.words.find(w => w.id === id)).filter(Boolean);
    return words.length ? trUi('m638', [[...new Set(words.map(w => w.speaker))].join('/'), words[0].t0.toFixed(1), words.at(-1).t1.toFixed(1), words.map(w => w.text).join('')]) : trUi('m639');
  };
  const findingsBlock = (kind, id) => {
    const list = qa.map(localizeQa).filter(q => q.status === 'fail' || q.status === 'warn')
      .flatMap(q => (q.items ?? []).filter(it => it.kind === kind && it.target === id).map(it => `<li><span class="qa-status ${q.status}">${statusName[q.status]}</span> <b>${esc(q.check_id)}</b> ${esc(q.message)}<br><span class="caption">${esc(it.detail)}</span></li>`));
    return list.length ? `<h3>${trUi('insp.findings')}</h3><ul class="insp-findings">${list.join('')}</ul>` : '';
  };
  const inspHead = (tag, cls, extra = '') => `<div class="insp-head"><span class="tag ${esc(cls)}">${esc(tag)}</span>${extra}</div>`;
  const inspText = (label, cls, value, max, placeholder = '') => `<label class="insp-field"><span class="caption">${label}</span><input class="native ${cls}" value="${esc(value)}" maxlength="${max}" placeholder="${esc(placeholder)}"></label>`;
  const inspTelop = (t) => {
    const start = finalT(t.start), end = finalT(t.end, true), w = width(t.text), cps = w / Math.max(0.05, t.end - t.start);
    const maxW = capStyle.max_chars_per_line ?? 14, maxCps = capStyle.max_cps ?? 6, limit = maxW * (t.type === 'caption' ? capStyle.max_lines ?? 1 : 1);
    const evidence = evidenceText(t);
    return `${inspHead(typeLabel[t.type] ?? t.type, t.type, `<span class="caption">${esc(t.id)}</span>${t.approved ? '' : `<span class="caption warnc">${trUi('tl.state.unapproved')}</span>`}`)}
      <p class="caption">${trUi('insp.range', [tc(start), tc(end), (t.end - t.start).toFixed(2)])}</p>
      ${inspText(trUi('m656'), 'insp-text', t.text, t.summary_source ? 72 : 40)}
      <div class="row insp-color">
        <label class="insp-field"><span class="caption">${trUi('color.label')}</span><input type="color" id="inspColor" value="${esc((t.color ?? '#FFFFFF').toLowerCase())}"></label>
        <span class="caption">${t.color ? esc(t.color) : trUi('color.default')}</span>
        <label class="caption"><input type="checkbox" id="inspColorAll"> ${trUi('color.allOfType', [esc(typeLabel[t.type] ?? t.type)])}</label>
        ${t.color || plan.telops.some(x => x.type === t.type && x.color) ? `<fluent-button size="small" appearance="subtle" id="inspColorReset">${trUi('color.reset')}</fluent-button>` : ''}</div>
      <div class="row insp-times">
        <label class="insp-field"><span class="caption">${trUi('insp.bodyStart')}</span><input type="number" class="native insp-time" value="${t.start.toFixed(2)}" min="0" step="0.1"></label>
        <label class="insp-field"><span class="caption">${trUi('insp.bodyEnd')}</span><input type="number" class="native insp-time" value="${t.end.toFixed(2)}" min="0" step="0.1"></label></div>
      <div class="row">${t.approved ? '' : `<fluent-button size="small" appearance="primary" id="inspApprove">${trUi('m524')}</fluent-button>`}
        ${field(trUi('m646'), `<fluent-switch slot="input" id="inspEnabled" ${t.enabled ? 'checked' : ''}></fluent-switch>`)}</div>
      ${t.type === 'caption' && ((presetTelop.types ?? []).includes('shout') || t.style === 'Shout') ? `<div class="row">${field(trUi('insp.shout'), `<fluent-switch slot="input" id="inspShout" ${t.style === 'Shout' ? 'checked' : ''}></fluent-switch>`)}</div><p class="caption">${trUi('insp.shoutHint')}</p>` : ''}
      <p class="caption"><span class="${w > limit && t.type !== 'headline' ? 'warn' : ''}">${trUi('insp.chars', [w, limit])}</span>${t.type === 'caption' ? ` · <span class="${cps > maxCps ? 'warn' : ''}">${trUi('insp.cps', [cps.toFixed(1), maxCps])}</span>` : ''}</p>
      ${evidence ? `<p class="caption evidence">${esc(evidence)}</p>` : ''}
      ${findingsBlock('telop', t.id)}
      <fluent-button size="small" appearance="subtle" id="inspRow">${trUi('insp.showRow')}</fluent-button>`;
  };
  const inspInsert = (i) => {
    const on = i.enabled && i.duration > 0, start = on ? insertStart(i) : finalT(i.at), name = isTsukkomiCard(i) ? trUi('m512') : insertName[i.kind] ?? i.kind;
    const file = (i.path ?? '').split(/[\\/]/).pop();
    return `${inspHead(name, groupOf(i), `<span class="caption">${esc(i.id)}</span>`)}
      <p class="caption">${on ? trUi('insp.range', [tc(start), tc(start + Number(i.duration)), Number(i.duration).toFixed(2)]) : trUi('insp.insertOff', [tc(start)])}</p>
      ${i.kind === 'card' ? inspText(trUi('m656'), 'insp-card', i.text, 20, i.path ? trUi('m522') : '') : ''}
      ${i.kind === 'recap' ? `${inspText(trUi('recap.summaryLabel'), 'insp-card', i.text, 40, '')}${recapDetails(i)}` : ''}
      ${i.kind === 'speaker' ? `<p>${esc(i.text)}<br>${esc(i.speaker_title)}</p>` : ''}
      ${file ? `<p class="caption">${esc(file)}</p>` : ''}
      <div class="row">${i.approved || !i.text ? '' : `<fluent-button size="small" appearance="primary" id="inspApproveCard">${trUi('m524')}</fluent-button>`}
        ${field(trUi('m646'), `<fluent-switch slot="input" id="inspInsEnabled" ${i.enabled ? 'checked' : ''}></fluent-switch>`)}</div>
      ${findingsBlock('insert', i.id)}
      <fluent-button size="small" appearance="subtle" id="inspRow">${trUi('insp.showRow')}</fluent-button>`;
  };
  const inspClip = (c, n) => {
    const b0 = plan.timeline.slice(0, n).reduce((a, x) => a + (x.src_out - x.src_in) / (x.speed || 1), 0), len = (c.src_out - c.src_in) / (c.speed || 1);
    const cur = Number(c.transition_sec ?? 0);
    const opts = [...new Set([0, 0.2, 0.3, 0.4, 0.5, 0.6, 0.8, 1, cur])].sort((a, b) => a - b)
      .map(v => `<option value="${v}" ${Math.abs(v - cur) < 0.01 ? 'selected' : ''}>${v === 0 ? trUi('opt.cut') : trUi('opt.sec', [v])}</option>`).join('');
    return `${inspHead(trUi('m565', [c.clip_id]), 'clip', `<span class="caption">${esc(c.role === 'body' ? trUi('opt.role.body') : roleName[c.role] ?? c.role)}</span>`)}
      <p class="caption">${trUi('insp.range', [tc(finalT(b0)), tc(finalT(b0 + len, true)), len.toFixed(2)])}</p>
      <dl class="insp-props">
        <dt>${trUi('opt.col.source')}</dt><dd>${esc(assetName(c.asset_id))} · ${tc(c.src_in)}–${tc(c.src_out)}</dd>
        ${c.speed && c.speed !== 1 ? `<dt>${trUi('m658')}</dt><dd>×${c.speed}</dd>` : ''}
        <dt>${trUi('opt.col.frame')}</dt><dd>${esc(reframeName[c.reframe?.mode] ?? c.reframe?.mode ?? '—')}</dd>
        ${c.pip ? `<dt>${trUi('opt.pip')}</dt><dd>${esc(assetName(c.pip.asset_id))}</dd>` : ''}
      </dl>
      ${n === 0 ? '' : `<label class="insp-field"><span class="caption">${trUi('opt.col.transition')}</span><select class="native" id="inspTransition">${opts}</select></label>`}
      ${findingsBlock('clip', c.clip_id)}
      <p class="caption">${trUi('insp.clipNote')}</p>`;
  };
  const inspCue = (c) => {
    const sp = cueSpans().find(x => x.c.id === c.id), beat = plan.audio.bgm_mode === 'beat';
    return `${inspHead('BGM', 'bgm', `<b>${trUi('m546', [energyWord(c.scene_energy)])}</b><span class="caption">${c.auto ? trUi('m542') : trUi('m543')}</span>`)}
      <p class="caption">${trUi('insp.range', [tc(sp.start), tc(sp.end), (sp.end - sp.start).toFixed(1)])}</p>
      <label class="insp-field"><span class="caption">${trUi('m547')}</span><select class="native" id="inspCueTrack" ${beat ? 'disabled' : ''}>${cueTrackOpts(c)}</select></label>
      <label class="insp-field"><span class="caption">${trUi('m550')}</span><select class="native" id="inspCueTrim">${cueTrimOpts(c)}</select></label>
      <p class="caption">${trUi('m552', [esc(getLanguage() === 'ja' ? c.reason : c.auto ? trUi('bgm.reasonAuto', [c.scene_energy?.toFixed(2) ?? '—', c.track_energy?.toFixed(2) ?? '—']) : trUi('bgm.reasonManual'))])}</p>`;
  };
  const inspSfx = (e) => `${inspHead(trUi('tl.track.sfx'), 'sfx', `<b>${esc(e.kind)}</b>`)}
      <p class="caption">${trUi('insp.at', [tc(finalT(e.t))])}</p>
      <label class="insp-field"><span class="caption">${trUi('opt.col.gain')} (dB)</span><input type="number" class="native" id="inspSfxGain" value="${Number(e.gain_db ?? 0)}" min="-30" max="6" step="0.5"></label>
      <div class="row"><fluent-button size="small" appearance="subtle" id="inspSfxDel">${trUi('opt.delete')}</fluent-button></div>
      ${plan.audio.sfx_enabled ? '' : `<p class="caption">${trUi('insp.sfxOff')}</p>`}`;
  const selection = () => { const key = tlState.selected ?? '', at = key.indexOf(':'); return at < 0 ? [key, ''] : [key.slice(0, at), key.slice(at + 1)]; };
  const inspectorHtml = () => {
    const [kind, id] = selection();
    const body = (() => {
      if (kind === 'telop') { const t = plan.telops.find(x => x.id === id); if (t) return inspTelop(t); }
      if (kind === 'insert') { const i = (plan.inserts ?? []).find(x => x.id === id); if (i) return inspInsert(i); }
      if (kind === 'clip') { const n = plan.timeline.findIndex(c => c.clip_id === id); if (n >= 0) return inspClip(plan.timeline[n], n); }
      if (kind === 'cue') { const c = (plan.audio.bgm_cues ?? []).find(x => x.id === id); if (c) return inspCue(c); }
      if (kind === 'sfx') { const e = plan.audio.sfx?.[Number(id)]; if (e) return inspSfx(e); }
      return `<p class="caption">${trUi('insp.empty')}</p><p class="caption">${trUi('insp.keys')}</p>`;
    })();
    return `<h2 id="insp-title">${trUi('insp.title')}</h2>${body}<div id="inspMsg" role="status"></div>`;
  };
  const wireInspector = () => {
    const [kind, id] = selection(), msg = '#inspMsg', box = $('#inspector');
    if (!box) return;
    const on = (sel, type, fn) => $(sel, box)?.addEventListener(type, fn);
    on('.insp-text', 'change', (e) => patch([{ op: 'replace_text', target: id, text: e.target.value }], msg));
    const colorOp = (color) => {
      const t = plan.telops.find(x => x.id === id);
      stale = true;
      patch([$('#inspColorAll', box)?.checked && t ? { op: 'set_telop_color', type: t.type, text: color } : { op: 'set_telop_color', target: id, text: color }], msg);
    };
    on('#inspColor', 'change', (e) => colorOp(e.target.value));
    on('#inspColorReset', 'click', () => colorOp(''));
    const times = $$('.insp-time', box);
    times.forEach(inp => inp.addEventListener('change', () => patch([{ op: 'set_telop_time', target: id, value: Number(times[0].value), value2: Number(times[1].value) }], msg)));
    on('#inspApprove', 'click', () => patch([{ op: 'approve', target: id }], msg));
    on('#inspEnabled', 'change', (e) => patch([{ op: 'set_enabled', target: id, enabled: e.target.checked }], msg));
    on('#inspShout', 'change', (e) => patch([{ op: 'set_shout', target: id, enabled: e.target.checked }], msg));
    on('.insp-card', 'change', (e) => { stale = true; patch([{ op: 'replace_card_text', target: id, text: e.target.value }], msg); });
    on('#inspApproveCard', 'click', () => patch([{ op: 'approve_card', target: id }], msg));
    on('#inspInsEnabled', 'change', (e) => { stale = true; patch([{ op: 'set_insert_enabled', target: id, enabled: e.target.checked }], msg); });
    on('#inspTransition', 'change', (e) => patch([{ op: 'set_clip_transition', target: id, value: Number(e.target.value) }], msg));
    on('#inspCueTrack', 'change', (e) => patch([{ op: 'set_bgm_cue', target: id, text: e.target.value }], msg));
    on('#inspCueTrim', 'change', (e) => patch([{ op: 'set_bgm_trim', target: id, value: Number(e.target.value) }], msg));
    on('#inspSfxGain', 'change', (e) => patch([{ op: 'set_sfx_event', target: id, value: Number(e.target.value) }], msg));
    on('#inspSfxDel', 'click', () => { tlState.selected = null; patch([{ op: 'delete_sfx_event', target: id }], msg); });
    on('#inspRow', 'click', () => focusTarget(id, kind));
  };
  const tlContext = () => ({
    words: tr.words, qa: qa.map(localizeQa), typeLabel, assetName, roleName, trackLabel, cueColor, insertGroup: groupOf,
    insertName: (i) => isTsukkomiCard(i) ? trUi('m512') : insertName[i.kind] ?? i.kind,
  });

  const reviewNav = () => {
    const i = cands.findIndex(x => x.candidate.edit_plan_id === epId);
    if (i < 0 || cands.length < 2) return '';
    const prev = cands.slice(0, i).findLast(reviewAvailable), next = cands.slice(i + 1).find(reviewAvailable);
    return `<nav class="row video-nav" aria-label="${trUi('m607')}">
      ${prev ? `<fluent-anchor-button size="small" appearance="subtle" id="prevVideo" href="#/ep/${esc(prev.candidate.edit_plan_id)}">${trUi('m605')}</fluent-anchor-button>` : ''}
      <label class="caption">${trUi('m608', [i + 1, cands.length])} <select class="native" id="videoSel" aria-label="${trUi('m609')}">${cands.map((x, k) =>
        `<option value="${esc(x.candidate.edit_plan_id)}" ${k === i ? 'selected' : ''} ${reviewAvailable(x) ? '' : 'disabled'}>${k + 1}. ${esc(videoName(x))} — ${videoStatus(k === i ? { ...x, approval } : x, job).label}</option>`).join('')}</select></label>
      ${next ? `<fluent-anchor-button size="small" appearance="subtle" id="nextVideo" href="#/ep/${esc(next.candidate.edit_plan_id)}">${trUi('m606')}</fluent-anchor-button>` : ''}
    </nav>`;
  };
  const approveNextLabel = () => {
    const next = nextToReview(cands, epId);
    return next ? trUi('m627', [videoName(next)]) : trUi('m628');
  };
  const draw = () => {
    const unapprovedText = plan.telops.some(t => t.enabled && !t.approved) || active().some(i => (i.kind === 'card' || i.kind === 'recap') && i.text && !i.approved);
    const hardFail = qa.some(q => q.check_id.startsWith('H-') && q.status === 'fail'
      && !(q.check_id === 'H-08' && approval?.stale && !unapprovedText));
    const maxW = capStyle.max_chars_per_line ?? 14, maxCps = capStyle.max_cps ?? 6, maxLines = capStyle.max_lines ?? 1;
    const dis = hardFail ? 'disabled' : '';
    const multi = !!me && cands.length > 1;
    const oldVideo = $('#pv video');
    if (oldVideo) tlState.time = oldVideo.currentTime;
    // keyboard edits on a timeline block keep focus on it through the redraw
    const focusedKey = document.activeElement?.closest?.('.nle-timeline .tl-item')?.dataset.key;
    const tlModel = buildTimeline(plan, tlContext());
    // Snapshot the current view at redraw time, not when the save starts.
    const panelOpen = (selector) => !tl || $(selector, main)?.open !== false ? 'open' : '';
    const listSelector = '.telop-panel > .scroll';
    const oldList = tl && $(listSelector, main);
    const scroll = oldList ? { pageTop: window.scrollY, listTop: oldList.scrollTop } : null;
    main.innerHTML = `
      <div class="row" style="justify-content:space-between"><h1>${trUi('m008')}</h1>
        <div id="reviewVideoNav">${reviewNav()}</div>
        <div class="row">${safeToggle()}<fluent-anchor-button href="#/job/${esc(job.id)}" appearance="subtle">${trUi('m647')}</fluent-anchor-button></div></div>
      <div id="reviewGeneration">${generationProgress(job, cands)}</div>
      <div id="candidateRefreshError" aria-live="polite"></div>
      <div class="nle">
        <div class="nle-top">
          <section class="card nle-monitor" aria-label="${trUi('tl.monitor')}">
            ${previewUrl ? phone(previewUrl + (stale ? '' : `?v=${Date.now()}`), 'pv') : `<div class="nle-noprev"><p>${trUi('tl.noPreview')}</p></div>`}
            ${transportHtml(tlModel, !!previewUrl)}
            ${stale ? info(trUi('m610'), 'warning') : ''}
            <div class="row nle-monitor-actions"><fluent-button id="repreview" ${stale ? 'appearance="primary"' : ''}>${trUi('m648')}</fluent-button></div>
            <div id="pvMsg"></div>
          </section>
          <div class="nle-side">
            <section class="card stack nle-approval" aria-labelledby="nle-approval-title">
              <h2 id="nle-approval-title">${trUi('review.approval')}</h2>
              <div id="review-approval">${approvalBadge(approval)}</div>
              ${finalStale ? info(trUi('m626'), 'warning') : ''}
              ${multi ? `<fluent-button appearance="primary" id="approveNext" ${dis}>${esc(approveNextLabel())}</fluent-button>
              <fluent-button id="approveBack" ${dis}>${trUi('m629')}</fluent-button>
              <fluent-button appearance="subtle" id="export" ${dis}>${trUi('m630')}</fluent-button>
              <p class="caption">${trUi('m631')}</p>`
              : `<fluent-button appearance="primary" id="export" ${dis}>${trUi('m633')}</fluent-button>
              ${me ? `<fluent-button id="approveBack" ${dis}>${trUi('m632')}</fluent-button>` : ''}`}
              ${hardFail ? `<span class="caption fail">${trUi('m634')}</span>` : ''}
              <div id="reviewActionMsg"></div>
            </section>
            <section class="card nle-inspector" id="inspector" aria-labelledby="insp-title">${inspectorHtml()}</section>
          </div>
        </div>
        ${timelineHtml(tlModel, tlState)}
      </div>
      <div id="msg" class="review-edit-message"></div>
      <div class="grid cols-review">
        <details class="card review-panel audio-panel" ${panelOpen('.audio-panel')}>
          <summary><h2 id="h-bgm">${trUi('m558')}</h2></summary>
          <div class="stack">
            <p class="caption">${trUi('m649', [plan.series ? `${esc(plan.series.label)}（${plan.series.part}/${plan.series.parts}）· ` : '', (() => { const d = plan.timeline.reduce((a, c) => a + (c.src_out - c.src_in) / (c.speed || 1), 0); const all = d + active().reduce((a, i) => a + i.duration, 0); const f = (x) => x >= 180 ? fmt(x) : trUi('m519', [x.toFixed(1)]); return all - d > 0.01 ? trUi('m611', [f(d), f(all)]) : f(d); })(), plan.timeline.length, plan.telops.filter(t => t.enabled).length])}</p>
            ${plan.series?.chapters?.length ? `<details><summary class="caption">${trUi('m612', [plan.series.chapters.length])}</summary><ul class="notes">${plan.series.chapters.map(ch => `<li>${fmt(ch.start)} ${esc(ch.title)}</li>`).join('')}</ul></details>` : ''}
            <details><summary class="caption">${trUi('m650')}</summary>
              <ul class="notes">${plan.timeline.map(c => `<li>${trUi('m618', [esc(c.clip_id), esc(assetName(c.asset_id)), c.role !== 'body' ? `（${esc(roleName[c.role] ?? c.role)}）` : '', ((c.src_out - c.src_in) / (c.speed || 1)).toFixed(1), c.speed && c.speed !== 1 ? trUi('m613', [c.speed]) : '', c.reframe?.mode === 'face' ? trUi('m614') : '', c.reframe?.mode === 'screen' ? (c.reframe.crop_w ? trUi('m615') : trUi('m616')) : '', c.pip ? trUi('m617', [esc(assetName(c.pip.asset_id))]) : ''])}</li>`).join('')}</ul></details>
            ${bgmPanel()}
            <details><summary class="caption">${trUi('m651')}</summary>
              <p class="caption">${trUi('m652')}</p>
              <div class="words">${tr.words.filter(w => plan.timeline.some(c => (w.t0 + w.t1) / 2 >= (c.audio_in ?? c.src_in) && (w.t0 + w.t1) / 2 <= (c.audio_in ?? c.src_in) + (c.src_out - c.src_in))).map(w => `<input class="native wd" data-id="${esc(w.id)}" value="${esc(w.text)}" size="${Math.max(2, [...w.text].length + 1)}" maxlength="30" aria-label="${trUi('m619', [esc(w.text)])}">`).join('')}</div></details>
            ${plan.series ? `<p class="caption">${trUi('m620')}</p>` : `<h3>${trUi('m621')}</h3>
            <div class="row"><fluent-button size="small" data-adj="start:1">${trUi('m622')}</fluent-button><fluent-button size="small" data-adj="start:-1">${trUi('m623')}</fluent-button></div>
            <div class="row"><fluent-button size="small" data-adj="end:-1">${trUi('m624')}</fluent-button><fluent-button size="small" data-adj="end:1">${trUi('m625')}</fluent-button></div>`}
            ${cutPanel()}
          </div>
        </details>
        ${qaPanel(panelOpen('.qa-panel'))}
        <details class="card review-panel telop-panel" ${panelOpen('.telop-panel')}>
          <summary><h2>${trUi('m653')}</h2></summary>
          <div class="row telop-bulk">${plan.telops.some(t => t.type === 'tsukkomi' && !t.approved) || (plan.inserts ?? []).some(i => isTsukkomiCard(i) && i.text && !i.approved) ? `<fluent-button size="small" id="approveAll">${trUi('m635')}</fluent-button>` : ''}${(plan.inserts ?? []).some(i => (i.kind === 'card' || i.kind === 'recap') && !isTsukkomiCard(i) && i.text && !i.approved) ? `<fluent-button size="small" id="approveCards">${trUi('m636')}</fluent-button>` : ''}${optBtn('telops')}</div>
          ${textSearchMarkup()}
          <div class="row">${filterTypes.filter(t => itemsOf(t).length || ['caption', 'emphasis', 'headline'].includes(t)).map(t => field(typeLabel[t], `<fluent-switch slot="input" data-type="${t}" ${itemsOf(t).some(x => x.enabled) || !itemsOf(t).length ? 'checked' : ''}></fluent-switch>`)).join('')}</div>
          <p class="caption">${trUi('m654', [maxW, maxLines > 1 ? trUi('m637', [maxLines]) : '', maxCps])}</p>
          <div class="scroll"><table class="list"><thead><tr><th class="telop-action-col">${trUi('m524')} / ${trUi('m646')}</th><th class="telop-type-col">${trUi('m304')}</th><th class="telop-time-col">${trUi('m655')}</th><th>${trUi('m656')}</th><th class="telop-stat-col">${trUi('m657')}</th><th class="telop-stat-col">${trUi('m658')}</th></tr></thead><tbody>
            ${[...plan.telops.map(t => ({ at: finalT(t.start), t })), ...(plan.inserts ?? []).map(i => ({ at: i.enabled && i.duration > 0 ? insertStart(i) : finalT(i.at), i }))]
              .sort((a, b) => a.at - b.at || (a.i ? 0 : 1) - (b.i ? 0 : 1)).map(({ t, i }) => i ? insertRow(i) : (() => {
              const w = width(t.text), cps = w / Math.max(0.05, t.end - t.start);
              const start = finalT(t.start), end = finalT(t.end, true);
              return `<tr class="${t.enabled ? '' : 'off'}" data-telop="${esc(t.id)}">
                <td><div class="row telop-actions">${t.approved ? '' : `<fluent-button size="small" data-approve="${esc(t.id)}">${trUi('m524')}</fluent-button>`}<fluent-switch data-id="${esc(t.id)}" class="en" ${t.enabled ? 'checked' : ''} aria-label="${trUi('m646')}"></fluent-switch></div></td>
                <td><span class="tag ${esc(t.type)}">${esc(typeLabel[t.type] ?? t.type)}</span></td>
                <td><button class="timestamp-seek" type="button" data-time="${start.toFixed(3)}" aria-label="${trUi('m644', [start.toFixed(1), end.toFixed(1)])}">${start.toFixed(1)}–${end.toFixed(1)}</button>
                  <div class="row telop-times"><input type="number" class="native telop-time" data-id="${esc(t.id)}" data-edge="start" value="${t.start.toFixed(2)}" min="0" step="0.1" aria-label="${trUi('opt.tStart', [esc(t.id)])}">
                  <input type="number" class="native telop-time" data-id="${esc(t.id)}" data-edge="end" value="${t.end.toFixed(2)}" min="0" step="0.1" aria-label="${trUi('opt.tEnd', [esc(t.id)])}"></div></td>
                <td><input class="telop" data-id="${esc(t.id)}" value="${esc(t.text)}" maxlength="${t.summary_source ? 72 : 40}" aria-label="${trUi('m645', [esc(t.id)])}">
                  ${['emphasis', 'headline', 'hook', 'counter'].includes(t.type) ? (() => {
                    if (t.summary_source) return `<p class="caption evidence" data-evidence="${esc(t.id)}">${esc(trUi('summary.evidence', [t.summary_source.t0.toFixed(1), t.summary_source.t1.toFixed(1)]))}</p>`;
                    const words = t.source_word_ids.map(id => tr.words.find(w => w.id === id)).filter(Boolean);
                    const evidence = words.length ? trUi('m638', [[...new Set(words.map(w => w.speaker))].join('/'), words[0].t0.toFixed(1), words.at(-1).t1.toFixed(1), words.map(w => w.text).join('')]) : trUi('m639');
                    return `<p class="caption evidence" data-evidence="${esc(t.id)}">${esc(evidence)}</p>
                      <label class="caption">${trUi('m641')} <select class="native evidence-select" data-id="${esc(t.id)}" aria-label="${trUi('m642', [esc(t.id)])}"><option value="">${trUi('m643')}</option>
                      ${tr.sentences.filter(s => plan.timeline.some(c => s.t1 > (c.audio_in ?? c.src_in) && s.t0 < (c.audio_in ?? c.src_in) + c.src_out - c.src_in)).map(s => {
                        const ids = tr.words.slice(s.first_word, s.last_word + 1).filter(w => plan.timeline.some(c => w.t0 >= (c.audio_in ?? c.src_in) - 0.15 && w.t1 <= (c.audio_in ?? c.src_in) + c.src_out - c.src_in + 0.15)).map(w => w.id);
                        return `<option value="${esc(JSON.stringify(ids))}" ${JSON.stringify(ids) === JSON.stringify(t.source_word_ids) ? 'selected' : ''}>${trUi('m640', [s.speaker, s.t0.toFixed(1), esc(s.text)])}</option>`;
                      }).join('')}</select></label>`;
                  })() : ''}</td>
                <td class="${w > maxW * (t.type === 'caption' ? maxLines : 1) && t.type !== 'headline' ? 'warn' : ''}">${w}</td>
                <td class="${t.type === 'caption' && cps > maxCps ? 'warn' : 'caption'}">${t.type === 'caption' ? cps.toFixed(1) : ''}</td></tr>`;
            })()).join('')}
          </tbody></table></div>
          ${tickerPanel()}
          ${analysisPanel()}
        </details>
      </div>`;
    main.onkeydown = (event) => {
      const panel = event.target.closest?.('.telop-panel');
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'f' && panel) {
        event.preventDefault();
        panel.open = true;
        $('#telopFind')?.focus();
        $('#telopFind')?.select();
      }
    };
    wireSafeToggle();
    tl = wireTimeline(main, tlModel, tlState, {
      video: () => $('#pv video'),
      onSelect: (key) => selectKey(key, true),
      // a marker on the timeline selects its block without scrolling the page down to the list
      onTarget: (kind, target) => { focusTarget(target, kind, false); selectKey(keyOf(kind, target)); },
      onTelopTime: (id, start, end) => patch([{ op: 'set_telop_time', target: id, value: start, value2: end }], '#inspMsg'),
    });
    wireInspector();
    if (focusedKey) $(`.tl-item[data-key="${CSS.escape(focusedKey)}"]`)?.focus({ preventScroll: true });
    { const v = $('#pv video'), t = tlState.time; if (v && t > 0) v.addEventListener('loadedmetadata', () => { v.currentTime = Math.min(t, v.duration || t); }, { once: true }); }
    wireQaPanel();
    wireTextSearch();
    wireCutPanel();
    $$('button.timestamp-seek').forEach(button => button.addEventListener('click', () => {
      const time = Number(button.dataset.time);
      if (!Number.isFinite(time)) return;
      if (tl) tl.seek(time); else { const video = $('#pv video'); if (video) video.currentTime = Number.isFinite(video.duration) ? Math.min(time, video.duration) : time; }
      const row = button.closest('tr[data-telop], tr[data-insert]');
      if (row) selectKey(row.dataset.telop ? `telop:${row.dataset.telop}` : `insert:${row.dataset.insert}`);
    }));
    $$('input.wd').forEach(inp => inp.addEventListener('change', () => writeReview(async () => {
      try { tr = await api(`/api/assets/${plan.audio.master}/transcript`, { method: 'PATCH', body: { edits: [{ word_id: inp.dataset.id, text: inp.value }] } }); return await patch([{ op: 'replan' }]); }
      catch (e) { if (!gone()) $('#msg').innerHTML = errorBar(e); return false; }
    })));
    $$('input.telop').forEach(inp => inp.addEventListener('change', () => patch([{ op: 'replace_text', target: inp.dataset.id, text: inp.value }])));
    $$('select.evidence-select').forEach(select => select.addEventListener('change', () => patch([{ op: 'set_evidence', target: select.dataset.id, source_word_ids: select.value ? JSON.parse(select.value) : [] }])));
    $$('fluent-switch.en').forEach(sw => sw.addEventListener('change', () => patch([{ op: 'set_enabled', target: sw.dataset.id, enabled: sw.checked }])));
    $$('fluent-switch[data-type]').forEach(sw => sw.addEventListener('change', () => patch([{ op: 'set_type_enabled', type: sw.dataset.type, enabled: sw.checked }])));
    $$('[data-approve]').forEach(b => b.addEventListener('click', () => patch([{ op: 'approve', target: b.dataset.approve }])));
    $('#qaApproveRepair')?.addEventListener('click', () => { const ops = approvalOps((lastRepair?.changes ?? []).filter(c => c.needs_approval)); if (ops.length) patch(ops); });
    $$('[data-approve-listed]').forEach(b => b.addEventListener('click', () => { const ops = approvalOps(qa.find(q => q.check_id === b.dataset.approveListed)?.items ?? []); if (ops.length) patch(ops); }));
    $('#approveAll')?.addEventListener('click', () => patch([{ op: 'approve_all_tsukkomi' }]));
    $$('input.card-text').forEach(inp => inp.addEventListener('change', () => { stale = true; patch([{ op: 'replace_card_text', target: inp.dataset.id, text: inp.value }]); }));
    $$('fluent-switch.ins-en').forEach(sw => sw.addEventListener('change', () => { stale = true; patch([{ op: 'set_insert_enabled', target: sw.dataset.id, enabled: sw.checked }]); }));
    $$('[data-approve-card]').forEach(b => b.addEventListener('click', () => patch([{ op: 'approve_card', target: b.dataset.approveCard }])));
    $('#approveCards')?.addEventListener('click', () => patch([{ op: 'approve_all_cards' }]));
    $$('[data-optimize]').forEach(b => b.addEventListener('click', () => runOptimize(b.dataset.optimize)));
    $('#optUndo')?.addEventListener('click', async () => {
      try {
        const v = await api(`/api/editplans/${epId}/qa/repair/${encodeURIComponent(lastOpt.repair_id)}/undo`, { method: 'POST' });
        plan = v.plan; qa = v.qa; planHash = v.plan_hash; approval = v.approval; finalStale = v.final_render_stale; stale = stale || v.preview_stale; lastOpt = null; draw();
      } catch (e) { $('#optMsg').innerHTML = errorBar(e); }
    });
    $$('input.telop-time').forEach(inp => inp.addEventListener('change', () => {
      const pair = $$(`input.telop-time[data-id="${CSS.escape(inp.dataset.id)}"]`), v = (edge) => Number(pair.find(x => x.dataset.edge === edge).value);
      patch([{ op: 'set_telop_time', target: inp.dataset.id, value: v('start'), value2: v('end') }]);
    }));
    $$('select.clip-tr').forEach(s => s.addEventListener('change', () => patch([{ op: 'set_clip_transition', target: s.dataset.id, value: Number(s.value) }])));
    $$('input.chapter-title').forEach(inp => inp.addEventListener('change', () => patch([{ op: 'set_chapter_title', target: inp.dataset.target, text: inp.value }])));
    $('#programName')?.addEventListener('change', (e) => patch([{ op: 'set_program_name', text: e.target.value }]));
    $('#properNouns')?.addEventListener('change', (e) => patch([{ op: 'set_proper_nouns', text: e.target.value }]));
    $$('input.sfx-gain').forEach(inp => inp.addEventListener('change', () => patch([{ op: 'set_sfx_event', target: inp.dataset.id, value: Number(inp.value) }])));
    $$('[data-sfx-del]').forEach(b => b.addEventListener('click', () => patch([{ op: 'delete_sfx_event', target: b.dataset.sfxDel }])));
    $('input.demo-title')?.addEventListener('change', (e) => patch([{ op: 'set_demo_title', text: e.target.value }]));
    $$('input.demo-step').forEach(inp => inp.addEventListener('change', () => patch([{ op: 'set_demo_step', target: inp.dataset.id, text: inp.value }])));
    $('#approveTicker')?.addEventListener('click', () => patch([{ op: 'approve_all_ticker' }]));
    $$('[data-approve-ticker]').forEach(b => b.addEventListener('click', () => patch([{ op: 'approve_ticker', target: b.dataset.approveTicker }])));
    $$('fluent-switch.tk-en').forEach(sw => sw.addEventListener('change', () => { stale = true; patch([{ op: 'set_ticker_enabled', target: sw.dataset.id, enabled: sw.checked }]); }));
    $$('input.ticker-text').forEach(inp => inp.addEventListener('change', () => { stale = true; patch([{ op: 'replace_ticker_text', target: inp.dataset.id, text: inp.value }]); }));
    $('#bgmSel')?.addEventListener('change', (e) => { patch([{ op: 'set_bgm', target: e.target.value }]); stale = true; });
    $$('select.bgm-cue-track').forEach(s => s.addEventListener('change', () => patch([{ op: 'set_bgm_cue', target: s.dataset.id, text: s.value }])));
    $$('select.bgm-trim').forEach(s => s.addEventListener('change', () => patch([{ op: 'set_bgm_trim', target: s.dataset.id, value: Number(s.value) }])));
    $('#bgmLd')?.addEventListener('change', (e) => patch([{ op: 'set_bgm_level', type: 'ld', value: Number(e.target.value) }]));
    $('#bgmGap')?.addEventListener('change', (e) => patch([{ op: 'set_bgm_level', type: 'gap', value: Number(e.target.value) }]));
    $('#sfxSw')?.addEventListener('change', (e) => { patch([{ op: 'set_sfx', enabled: e.target.checked }]); stale = true; });
    $$('[data-adj]').forEach(b => b.addEventListener('click', () => { const [edge, delta] = b.dataset.adj.split(':'); patch([{ op: 'adjust', edge, delta: Number(delta) }]); }));
    $('#repreview').addEventListener('click', async () => {
      $('#repreview').setAttribute('disabled', '');
      $('#pvMsg').innerHTML = `<div class="progress-row"><span class="caption">${trUi('m659')}</span><fluent-progress-bar id="rpBar" max="100" value="0" aria-label="${trUi('m660')}"></fluent-progress-bar><span id="rpPct" class="caption pct">0%</span></div><p class="caption" id="rpStep"></p>`;
      const tick = setInterval(async () => {
        try {
          const p = await api(`/api/editplans/${epId}/preview/progress`);
          if (!p.running || !$('#rpBar')) return;
          $('#rpBar').setAttribute('value', String(Math.round(p.progress * 100)));
          $('#rpPct').textContent = `${Math.round(p.progress * 100)}%`;
          $('#rpStep').textContent = serverText(p.step);
        } catch { }
      }, 700);
      try {
        const r = await api(`/api/editplans/${epId}/preview`, { method: 'POST' });
        clearInterval(tick); previewUrl = r.preview_url; stale = false;
        const v = await api(`/api/editplans/${epId}`);
        plan = v.plan; qa = v.qa; planHash = v.plan_hash; approval = v.approval; finalStale = v.final_render_stale; draw();
      }
      catch (e) { clearInterval(tick); $('#pvMsg').innerHTML = errorBar(e); $('#repreview').removeAttribute('disabled'); }
    });
    const approveThen = async (go) => {
      const btns = ['#approveNext', '#approveBack', '#export'].map(s => $(s)).filter(Boolean);
      btns.forEach(b => b.setAttribute('disabled', ''));
      $('#reviewActionMsg').innerHTML = '';
      try {
        // approval is bound to the current plan hash; re-approving an up-to-date approval is skipped
        if (!approval || approval.stale) {
          const r = await api(`/api/jobs/${job.id}/candidates/${encodeURIComponent(me.candidate.id)}/approval`, { method: 'PUT', body: { approved: true } });
          approval = r.approval;
        }
        await go();
      }
      catch (e) {
        if (gone()) return;
        $('#reviewActionMsg').innerHTML = errorBar(e) + (e.detail ? qaList(e.detail) : '');
        btns.forEach(b => b.removeAttribute('disabled'));
      }
    };
    $('#reviewVideoNav').addEventListener('change', (e) => {
      if (e.target.id === 'videoSel') location.hash = `#/ep/${e.target.value}`;
    });
    // re-read the queue after approving: other videos may have been approved since this screen opened
    $('#approveNext')?.addEventListener('click', () => approveThen(async () => {
      const next = nextToReview(await api(`/api/jobs/${job.id}/candidates`), epId);
      if (!gone()) location.hash = next ? `#/ep/${next.candidate.edit_plan_id}` : `#/job/${job.id}`;
    }));
    $('#approveBack')?.addEventListener('click', () => approveThen(() => { location.hash = `#/job/${job.id}`; }));
    $('#export').addEventListener('click', () => approveThen(async () => {
      const r = await api(`/api/editplans/${epId}/render`, { method: 'POST', body: { pattern_name: shownPatternNames([plan.preset.id])[plan.preset.id] ?? null } }); location.hash = `#/render/${r.render_id}`;
    }));
    if (scroll) {
      $(listSelector, main).scrollTop = scroll.listTop;
      if (window.scrollY !== scroll.pageTop) window.scrollTo(window.scrollX, scroll.pageTop);
    }
  };
  draw();
  if (analysisPending(job)) {
    let reading = false;
    const timer = setInterval(async () => {
      if (reading) return;
      reading = true;
      try {
        const current = await api(`/api/jobs/${job.id}`);
        const next = await api(`/api/jobs/${job.id}/candidates`);
        if (gone()) return;
        job = current;
        cands = next;
        // Replace only the episode navigation, not the mounted editor or video.
        for (const [selector, html] of [['#reviewVideoNav', reviewNav()], ['#reviewGeneration', generationProgress(job, cands)]]) {
          const el = $(selector);
          if (el.innerHTML !== html) el.innerHTML = html;
        }
        const button = $('#approveNext'), label = approveNextLabel();
        if (button && button.textContent !== label) button.textContent = label;
        $('#candidateRefreshError').innerHTML = '';
        if (!analysisPending(job)) clearInterval(timer);
      } catch (e) {
        if (!gone() && !$('#candidateRefreshError').hasChildNodes()) $('#candidateRefreshError').innerHTML = errorBar(e);
      } finally { reading = false; }
    }, 1000);
    cleanup = () => clearInterval(timer);
  }
  // a preview started before this page was opened (or reloaded) is still rendering on the PC: follow it to the end
  try {
    const p = await api(`/api/editplans/${epId}/preview/progress`);
    if (p.running && !gone()) $('#repreview')?.click();
  } catch { /* no progress to follow */ }
}

// ---------------- step 4: deliverables of one job (exported files only; exporting is done in step 3) ----------------
async function exportsView(jobId) {
  const gone = routeGuard();
  const j = await api(`/api/jobs/${jobId}`);
  if (gone()) return;
  if (!canOpenReview(j)) { location.hash = analysisHref(jobId); return; }
  const list = await api(`/api/jobs/${j.id}/candidates`);
  if (gone()) return;
  await saveWorkflowState(j.project_id, { step: 'exports', job_id: j.id });
  if (gone()) return;
  setSteps(3, 3, jobStepLinks(j));
  const dur = (x) => x.preview?.duration ?? x.candidate.segments.reduce((a, s) => a + s.t1 - s.t0, 0);
  main.innerHTML = `
    <div class="row" style="justify-content:space-between"><h1>${trUi('m662', [list.length])}</h1>
      <div class="row"><fluent-anchor-button href="#/job/${esc(j.id)}" appearance="subtle">${trUi('m712')}</fluent-anchor-button></div></div>
    <p class="caption">${trUi('m663')}</p>
    <div id="candidateRefreshError" aria-live="polite"></div>
    ${workProgress(j, list, true)}
    <div class="stack export-list">
      ${list.map(x => `
        <article class="card export-item" aria-label="${esc(videoName(x))}">
          <div class="row" style="justify-content:space-between;flex-wrap:wrap;gap:8px">
            <div class="stack" style="gap:2px"><b>${esc(videoName(x))}</b>
              <span class="headline">${esc(deliverableTitle(x))}</span>
              <span class="caption">${fmt(dur(x))}${x.preview_stale ? trUi('m661') : ''}</span></div>
            <div class="row"><span class="badges">${x.preview_stale ? '' : qaBadges(x.preview?.qa)}</span>
              <fluent-anchor-button data-review-link size="small" href="#/ep/${esc(x.candidate.edit_plan_id)}">${trUi('m008')}</fluent-anchor-button></div>
          </div>
          <p class="caption" data-preview-pending hidden></p>
          ${approvalBlock(x, videoName(x), true)}
          <div class="export-result" data-render=""></div>
        </article>`).join('')}
    </div>`;
  wireApprovals(j, list, true);
}

// ---------------- actual exported files (shared by the list and the single-export screen) ----------------
async function copySnippet(text, button, feedback, field) {
  button.disabled = true;
  try {
    await navigator.clipboard.writeText(text);
    feedback.innerHTML = info(trUi('m664'), 'success');
  } catch {
    if (field) { field.focus(); field.select(); }
    feedback.innerHTML = info(trUi('m665'), 'warning');
  } finally { button.disabled = false; }
}

async function exportArtifacts(renderId, box) {
  box.innerHTML = `<p class="caption" role="status">${trUi('m666')}</p>`;
  const base = `/api/renders/${encodeURIComponent(renderId)}`;
  let result;
  try { result = await api(`${base}/artifacts`); }
  catch (e) {
    if (!box.isConnected) return;
    box.innerHTML = `${errorBar(e)}<fluent-button class="artifact-retry">${trUi('m667')}</fluent-button>`;
    $('.artifact-retry', box).addEventListener('click', () => exportArtifacts(renderId, box));
    return;
  }
  if (!box.isConnected) return;
  const names = { mp4: trUi('m668'), srt: trUi('m669'), ass: trUi('m670'), editplan: trUi('m671'), metadata: trUi('m672'), post: trUi('m673'),
    youtube: trUi('m700'), engage: trUi('m702'), engage_image: trUi('engageImage.artifact'), engage_image_prompt: trUi('engageImage.prompt') };
  const fileUrl = key => `${base}/files/${encodeURIComponent(key)}${key === 'engage_image' ? `?v=${Date.now()}` : ''}`;
  box.innerHTML = `
    <div class="grid artifact-layout">
      <section class="stack artifact-video">
        <div class="row"><h3>${trUi('m681')}</h3>${safeToggle()}</div>
        <p class="caption">${trUi('m682')}</p>
        ${result.available ? phone(`/api/media/${encodeURIComponent(renderId)}`) : info(trUi('m674'), 'warning')}
        <div class="video-feedback" role="status"></div>
        <label class="stack">${trUi('m683')}
          <textarea class="artifact-path" rows="3" readonly aria-label="${trUi('m683')}">${esc(result.path)}</textarea></label>
        <div class="row"><fluent-button class="path-copy">${trUi('m684')}</fluent-button>
          <fluent-button class="folder-open" appearance="primary" ${result.available ? '' : 'disabled'}>${trUi('m685')}</fluent-button></div>
        <div class="artifact-feedback" role="status"></div>
      </section>
      <section class="stack artifact-post"><h3>${trUi('m686')}</h3>
        <div class="post-body stack"></div>
      </section>
    </div>
    <details class="artifact-files"><summary>${trUi('m687', [result.files.length])}</summary>
      <div class="stack">${result.files.map(f => `
        <section class="artifact-file stack" data-key="${esc(f.key)}">
          <div class="row"><b>${esc(names[f.key] ?? (f.key.startsWith('thumb') ? trUi('m675', [f.key.slice(5)]) : f.key))}</b>
            ${f.available ? `<a href="${fileUrl(f.key)}" target="_blank" rel="noopener">${trUi('m676')}</a><a href="${fileUrl(f.key)}" download="${esc(f.path.split(/[\\/]/).pop())}">${trUi('m277')}</a>` : `<span class="fail">${trUi('m677')}</span>`}</div>
          <code class="artifact-file-path">${esc(f.path)}</code>
          ${!f.available ? '' : f.preview_type === 'image' ? `<a href="${fileUrl(f.key)}" target="_blank" rel="noopener"><img class="artifact-image" src="${fileUrl(f.key)}" loading="lazy" alt="${esc(names[f.key] ?? f.key)}"></a><div class="image-feedback" role="status"></div>`
            : f.preview_type === 'text' ? `<details class="text-preview"><summary>${trUi('m678')}</summary><div class="preview-body"></div></details>`
            : f.preview_type === 'video' ? `<p class="caption">${trUi('m679')}</p>` : `<p class="caption">${trUi('m680')}</p>`}
        </section>`).join('')}</div>
    </details>`;
  const feedback = $('.artifact-feedback', box), path = $('.artifact-path', box);
  $('.path-copy', box).addEventListener('click', e => copySnippet(path.value, e.currentTarget, feedback, path));
  $('.folder-open', box).addEventListener('click', async e => {
    const button = e.currentTarget;
    button.disabled = true;
    try {
      await api(`${base}/open-folder`, { method: 'POST' });
      if (box.isConnected) feedback.innerHTML = info(trUi('m688'), 'success');
    } catch (err) { if (box.isConnected) feedback.innerHTML = errorBar(err); }
    finally { button.disabled = false; }
  });
  const video = $('video', box);
  if (video) { video.classList.add('final-video'); video.setAttribute('aria-label', trUi('m689')); }
  wireSafeToggle(box);
  video?.addEventListener('error', () => {
    if (!video.isConnected) return;
    $('.video-feedback', box).innerHTML = info(trUi('m690'), 'warning');
  });
  $$('.artifact-image', box).forEach(img => img.addEventListener('error', () => {
    if (!img.isConnected) return;
    $('.image-feedback', img.closest('.artifact-file')).innerHTML = info(trUi('m691'), 'warning');
  }));
  $$('.text-preview', box).forEach(details => details.addEventListener('toggle', async () => {
    if (!details.open || details.dataset.loaded) return;
    details.dataset.loaded = 'true';
    const body = $('.preview-body', details);
    body.textContent = trUi('m692');
    try {
      const preview = await api(`${fileUrl(details.closest('.artifact-file').dataset.key)}/preview`);
      if (!body.isConnected) return;
      body.innerHTML = `<pre class="artifact-text"></pre>${preview.truncated ? info(trUi('m693')) : ''}`;
      $('pre', body).textContent = preview.text;
    } catch (err) {
      if (!body.isConnected) return;
      body.innerHTML = errorBar(err);
      delete details.dataset.loaded;
    }
  }));
  const postBody = $('.post-body', box);
  const loadPost = (regenerate = false) => postPanel(renderId, postBody, regenerate, () => exportArtifacts(renderId, box));
  if (result.files.some(f => f.key === 'post' && f.available)) loadPost();
  else {
    postBody.innerHTML = `<p class="caption">${trUi('m694')}</p><fluent-button class="post-create">${trUi('m695')}</fluent-button>`;
    $('.post-create', postBody).addEventListener('click', () => loadPost(true));
  }
  const reload = document.createElement('fluent-button');
  reload.textContent = trUi('m667');
  reload.className = 'artifact-reload';
  reload.addEventListener('click', () => exportArtifacts(renderId, box));
  box.append(reload);
}

// ---------------- posting texts (YouTube / Viva Engage / chapters) ----------------
async function postPanel(renderId, box, regenerate = false, onRegenerated = null) {
  box.innerHTML = `<p class="caption" role="status">${trUi('m696')}</p>`;
  let k;
  try { k = await api(`/api/renders/${renderId}/post`, regenerate ? { method: 'POST' } : {}); }
  catch (e) { if (box.isConnected) box.innerHTML = errorBar(e); return; }
  if (!box.isConnected) return;
  if (regenerate && onRegenerated) { await onRegenerated(); return; }
  const block = (key, title, text, limit, hint) => `
    <div class="stack post-block" style="gap:4px">
      <div class="row" style="justify-content:space-between;flex-wrap:wrap;gap:8px">
        <h3 style="margin:0">${esc(title)}</h3>
        <div class="row"><span class="caption post-count" data-limit="${limit ?? ''}"></span>
          <fluent-button class="post-copy" data-key="${key}" size="small" appearance="primary">${trUi('m697')}</fluent-button></div></div>
      ${hint ? `<p class="caption" style="margin:0">${esc(hint)}</p>` : ''}
      <textarea class="post-text" data-key="${key}" rows="${Math.min(12, Math.max(4, text.split('\n').length + 1))}" aria-label="${esc(title)}" readonly spellcheck="false" style="width:100%;box-sizing:border-box;font:inherit;resize:vertical">${esc(text)}</textarea>
      <div class="post-feedback" role="status"></div>
    </div>`;
  box.innerHTML = `
    <p class="caption">${trUi('m707', [k.source === 'ai' ? trUi('m698') : trUi('m699')])}</p>
    ${(k.notes ?? []).length ? `<fluent-message-bar intent="warning" layout="multiline"><ul class="notes" style="margin:0">${k.notes.map(n => `<li>${esc(serverText(n))}</li>`).join('')}</ul></fluent-message-bar>` : ''}
    ${block('youtube', trUi('m700'), k.youtube, 5000, trUi('m701'))}
    ${block('engage', trUi('m702'), k.engage, 10000, trUi('m703'))}
    ${k.chapters ? block('chapters', trUi('m704'), k.chapters, null, trUi('m705')) : `<p class="caption">${trUi('m706')}</p>`}
    <div class="row"><fluent-button class="post-again" appearance="subtle">${trUi('m708')}</fluent-button>
      <a href="/api/renders/${encodeURIComponent(renderId)}/files/post" target="_blank" rel="noopener">${trUi('m709')}</a></div>`;
  const count = (ta) => {
    const c = ta.closest('.post-block').querySelector('.post-count'), lim = Number(c.dataset.limit);
    c.textContent = trUi('m710', [formatNumber(ta.value.length), lim ? ` / ${formatNumber(lim)}` : '']);
    c.style.color = lim && ta.value.length > lim ? 'var(--colorPaletteRedForeground1, #c50f1f)' : '';
  };
  $$('.post-text', box).forEach(count);
  $$('.post-copy', box).forEach(b => b.addEventListener('click', async () => {
    const ta = $(`.post-text[data-key="${b.dataset.key}"]`, box);
    await copySnippet(ta.value, b, $('.post-feedback', ta.closest('.post-block')), ta);
  }));
  $('.post-again', box).addEventListener('click', () => {
    box.innerHTML = `<p class="caption" aria-live="polite">${trUi('m711')}</p>`;
    postPanel(renderId, box, true, onRegenerated);
  });
}

// ---------------- export ----------------
async function exportView(renderId) {
  const gone = routeGuard();
  setSteps(3);
  let timer = null, finished = false, workflowSaved = false;
  const stop = () => { finished = true; clearInterval(timer); };
  cleanup = stop;
  const deliverablesLink = jobId => jobId ? `<fluent-anchor-button href="#/job/${esc(jobId)}/exports" appearance="subtle">${trUi('m713')}</fluent-anchor-button>` : '';
  const poll = async () => {
    const s = await api(`/api/renders/${renderId}`);
    if (finished || gone()) return;   // an earlier poll already showed the result; re-rendering would wipe the post texts
    if (!workflowSaved && s.project_id) {
      await saveWorkflowState(s.project_id, { step: 'render', edit_plan_id: s.editplan_id, render_id: renderId });
      if (finished || gone()) return;
      workflowSaved = true;
      if (s.state !== 'done') {
        const links = { 0: `#/p/${s.project_id}/settings` };
        if (s.job_id) links[1] = analysisHref(s.job_id);
        if (s.editplan_id) links[2] = `#/ep/${s.editplan_id}`;
        setSteps(3, 3, withStepCtx(links, s.project_id, s.job_id));
      }
    }
    if (s.state === 'done') {
      stop();
      const r = s.render;
      const hard = r.qa.filter(q => q.check_id.startsWith('H-'));
      const jobId = s.job_id;
      setSteps(3, 4, withStepCtx({ 0: `#/p/${s.project_id}/settings`, 2: `#/ep/${s.editplan_id}`, ...(jobId ? { 1: analysisHref(jobId) } : {}) }, s.project_id, jobId));
      main.innerHTML = `
        <div class="row" style="justify-content:space-between"><h1>${trUi('m715')}</h1><div class="row">${jobId ? `<fluent-anchor-button href="#/job/${esc(jobId)}" appearance="subtle">${trUi('m712')}</fluent-anchor-button>` : ''}${deliverablesLink(jobId)}</div></div>
        ${info(trUi('m714', [hard.filter(q => q.status === 'pass').length, hard.length]), 'success')}
        <section class="card stack artifact-body"></section>
        <section class="card stack"><h2>${trUi('m716')}</h2>${qaList(r.qa)}</section>`;
      exportArtifacts(renderId, $('.artifact-body'));
    } else if (s.state === 'cancelled') {
      stop();
      main.innerHTML = `<h1>${trUi('m717')}</h1>${info(serverText(s.message ?? trUi('m717')))}
        <fluent-anchor-button href="#/ep/${esc(s.editplan_id)}" style="margin-top:12px">${trUi('m718')}</fluent-anchor-button> ${deliverablesLink(s.job_id)}`;
    } else if (s.state === 'stale') {
      stop();
      main.innerHTML = `<h1>${trUi('m720')}</h1>${info(trUi('m719'), 'warning')}
        <fluent-anchor-button href="#/ep/${esc(s.editplan_id)}">${trUi('m718')}</fluent-anchor-button> ${deliverablesLink(s.job_id)}`;
    } else if (s.state === 'failed') {
      stop();
      main.innerHTML = `<h1>${trUi('m721')}</h1>${errorBar({ message: s.message, code: s.error_code })}${s.failures ? `<section class="card">${qaList(s.failures)}</section>` : ''}
        <fluent-anchor-button href="#/ep/${esc(s.editplan_id)}" style="margin-top:12px">${trUi('m718')}</fluent-anchor-button> ${deliverablesLink(s.job_id)}`;
    } else {
      if (!$('#expBar')) {
        main.innerHTML = `<div class="row" style="justify-content:space-between"><h1>${trUi('m722')}</h1>${deliverablesLink(s.job_id)}</div><section class="card"><p id="expMsg" aria-live="polite"></p>
          <div class="progress-row" id="expRow"><span class="caption">${trUi('m404')}</span><fluent-progress-bar id="expBar" max="100" aria-label="${trUi('m723')}"></fluent-progress-bar><span id="expPct" class="caption pct"></span></div>
          <p class="caption" id="expStep"></p>
          <div class="act-ctl" id="expCtl"></div><div id="expCtlMsg" class="caption act-msg" role="status"></div>
          <p class="caption">${trUi('m724')}</p></section>`;
        wireJobControls($('#expCtl'), {
          kind: 'export', target: renderId, confirmText: () => trUi('act.confirmExport'),
          onDone: () => { $('#expCtlMsg').textContent = ''; poll().catch(() => { }); },
          onError: e => { $('#expCtlMsg').textContent = errorMessage(e); },
        });
      }
      const paused = s.state === 'paused';
      $('#expMsg').textContent = paused ? trUi('act.exportPausedHere') : jobMessage(s);
      $('#expRow').hidden = paused;
      const bar = $('#expBar');
      if (typeof s.progress === 'number') { bar.setAttribute('value', String(Math.round(s.progress * 100))); $('#expPct').textContent = `${Math.round(s.progress * 100)}%`; }
      else { bar.removeAttribute('value'); $('#expPct').textContent = ''; }
      $('#expStep').textContent = s.step ? trUi('m491', [serverText(s.step)]) : '';
      const ctl = $('#expCtl'), acts = paused ? ['resume', 'cancel'] : ['pause', 'cancel'], sig = acts.join(',');
      if (ctl.dataset.sig !== sig && ctl.dataset.confirm !== '1') {
        const hadFocus = ctl.contains(document.activeElement);
        ctl.dataset.sig = sig;
        ctl.innerHTML = jobControlsHtml(acts, trUi('act.k.export'));
        if (hadFocus) ctl.querySelector('button')?.focus();
      }
    }
  };
  await poll();
  if (!finished && !gone()) timer = setInterval(() => poll().catch(e => {
    if (!finished && !gone()) { stop(); main.innerHTML = errorBar(e); }
  }), 1000);
}

applyShell();
const themeToggle = $('#theme-toggle');
const syncThemeToggle = () => {
  themeToggle.setAttribute('aria-checked', String(document.documentElement.dataset.uiTheme === 'dark'));
};
syncThemeToggle();
themeToggle.addEventListener('click', () => {
  const theme = document.documentElement.dataset.uiTheme === 'dark' ? 'light' : 'dark';
  document.documentElement.dataset.uiTheme = theme;
  try { localStorage.setItem('vc.uiTheme', theme); } catch { /* The selected theme remains active until the page closes. */ }
  syncThemeToggle();
});
const languageButtons = $$('#ui-language [data-language]');
languageButtons.forEach(button => { button.setAttribute('aria-checked', String(button.dataset.language === getLanguage())); });
const syncLanguageGroup = radioGroup(languageButtons, async selector => {
  if (selector.dataset.language === getLanguage()) return;
  languageButtons.forEach(button => { button.disabled = true; });
  const hash = location.hash;
  try {
    if (await flushLocaleWrites() === false) return;
    await workflowSaveChain.catch(() => {});
    const drafts = $$('input, textarea, select, fluent-text-input', main).filter(el => el.id || el.dataset.id || el.dataset.properField).map(el => ({
      id: el.id, dataId: el.dataset.id, field: el.dataset.properField, index: el.dataset.properIndex,
      className: el.className, value: el.value,
    }));
    const titleEditing = $('#title-edit') && !$('#title-edit').hidden;
    const expanders = $$('details[id]', main).map(el => ({ id: el.id, open: el.open }));
    const projectId = hash.match(/^#\/p\/([\w-]+)/)?.[1];
    if (projectId) {
      const properNouns = $$('#properNounRows fieldset').map(row => {
        const get = name => $(`[data-proper-field="${name}"]`, row)?.value ?? '';
        return { type: get('type'), display_text: get('display_text'), reading: get('reading'), variants: get('variants').split(/[,、，\n]/).map(s => s.trim()).filter(Boolean) };
      });
      localeDraft = { projectId, properNouns };
    }
    setLanguage(selector.dataset.language);
    languageButtons.forEach(button => { button.setAttribute('aria-checked', String(button === selector)); });
    applyShell();
    refreshProvider();
    refreshActivity();
    if (location.hash !== hash) return;
    await router();
    if (location.hash !== hash) return;
    for (const draft of drafts) {
      const el = draft.id ? document.getElementById(draft.id) : draft.field
        ? $(`[data-proper-index="${draft.index}"][data-proper-field="${draft.field}"]`, main)
        : $$('[data-id]', main).find(el => el.dataset.id === draft.dataId && el.className === draft.className);
      if (el && draft.value !== undefined) el.value = draft.value;
    }
    if (titleEditing && $('#title-edit')) { $('#title-edit').hidden = false; $('#title-view').hidden = true; }
    for (const expander of expanders) {
      const el = document.getElementById(expander.id);
      if (el) el.open = expander.open;
    }
  } catch (err) { main.insertAdjacentHTML('afterbegin', errorBar(err)); }
  finally {
    languageButtons.forEach(button => {
      button.setAttribute('aria-checked', String(button.dataset.language === getLanguage()));
      button.disabled = false;
    });
    syncLanguageGroup();
    languageButtons.find(button => button.dataset.language === getLanguage())?.focus();
  }
});
refreshProvider();
startActivity(refreshStepsOnActivity);
initTips();
// First launch: introduce the screens once (the settings screen can switch this off or replay it).
const tourPrepare = async () => {
  $('#settings-dialog').hide?.();
  if (location.hash && location.hash !== '#/') { location.hash = '#/'; await router(); }
};
router().then(() => { if (shouldAutoStartTour()) startTour({ prepare: tourPrepare }); });

