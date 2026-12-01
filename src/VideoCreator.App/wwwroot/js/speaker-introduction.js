import { trUi } from './i18n.js';

export function wireSpeakerIntroduction(root, { value, assets, esc, onChange, landscape }) {
  let selected = 0, image = null, frameRequest = 0, drag = null;
  const videos = assets.filter(a => a.media.width > 0 && a.media.height > 0);
  const $ = selector => root.querySelector(selector);
  const labels = () => ({ x: trUi('speaker.x'), y: trUi('speaker.y'), width: trUi('speaker.width'), height: trUi('speaker.height') });
  function draw() {
    const canvas = $('canvas');
    if (!canvas || !image) return;
    const ctx = canvas.getContext('2d');
    canvas.width = image.naturalWidth; canvas.height = image.naturalHeight;
    ctx.drawImage(image, 0, 0);
    ctx.lineWidth = 2;
    value.people.forEach((p, index) => {
      ctx.strokeStyle = index === selected ? '#ffcc00' : '#00cfff';
      ctx.strokeRect(p.x * canvas.width, p.y * canvas.height, p.width * canvas.width, p.height * canvas.height);
      ctx.fillStyle = '#172434'; ctx.fillRect(p.x * canvas.width, p.y * canvas.height, 24, 22);
      ctx.fillStyle = '#fff'; ctx.font = 'bold 16px sans-serif'; ctx.fillText(String(index + 1), p.x * canvas.width + 5, p.y * canvas.height + 17);
    });
    const crop = $('#speakerCrop'), p = value.people[selected];
    if (!p) { crop.hidden = true; return; }
    crop.hidden = false;
    crop.width = landscape() ? 640 : 360; crop.height = landscape() ? 360 : 640;
    const c = crop.getContext('2d'), sw = p.width * image.naturalWidth, sh = p.height * image.naturalHeight;
    if (!(sw > 0 && sh > 0)) return;
    const scale = Math.min(crop.width / sw, crop.height / sh);
    c.fillStyle = '#202020'; c.fillRect(0, 0, crop.width, crop.height);
    c.drawImage(image, p.x * image.naturalWidth, p.y * image.naturalHeight, sw, sh,
      (crop.width - sw * scale) / 2, (crop.height - sh * scale) / 2, sw * scale, sh * scale);
    c.fillStyle = '#2c3440'; c.fillRect(crop.width * .055, crop.height * .73, crop.width * .85, crop.height * .17);
    c.fillStyle = '#fff'; c.font = `bold ${crop.width * .035}px sans-serif`;
    c.fillText(p.name, crop.width * .075, crop.height * .79, crop.width * .8);
    c.font = `${crop.width * .027}px sans-serif`;
    c.fillText(p.title, crop.width * .075, crop.height * .86, crop.width * .8);
  }
  function loadFrame() {
    const revision = ++frameRequest;
    image = null;
    $('canvas')?.getContext('2d').clearRect(0, 0, $('canvas').width, $('canvas').height);
    if ($('#speakerCrop')) $('#speakerCrop').hidden = true;
    if (!value.enabled || !value.asset_id) return;
    $('#speakerFrameMsg').textContent = trUi('speaker.loading');
    const next = new Image();
    next.onload = () => {
      if (revision !== frameRequest || !root.isConnected) return;
      image = next; $('#speakerFrameMsg').textContent = ''; draw();
    };
    next.onerror = () => {
      if (revision === frameRequest && root.isConnected) $('#speakerFrameMsg').textContent = trUi('speaker.frameError');
    };
    next.src = `/api/assets/${encodeURIComponent(value.asset_id)}/frame?t=${encodeURIComponent(value.source_t)}&original=true`;
  }
  function render() {
    root.innerHTML = `<label><input id="speakerEnabled" type="checkbox" ${value.enabled ? 'checked' : ''}> ${trUi('speaker.title')}</label>
      <div id="speakerFields" class="stack" ${value.enabled ? '' : 'hidden'}>
        <p class="caption">${trUi('speaker.help')}</p>
        <label>${trUi('speaker.source')} <select id="speakerSource" class="native"><option value="">${trUi('speaker.choose')}</option>${videos.map(a => `<option value="${esc(a.id)}" ${value.asset_id === a.id ? 'selected' : ''}>${esc(a.path.split(/[\\/]/).pop())}</option>`).join('')}</select></label>
        <div class="row"><label>${trUi('speaker.time')} <input id="speakerTime" class="native" type="number" min="0" step="0.1" value="${esc(value.source_t)}"></label>
        <label>${trUi('speaker.duration')} <input id="speakerDuration" class="native" type="number" min="2" max="10" step="0.1" value="${esc(value.duration)}"></label></div>
        <button id="speakerFrame" type="button" class="native">${trUi('speaker.refresh')}</button>
        <p id="speakerFrameMsg" class="caption" role="status"></p>
        <canvas id="speakerSourceFrame" aria-label="${trUi('speaker.frame')}" style="width:100%;height:auto;touch-action:none"></canvas>
        <p class="caption">${trUi('speaker.previewHelp')}</p>
        <p class="caption">${trUi('speaker.drag')}</p>
        <canvas id="speakerCrop" aria-label="${trUi('speaker.preview')}" style="width:100%;max-height:360px;object-fit:contain" hidden></canvas>
        <div class="stack">${value.people.map((p, i) => `<fieldset class="stack" style="min-width:0" data-person="${i}"><legend>${trUi('speaker.person', [i + 1])}</legend>
          <label>${trUi('speaker.name')} <input class="native" style="width:100%" data-key="name" maxlength="40" value="${esc(p.name)}"></label>
          <label>${trUi('speaker.role')} <input class="native" style="width:100%" data-key="title" maxlength="100" value="${esc(p.title)}"></label>
          <div class="row">${Object.entries(labels()).map(([key, label]) => `<label>${label}<input class="native" type="number" data-key="${key}" min="0" max="100" step="0.1" style="width:80px" value="${Number((p[key] * 100).toFixed(3))}"></label>`).join('')}</div>
          <div class="row"><button class="native" type="button" data-preview="${i}">${trUi('speaker.preview')}</button><button class="native" type="button" data-remove="${i}">${trUi('speaker.remove')}</button></div>
        </fieldset>`).join('')}</div>
        <button class="native" type="button" id="speakerAdd" ${value.people.length >= 32 ? 'disabled' : ''}>${trUi('speaker.add')}</button>
      </div>`;
    loadFrame();
  }
  root.addEventListener('change', event => {
    const input = event.target;
    if (input.id === 'speakerEnabled') { value.enabled = input.checked; render(); }
    else if (input.id === 'speakerSource') { value.asset_id = input.value; loadFrame(); }
    else if (input.id === 'speakerTime') { value.source_t = Number(input.value); loadFrame(); }
    else if (input.id === 'speakerDuration') value.duration = Number(input.value);
    else if (input.dataset.key) {
      selected = Number(input.closest('[data-person]').dataset.person);
      value.people[selected][input.dataset.key] = input.type === 'number' ? Number(input.value) / 100 : input.value;
      draw();
    } else return;
    onChange();
  });
  root.addEventListener('click', event => {
    const button = event.target.closest('button');
    if (!button) return;
    if (button.id === 'speakerFrame') loadFrame();
    else if (button.dataset.preview !== undefined) { selected = Number(button.dataset.preview); draw(); }
    else if (button.dataset.remove !== undefined) {
      value.people.splice(Number(button.dataset.remove), 1); selected = Math.max(0, selected - 1); render(); onChange();
    } else if (button.id === 'speakerAdd' && value.people.length < 32) {
      const last = value.people.at(-1), x = last ? Math.min(.95, last.x + last.width) : 0;
      value.people.push({ name: '', title: '', x, y: 0, width: Math.min(.5, 1 - x), height: 1 });
      selected = value.people.length - 1; render(); onChange();
    }
  });
  root.addEventListener('focusin', event => {
    const row = event.target.closest('[data-person]');
    if (row) { selected = Number(row.dataset.person); draw(); }
  });
  const point = event => {
    const box = $('#speakerSourceFrame').getBoundingClientRect();
    return { x: Math.max(0, Math.min(1, (event.clientX - box.left) / box.width)),
      y: Math.max(0, Math.min(1, (event.clientY - box.top) / box.height)) };
  };
  root.addEventListener('pointerdown', event => {
    if (event.target.id !== 'speakerSourceFrame' || !image || !value.people[selected] || event.button !== 0) return;
    drag = point(event); event.target.setPointerCapture(event.pointerId);
  });
  root.addEventListener('pointerup', event => {
    if (!drag) return;
    const end = point(event), start = drag; drag = null;
    const width = Math.abs(end.x - start.x), height = Math.abs(end.y - start.y);
    if (width < .01 || height < .01) return;
    Object.assign(value.people[selected], { x: Math.min(start.x, end.x), y: Math.min(start.y, end.y), width, height });
    for (const key of Object.keys(labels())) root.querySelector(`[data-person="${selected}"] [data-key="${key}"]`).value = Number((value.people[selected][key] * 100).toFixed(3));
    draw(); onChange();
  });
  root.addEventListener('pointermove', event => {
    if (!drag) return;
    draw();
    const canvas = $('#speakerSourceFrame'), end = point(event), c = canvas.getContext('2d');
    c.strokeStyle = '#ffcc00'; c.setLineDash([5, 3]);
    c.strokeRect(drag.x * canvas.width, drag.y * canvas.height, (end.x - drag.x) * canvas.width, (end.y - drag.y) * canvas.height);
    c.setLineDash([]);
  });
  root.addEventListener('pointercancel', () => { drag = null; });
  render();
}
