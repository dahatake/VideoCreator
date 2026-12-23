import { trUi } from './i18n.js';

export function wireSpeakerIntroduction(root, { value, assets, esc, onChange, landscape, api, errorMessage }) {
  let selected = 0, image = null, frameRequest = 0, drag = null;
  let search = null, candidate = null, autoTimer = null, seekTimer = null, detecting = null;
  const videos = assets.filter(a => a.media.width > 0 && a.media.height > 0);
  const group = root.closest('[data-group="speaker"]');
  const $ = selector => root.querySelector(selector);
  const available = () => !root.closest('[inert]');
  let wasAvailable = available();
  const labels = () => ({ x: trUi('speaker.x'), y: trUi('speaker.y'), width: trUi('speaker.width'), height: trUi('speaker.height') });
  const originalMedia = () => {
    const asset = videos.find(a => a.id === value.asset_id);
    return asset?.meeting_view?.original_media ?? asset?.audio_repair?.original_media ?? asset?.media;
  };
  const maxStart = () => {
    const media = originalMedia();
    return media && Number.isFinite(media.duration) && Number.isFinite(value.duration) &&
      value.duration >= 2 && value.duration <= 10 && media.duration >= value.duration
      ? Math.floor((media.duration - value.duration) * 1000) / 1000 : null;
  };
  const validRegion = p => {
    const media = originalMedia();
    return media && p && [p.x, p.y, p.width, p.height].every(Number.isFinite) &&
      p.x >= 0 && p.y >= 0 && p.width > 0 && p.height > 0 && p.x + p.width <= 1.000001 &&
      p.y + p.height <= 1.000001 && p.width * media.width >= 2 && p.height * media.height >= 2;
  };
  const canSearch = () => value.enabled && maxStart() !== null && value.people.length > 0 && value.people.length <= 32 &&
    value.people.every(validRegion);
  const canDetect = () => value.enabled && maxStart() !== null && value.source_t >= 0 && value.source_t <= maxStart() &&
    $('#speakerTime')?.getAttribute('aria-invalid') !== 'true';
  const frameUrl = t => `/api/assets/${encodeURIComponent(value.asset_id)}/frame?t=${encodeURIComponent(t)}&original=true`;
  const searchSignature = () => JSON.stringify([value.asset_id, value.duration, value.source_t,
    value.people.map(p => [p.x, p.y, p.width, p.height])]);

  function syncControls() {
    const max = maxStart(), seek = $('#speakerSeek'), find = $('#speakerFind'), detect = $('#speakerDetect');
    if (seek) {
      seek.disabled = max === null;
      seek.max = max ?? 0;
      seek.value = max === null || !Number.isFinite(value.source_t) ? 0 : Math.max(0, Math.min(max, value.source_t));
    }
    for (const id of ['#speakerEarlier', '#speakerLater']) if ($(id)) $(id).disabled = max === null;
    if ($('#speakerDetectPeople')) $('#speakerDetectPeople').disabled = !!detecting || !value.enabled || max === null;
    if (find) {
      find.disabled = (!search || search.frameOnly) && !canSearch();
      find.textContent = search && !search.frameOnly ? trUi('speaker.cancelSearch') : trUi('speaker.findScene');
    }
    if (detect) {
      detect.disabled = !search?.frameOnly && !canDetect();
      detect.textContent = search?.frameOnly ? trUi('speaker.cancelSearch') : trUi('speaker.detectRegions');
    }
  }
  function cancelSearch() {
    clearTimeout(autoTimer); autoTimer = null;
    if (search) { const active = search; search = null; active.controller.abort(); }
    candidate = null;
    if ($('#speakerSuggestion')) $('#speakerSuggestion').hidden = true;
    for (const id of ['#speakerSearchMsg', '#speakerRegionMsg']) if ($(id)) $(id).textContent = '';
    syncControls();
  }
  function scheduleAutoSearch() {
    clearTimeout(autoTimer);
    if (!root.isConnected || !available() || group && !group.open || value.source_t !== 0 || !canSearch()) return;
    autoTimer = setTimeout(() => {
      autoTimer = null;
      if (root.isConnected && available() && (!group || group.open) && value.source_t === 0 && canSearch()) findScene();
    }, 300);
  }
  function applyRegions(regions) {
    if (!Array.isArray(regions) || !regions.every((p, i) => validRegion(p) &&
      (i === 0 || p.x + p.width / 2 > regions[i - 1].x + regions[i - 1].width / 2))) {
      throw new Error(trUi('speaker.invalidRegionsResponse'));
    }
    const count = value.people.length;
    const status = $('#speakerRegionMsg');
    if (!regions.length) status.textContent = trUi('speaker.noRegions');
    else if (regions.length > 32 || (count > 0 && count !== regions.length)) {
      status.textContent = trUi('speaker.regionCountMismatch', [regions.length, count]);
    } else {
      value.people = regions.map(({ x, y, width, height }, i) => ({
        name: value.people[i]?.name ?? '', title: value.people[i]?.title ?? '', x, y, width, height,
      }));
      render(false);
      $('#speakerRegionMsg').textContent = trUi('speaker.regionsApplied', [regions.length]);
      $('#speakerDetect').focus();
      onChange();
    }
  }
  async function findScene(frameOnly = false) {
    cancelSearch();
    if (!available() || !(frameOnly ? canDetect() : canSearch())) return;
    const active = { controller: new AbortController(), timedOut: false, frameOnly };
    const signature = searchSignature();
    const status = $(frameOnly ? '#speakerRegionMsg' : '#speakerSearchMsg');
    search = active;
    syncControls();
    status.textContent = frameOnly ? trUi('speaker.detectingRegions') : trUi('speaker.searching');
    const timeout = setTimeout(() => { active.timedOut = true; active.controller.abort(); }, 90000);
    const detached = setInterval(() => { if (!root.isConnected) active.controller.abort(); }, 500);
    try {
      const assetUrl = `/api/assets/${encodeURIComponent(value.asset_id)}`;
      const signal = active.controller.signal;
      const result = frameOnly
        ? await api(`${assetUrl}/speaker-regions?t=${encodeURIComponent(value.source_t)}`, { signal })
        : await api(`${assetUrl}/speaker-scene`, {
          method: 'POST', signal,
          body: { duration: value.duration, regions: value.people.map(({ x, y, width, height }) => ({ x, y, width, height })) },
        });
      if (search !== active || !root.isConnected || signature !== searchSignature()) return;
      if (frameOnly) {
        applyRegions(result?.regions);
      } else if (result?.time === null) {
        status.textContent = trUi('speaker.noScene');
      } else if (!Number.isFinite(result?.time) || result.time < 0 || result.time > maxStart()) {
        throw new Error(trUi('speaker.invalidSceneResponse'));
      } else if (result.time === value.source_t) {
        status.textContent = trUi('speaker.currentScene');
      } else {
        candidate = { time: result.time, signature };
        status.textContent = trUi('speaker.sceneCandidate', [result.time]);
        const preview = $('#speakerSuggestionFrame'), use = $('#speakerUseScene');
        use.disabled = true;
        preview.onload = () => { if (candidate?.signature === signature && root.isConnected) use.disabled = false; };
        preview.onerror = () => {
          if (candidate?.signature === signature && root.isConnected) {
            use.disabled = true;
            status.textContent = trUi('speaker.sceneImageError');
          }
        };
        preview.src = frameUrl(result.time);
        $('#speakerSuggestion').hidden = false;
      }
    } catch (e) {
      if (search !== active || !root.isConnected) return;
      if (active.controller.signal.aborted) {
        if (active.timedOut) status.textContent = frameOnly ? trUi('speaker.regionsTimeout') : trUi('speaker.searchTimeout');
      } else {
        const detail = typeof e.detail === 'string' ? ` (${e.detail})` : '';
        const error = errorMessage(e) + detail;
        status.textContent = frameOnly ? trUi('speaker.regionsError', [error]) : trUi('speaker.searchError', [error]);
      }
    } finally {
      clearTimeout(timeout); clearInterval(detached);
      if (search === active) { search = null; syncControls(); }
    }
  }
  function cancelDetect() {
    if (!detecting) return;
    const active = detecting; detecting = null; active.controller.abort();
    if ($('#speakerDetectMsg')) $('#speakerDetectMsg').textContent = '';
    syncControls();
  }
  async function detectPeople() {
    cancelSearch();
    if (detecting || !available() || maxStart() === null) return;
    const active = { controller: new AbortController(), timedOut: false, asset: value.asset_id, duration: value.duration };
    const current = () => detecting === active && root.isConnected && value.asset_id === active.asset && value.duration === active.duration;
    detecting = active;
    syncControls();
    $('#speakerDetectMsg').textContent = trUi('speaker.detecting');
    const timeout = setTimeout(() => { active.timedOut = true; active.controller.abort(); }, 120000);
    const detached = setInterval(() => { if (!root.isConnected) active.controller.abort(); }, 500);
    try {
      const result = await api(`/api/assets/${encodeURIComponent(value.asset_id)}/speaker-people`, {
        method: 'POST', signal: active.controller.signal, body: { duration: value.duration, time: value.source_t },
      });
      if (!current()) return;
      const people = Array.isArray(result?.people) ? result.people : [];
      if (people.length === 0) {
        $('#speakerDetectMsg').textContent = trUi(result?.cast > 0 ? 'speaker.peopleMissing' : 'speaker.noPeople', [result?.cast]);
        return;
      }
      if (!Number.isFinite(result.time) || result.time < 0 || result.time > maxStart()) throw new Error(trUi('speaker.invalidSceneResponse'));
      const previous = value.people;
      value.people = people.map(({ x, y, width, height }, i) => ({ name: previous[i]?.name ?? '', title: previous[i]?.title ?? '', x, y, width, height }));
      value.source_t = result.time;
      selected = 0;
      detecting = null;
      render();
      onChange();
      $('#speakerDetectMsg').textContent = trUi('speaker.peopleFound', [people.length, result.time]) +
        (result.cast > people.length ? ' ' + trUi('speaker.peopleMissing', [result.cast]) : '');
    } catch (e) {
      if (!current()) return;
      if (active.controller.signal.aborted) {
        if (active.timedOut) $('#speakerDetectMsg').textContent = trUi('speaker.detectTimeout');
      } else {
        const detail = typeof e.detail === 'string' ? ` (${e.detail})` : '';
        $('#speakerDetectMsg').textContent = trUi('speaker.detectError', [errorMessage(e) + detail]);
      }
    } finally {
      clearTimeout(timeout); clearInterval(detached);
      if (detecting === active) { detecting = null; syncControls(); }
    }
  }
  function setTime(time) {
    cancelSearch();
    clearTimeout(seekTimer);
    value.source_t = time;
    $('#speakerTime').value = time;
    $('#speakerTime').removeAttribute('aria-invalid');
    syncControls();
    loadFrame();
    onChange();
  }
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
  function clearFrame() {
    ++frameRequest;
    image = null;
    const canvas = $('#speakerSourceFrame');
    canvas?.getContext('2d').clearRect(0, 0, canvas.width, canvas.height);
    if ($('#speakerCrop')) $('#speakerCrop').hidden = true;
  }
  function loadFrame() {
    clearFrame();
    const revision = frameRequest;
    if (!available() || !value.enabled || !value.asset_id) return;
    $('#speakerFrameMsg').textContent = trUi('speaker.loading');
    const next = new Image();
    next.onload = () => {
      if (revision !== frameRequest || !root.isConnected) return;
      image = next; $('#speakerFrameMsg').textContent = ''; draw();
    };
    next.onerror = () => {
      if (revision === frameRequest && root.isConnected) $('#speakerFrameMsg').textContent = trUi('speaker.frameError');
    };
    next.src = frameUrl(value.source_t);
  }
  function render(autoSearch = true) {
    cancelSearch();
    clearTimeout(seekTimer);
    root.innerHTML = `<label><input id="speakerEnabled" type="checkbox" ${value.enabled ? 'checked' : ''}> ${trUi('speaker.title')}</label>
      <div id="speakerFields" class="stack" ${value.enabled ? '' : 'hidden'}>
        <p class="caption">${trUi('speaker.help')}</p>
        <label>${trUi('speaker.source')} <select id="speakerSource" class="native"><option value="">${trUi('speaker.choose')}</option>${videos.map(a => `<option value="${esc(a.id)}" ${value.asset_id === a.id ? 'selected' : ''}>${esc(a.path.split(/[\\/]/).pop())}</option>`).join('')}</select></label>
        <button id="speakerDetectPeople" type="button" class="native">${trUi('speaker.detect')}</button>
        <p class="caption">${trUi('speaker.detectHelp')}</p>
        <p id="speakerDetectMsg" class="caption" role="status"></p>
        <div class="row"><label>${trUi('speaker.time')} <input id="speakerTime" class="native" type="number" min="0" step="0.001" value="${esc(value.source_t)}"></label>
        <label>${trUi('speaker.duration')} <input id="speakerDuration" class="native" type="number" min="2" max="10" step="0.1" value="${esc(value.duration)}"></label></div>
        <label>${trUi('speaker.seek')} <input id="speakerSeek" type="range" min="0" max="0" step="0.001" style="width:100%"></label>
        <div class="row"><button id="speakerEarlier" type="button" class="native">${trUi('speaker.earlier')}</button>
        <button id="speakerLater" type="button" class="native">${trUi('speaker.later')}</button></div>
        <p class="caption">${trUi('speaker.seekHelp')}</p>
        <button id="speakerFind" type="button" class="native">${trUi('speaker.findScene')}</button>
        <p class="caption">${trUi('speaker.findHelp')}</p>
        <p id="speakerSearchMsg" class="caption" role="status"></p>
        <div id="speakerSuggestion" class="stack" hidden>
          <img id="speakerSuggestionFrame" alt="${trUi('speaker.sceneFrame')}" style="width:100%;max-width:480px">
          <button id="speakerUseScene" type="button" class="native" disabled>${trUi('speaker.useScene')}</button>
        </div>
        <div class="row"><button id="speakerFrame" type="button" class="native">${trUi('speaker.refresh')}</button>
          <button id="speakerDetect" type="button" class="native">${trUi('speaker.detectRegions')}</button></div>
        <p class="caption">${trUi('speaker.detectHelp')}</p>
        <p id="speakerRegionMsg" class="caption" role="status"></p>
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
    syncControls();
    loadFrame();
    if (autoSearch) scheduleAutoSearch();
  }
  root.addEventListener('input', event => {
    const input = event.target;
    if (input.id === 'speakerSeek') {
      const time = Number(input.value);
      cancelSearch();
      value.source_t = time;
      $('#speakerTime').value = value.source_t;
      $('#speakerTime').removeAttribute('aria-invalid');
      syncControls();
      clearTimeout(seekTimer);
      seekTimer = setTimeout(loadFrame, 150);
    } else if (input.id === 'speakerTime' || input.id === 'speakerDuration' || ['x', 'y', 'width', 'height'].includes(input.dataset.key)) {
      cancelSearch();
    }
  });
  root.addEventListener('change', event => {
    const input = event.target;
    if (input.id === 'speakerEnabled') { cancelDetect(); value.enabled = input.checked; render(); }
    else if (input.id === 'speakerSource') { cancelSearch(); cancelDetect(); value.asset_id = input.value; syncControls(); loadFrame(); scheduleAutoSearch(); }
    else if (input.id === 'speakerTime') {
      const time = Number(input.value), max = maxStart();
      if (!input.value.trim() || !Number.isFinite(time) || time < 0 || max === null || time > max) {
        clearTimeout(seekTimer);
        clearFrame();
        input.setAttribute('aria-invalid', 'true');
        syncControls();
        $('#speakerFrameMsg').textContent = trUi('speaker.invalidTime');
        return;
      }
      setTime(time); return;
    }
    else if (input.id === 'speakerSeek') { setTime(Number(input.value)); return; }
    else if (input.id === 'speakerDuration') { cancelSearch(); cancelDetect(); value.duration = Number(input.value); syncControls(); }
    else if (input.dataset.key) {
      selected = Number(input.closest('[data-person]').dataset.person);
      value.people[selected][input.dataset.key] = input.type === 'number' ? Number(input.value) / 100 : input.value;
      if (input.type === 'number') { cancelSearch(); syncControls(); }
      draw();
    } else return;
    onChange();
  });
  root.addEventListener('click', event => {
    const button = event.target.closest('button');
    if (!button) return;
    if (button.id === 'speakerFrame') {
      if ($('#speakerTime').getAttribute('aria-invalid') === 'true') $('#speakerFrameMsg').textContent = trUi('speaker.invalidTime');
      else loadFrame();
    }
    else if (button.id === 'speakerDetectPeople') detectPeople();
    else if (button.id === 'speakerFind' || button.id === 'speakerDetect') {
      const frameOnly = button.id === 'speakerDetect';
      if (search?.frameOnly === frameOnly) {
        cancelSearch();
        $(frameOnly ? '#speakerRegionMsg' : '#speakerSearchMsg').textContent =
          frameOnly ? trUi('speaker.regionsCancelled') : trUi('speaker.searchCancelled');
      } else findScene(frameOnly);
    } else if (button.id === 'speakerUseScene' && candidate && candidate.signature === searchSignature()) {
      const time = candidate.time;
      setTime(time);
      $('#speakerSearchMsg').textContent = trUi('speaker.sceneApplied', [time]);
    } else if (button.id === 'speakerEarlier' || button.id === 'speakerLater') {
      const max = maxStart();
      if (max !== null) setTime(Math.max(0, Math.min(max, Math.round((value.source_t + (button.id === 'speakerEarlier' ? -5 : 5)) * 10) / 10)));
    }
    else if (button.dataset.preview !== undefined) { selected = Number(button.dataset.preview); draw(); }
    else if (button.dataset.remove !== undefined) {
      value.people.splice(Number(button.dataset.remove), 1); selected = Math.max(0, selected - 1); render(); onChange();
    } else if (button.id === 'speakerAdd' && value.people.length < 32) {
      const count = value.people.length, previousWidth = 1 / Math.max(2, count), width = 1 / Math.max(2, count + 1);
      const unchanged = value.people.every((p, i) => Math.abs(p.x - i * previousWidth) < 1e-8 &&
        Math.abs(p.width - previousWidth) < 1e-8 && p.y === 0 && p.height === 1);
      if (unchanged) value.people.forEach((p, i) => Object.assign(p, { x: i * width, width }));
      const last = value.people.at(-1);
      const x = unchanged ? count * width : Math.min(.95, Math.max(1 - width, last.x + last.width / 2));
      value.people.push({ name: '', title: '', x, y: 0, width: unchanged ? width : 1 - x, height: 1 });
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
    cancelSearch();
    Object.assign(value.people[selected], { x: Math.min(start.x, end.x), y: Math.min(start.y, end.y), width, height });
    for (const key of Object.keys(labels())) root.querySelector(`[data-person="${selected}"] [data-key="${key}"]`).value = Number((value.people[selected][key] * 100).toFixed(3));
    syncControls(); draw(); onChange();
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
  group?.addEventListener('toggle', () => { if (group.open) scheduleAutoSearch(); else cancelSearch(); });
  render();
  return () => {
    const active = available();
    if (active === wasAvailable) return;
    wasAvailable = active;
    if (!active) { clearTimeout(seekTimer); cancelSearch(); cancelDetect(); clearFrame(); }
    else { loadFrame(); scheduleAutoSearch(); }
  };
}
