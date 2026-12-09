// What the app is still doing (generation, exports, previews, analysis), shown in the header on every page. The work runs on the
// PC, not in this page: it goes on after the tab is closed, and a page opened later picks it up here (one SSE for everything).
import { trUi } from './i18n.js';
import { serverText } from './server-i18n.js';

const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
let last = { busy: 0, items: [] };
let source = null;

const kindLabel = kind => ({
  job: trUi('act.k.job'), export: trUi('act.k.export'), 'export-queued': trUi('act.k.exportQueued'), preview: trUi('act.k.preview'),
  'qa-repair': trUi('act.k.qaRepair'), optimize: trUi('act.k.optimize'), 'pip-scenes': trUi('act.k.pipScenes'), deck: trUi('act.k.deck'),
  'scene-cards': trUi('act.k.sceneCards'), post: trUi('act.k.post'), bgm: trUi('act.k.bgm'), asset: trUi('act.k.asset'),
  'body-trim': trUi('act.k.bodyTrim'), 'projects-dir': trUi('act.k.projectsDir'), brandkit: trUi('act.k.brandkit'),
}[kind] ?? trUi('act.k.other'));

function render() {
  const box = document.getElementById('activity');
  if (!box) return;
  box.hidden = last.busy === 0;
  if (last.busy === 0) { box.open = false; return; }
  box.querySelector('summary').textContent = trUi('act.busy', [last.busy]);
  box.querySelector('ul').innerHTML = last.items.map(i => {
    const pct = typeof i.progress === 'number' ? ` ${Math.round(i.progress * 100)}%` : '';
    const step = i.step ? `<span class="caption">${esc(serverText(i.step))}</span>` : '';
    const name = i.project_id ? `<a href="#/p/${encodeURIComponent(i.project_id)}">${esc(kindLabel(i.kind))}</a>` : esc(kindLabel(i.kind));
    return `<li data-kind="${esc(i.kind)}">${name}<span class="pct">${pct}</span>${step}</li>`;
  }).join('');
}

/** Redraws the labels in the current display language. */
export function refreshActivity() { render(); }

/** Opens the activity stream; EventSource reconnects by itself while the app restarts. */
export function startActivity() {
  if (source || typeof EventSource === 'undefined') return;
  source = new EventSource('/api/activity/events');
  source.onmessage = e => {
    try { last = JSON.parse(e.data); } catch { return; }
    render();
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
