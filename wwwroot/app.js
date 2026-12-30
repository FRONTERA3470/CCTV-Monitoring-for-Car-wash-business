(() => {
  'use strict';

  const DAYS = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];
  const RTSP_PRESETS = {
    generic:    { label: 'Generic RTSP',                   tpl: (ip, u, p)     => `rtsp://${u}:${p}@${ip}:554/stream1` },
    tvt:        { label: 'TVT / Secureye / Provision DVR', tpl: (ip, u, p, ch) => `rtsp://${u}:${p}@${ip}:554/chID=${ch}&streamType=main` },
    tvt_sub:    { label: 'TVT DVR (Sub-stream / Fast)',    tpl: (ip, u, p, ch) => `rtsp://${u}:${p}@${ip}:554/chID=${ch}&streamType=sub` },
    cpplus:     { label: 'CP Plus / Dahua',                tpl: (ip, u, p, ch) => `rtsp://${u}:${p}@${ip}:554/cam/realmonitor?channel=${ch}&subtype=0` },
    hikvision:  { label: 'Hikvision / EZVIZ',              tpl: (ip, u, p, ch) => `rtsp://${u}:${p}@${ip}:554/Streaming/Channels/${ch}01` },
    tapo:       { label: 'TP-Link Tapo',                   tpl: (ip, u, p)     => `rtsp://${u}:${p}@${ip}:554/stream1` },
    reolink:    { label: 'Reolink',                        tpl: (ip, u, p)     => `rtsp://${u}:${p}@${ip}:554/h264Preview_01_main` },
    uniview:    { label: 'Uniview / Generic',              tpl: (ip, u, p, ch) => `rtsp://${u}:${p}@${ip}:554/unicast/c${ch}/s0/live` },
    custom:     { label: 'Custom URL',                     tpl: (ip, u, p)     => `rtsp://${u}:${p}@${ip}:554/stream1` }
  };

  let appConfig = null;
  let lastStatus = null;
  let renderedCamIds = '';
  let currentDateFilter = todayStr();
  let currentLightboxVisit = null;
  let bannerDismissed = false;

  // ROI Editor state
  let roiCamId = null;
  let roiRect = { x1: 0.14, y1: 0.24, x2: 0.86, y2: 0.88 };
  let roiBgImg = null;
  let roiDragging = false;
  let roiDragStart = null;

  const $ = (id) => document.getElementById(id);

  function todayStr() {
    const d = new Date();
    return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
  }

  function formatDuration(sec) {
    sec = Math.max(0, Math.round(sec || 0));
    if (sec < 60) return `${sec}s`;
    const m = Math.floor(sec / 60);
    const s = sec % 60;
    if (m < 60) return `${m}m ${String(s).padStart(2, '0')}s`;
    const h = Math.floor(m / 60);
    return `${h}h ${String(m % 60).padStart(2, '0')}m ${String(s).padStart(2, '0')}s`;
  }

  function formatTimeOnly(dateTimeStr) {
    if (!dateTimeStr) return '—';
    const parts = dateTimeStr.split(' ');
    return parts.length > 1 ? parts[1] : dateTimeStr;
  }

  function showToast(msg) {
    const el = $('toast');
    el.textContent = msg;
    el.classList.remove('hidden');
    clearTimeout(showToast._timer);
    showToast._timer = setTimeout(() => el.classList.add('hidden'), 3200);
  }

  async function api(url, options) {
    const res = await fetch(url, options);
    if (!res.ok) {
      let msg = `${res.status} ${res.statusText}`;
      try {
        const body = await res.json();
        if (body?.message || body?.error) msg = body.message || body.error;
      } catch {}
      throw new Error(msg);
    }
    const ct = res.headers.get('content-type') || '';
    return ct.includes('application/json') ? res.json() : res.text();
  }

  // ---- Polling & Rendering ----
  async function refreshStatus() {
    try {
      const data = await api('/api/status');
      lastStatus = data;
      renderSchedule(data.schedule);
      renderKpis(data.summary, data.detector, data.plateDetector);
      renderCameras(data.cameras);
      renderLanHint(data.lanUrls);

      if (!bannerDismissed && data.cameras.every(c => c.sourceType === 'demo')) {
        $('infoBannerText').textContent =
          'Demo Mode active: simulated vehicles are entering the wash bays so you can verify detection, photos, and standing-time logs. Click “Find Wi-Fi Cameras” or “Settings” to connect your own CCTV / DVR / webcam.';
        $('infoBanner').classList.remove('hidden');
      } else if (!data.cameras.every(c => c.sourceType === 'demo')) {
        $('infoBanner').classList.add('hidden');
      }
    } catch (err) {
      console.error('Status poll failed:', err);
    }
  }

  function renderSchedule(sched) {
    const badge = $('scheduleBadge');
    badge.className = 'schedule-badge ' + (
      sched.manualOverride && !sched.withinSchedule ? 'override' :
      sched.isCapturing ? 'active' : 'standby'
    );
    $('scheduleLabel').textContent = sched.reason;
    $('clockText').textContent = sched.currentLocalTime.split(' ')[1] || sched.currentLocalTime;
    $('nextTransitionText').textContent = sched.nextTransitionText;

    const ovBtn = $('overrideBtn');
    ovBtn.textContent = sched.manualOverride ? 'Override: ON' : 'Force Capture';
    ovBtn.classList.toggle('active-toggle', !!sched.manualOverride);
  }

  function renderKpis(summary, detector, plateDetector) {
    $('kpiTotal').textContent = summary.totalVehicles;
    $('kpiStanding').textContent = summary.currentlyStanding;
    $('kpiAvgDwell').textContent = formatDuration(summary.averageDwellSeconds);
    $('kpiCompletedSub').textContent = `${summary.completedVehicles} completed`;
    $('kpiLongest').textContent = formatDuration(summary.longestDwellSeconds);
    const standingSub = $('kpiStandingSub');
    if (standingSub && lastStatus?.cameras) {
      const n = lastStatus.cameras.filter(c => c.enabled).length;
      standingSub.textContent = n === 1 ? 'Across 1 active camera' : `Across ${n} active cameras`;
    }
    $('kpiDateSub').textContent = summary.date;
    $('kpiEngineSub').textContent = `Engine: ${detector.activeEngine}`;
    $('modelStatusText').textContent = detector.yoloModelExists
      ? `${detector.activeEngine} (${(detector.yoloModelBytes / (1024 * 1024)).toFixed(1)} MB)`
      : `Motion fallback active (no ONNX model uploaded)`;
    if (plateDetector) {
      const mdl = plateDetector.plateModelExists
        ? `YOLOv8 plate model (${(plateDetector.plateModelBytes / (1024 * 1024)).toFixed(1)} MB)`
        : 'Contour fallback';
      $('plateStatusText').textContent = `${plateDetector.enabled ? 'ON' : 'OFF'} — ${mdl} + ${plateDetector.ocrEngine}`;
    }
  }

  function renderLanHint(urls) {
    $('lanHint').textContent = urls && urls.length
      ? `Phone / LAN view: ${urls[0]}`
      : '';
  }

  function renderCameras(cameras) {
    const sig = cameras.map(c => c.cameraId).join('|');
    const grid = $('cameraGrid');
    const filterCam = $('filterCamera');

    if (sig !== renderedCamIds) {
      renderedCamIds = sig;
      grid.innerHTML = '';
      const prevFilter = filterCam.value || 'all';
      filterCam.innerHTML = '<option value="all">All Cameras</option>';

      for (const cam of cameras) {
        const opt = document.createElement('option');
        opt.value = cam.cameraId;
        opt.textContent = cam.cameraName;
        filterCam.appendChild(opt);

        const card = document.createElement('article');
        card.className = 'camera-card';
        card.id = `card-${cam.cameraId}`;

        card.innerHTML = `
          <div class="camera-card-head">
            <div class="camera-title-group">
              <span class="camera-title" id="title-${cam.cameraId}"></span>
              <span class="cam-pill" id="pill-${cam.cameraId}"></span>
            </div>
            <span class="small mono muted" id="fps-${cam.cameraId}"></span>
          </div>
          <div class="camera-feed-wrap">
            <img id="img-${cam.cameraId}" alt="Live camera feed" src="/api/cameras/${encodeURIComponent(cam.cameraId)}/stream" />
          </div>
          <div class="camera-card-foot">
            <div class="active-tracks" id="tracks-${cam.cameraId}"></div>
            <div class="camera-foot-actions">
              <button type="button" class="btn btn-sm btn-outline" data-roi="${cam.cameraId}">Bay Zone</button>
              <button type="button" class="btn btn-sm btn-outline" data-restart="${cam.cameraId}">Reconnect</button>
            </div>
          </div>
        `;
        grid.appendChild(card);
      }

      filterCam.value = prevFilter;
      grid.querySelectorAll('[data-roi]').forEach(btn =>
        btn.addEventListener('click', () => openRoiEditor(btn.dataset.roi)));
      grid.querySelectorAll('[data-restart]').forEach(btn =>
        btn.addEventListener('click', () => restartCamera(btn.dataset.restart)));
    }

    for (const cam of cameras) {
      const title = $(`title-${cam.cameraId}`);
      const pill = $(`pill-${cam.cameraId}`);
      const fps = $(`fps-${cam.cameraId}`);
      const tracksEl = $(`tracks-${cam.cameraId}`);
      if (!title) continue;

      title.textContent = cam.cameraName;
      pill.textContent = cam.state;
      pill.className = `cam-pill ${cam.state}`;
      fps.textContent = cam.enabled ? `${cam.fps.toFixed(1)} FPS` : 'OFF';
      const imgEl = $(`img-${cam.cameraId}`);
      if (imgEl) imgEl.classList.toggle('fit-fill', cam.fitMode === 'fill');

      tracksEl.innerHTML = '';
      if (cam.activeTracks && cam.activeTracks.length) {
        for (const t of cam.activeTracks) {
          const chip = document.createElement('span');
          chip.className = `track-chip ${t.confirmed ? '' : 'waiting'}`;
          chip.textContent = `${t.label} #${t.trackId}: ${formatDuration(t.dwellSeconds)}${t.confirmed ? '' : ' (waiting)'}`;
          tracksEl.appendChild(chip);
        }
      } else {
        const msg = document.createElement('span');
        msg.className = 'muted';
        msg.textContent = cam.message || 'No vehicles in view';
        tracksEl.appendChild(msg);
      }
    }
  }

  async function restartCamera(cameraId) {
    try {
      await api(`/api/cameras/${encodeURIComponent(cameraId)}/restart`, { method: 'POST' });
      const img = $(`img-${cameraId}`);
      if (img) img.src = `/api/cameras/${encodeURIComponent(cameraId)}/stream?t=${Date.now()}`;
      showToast('Reconnecting camera…');
    } catch (err) {
      showToast('Failed to reconnect: ' + err.message);
    }
  }

  async function refreshVisits() {
    try {
      const params = new URLSearchParams();
      params.set('date', currentDateFilter);
      params.set('cameraId', $('filterCamera').value || 'all');
      const q = $('filterSearch').value.trim();
      if (q) params.set('search', q);
      params.set('limit', '250');

      const visits = await api('/api/visits?' + params.toString());
      renderVisits(visits);
    } catch (err) {
      console.error('Visits poll failed:', err);
    }
  }

  function renderVisits(visits) {
    const tbody = $('visitsBody');
    tbody.innerHTML = '';

    if (!visits.length) {
      const tr = document.createElement('tr');
      const td = document.createElement('td');
      td.colSpan = 10;
      td.className = 'empty-cell';
      td.textContent = 'No vehicles captured for the selected filters yet.';
      tr.appendChild(td);
      tbody.appendChild(tr);
      return;
    }

    for (const v of visits) {
      const tr = document.createElement('tr');

      // Photo thumbnail
      const tdPhoto = document.createElement('td');
      const thumbBtn = document.createElement('button');
      thumbBtn.type = 'button';
      thumbBtn.className = 'thumb-btn';
      thumbBtn.title = 'Click to enlarge photos';
      const img = document.createElement('img');
      img.loading = 'lazy';
      img.src = v.cropPhotoPath || v.fullPhotoPath || '';
      img.alt = `${v.vehicleType} photo`;
      thumbBtn.appendChild(img);
      thumbBtn.addEventListener('click', () => openPhotoLightbox(v));
      tdPhoto.appendChild(thumbBtn);
      tr.appendChild(tdPhoto);

      // Number plate photo + read text right beside vehicle photo
      const tdPlate = document.createElement('td');
      const plateWrap = document.createElement('div');
      plateWrap.className = 'plate-cell';
      if (v.platePhotoPath) {
        const pBtn = document.createElement('button');
        pBtn.type = 'button';
        pBtn.className = 'plate-thumb-btn';
        pBtn.title = 'Click to view or edit number plate';
        const pImg = document.createElement('img');
        pImg.loading = 'lazy';
        pImg.src = v.platePhotoPath;
        pImg.alt = v.licensePlate ? `Plate ${v.licensePlate}` : 'Number plate crop';
        pBtn.appendChild(pImg);
        pBtn.addEventListener('click', () => openPhotoLightbox(v));
        plateWrap.appendChild(pBtn);
      }
      const pBadge = document.createElement('span');
      if (v.licensePlate) {
        pBadge.className = 'plate-badge';
        pBadge.textContent = v.licensePlate;
      } else {
        pBadge.className = 'plate-badge empty';
        pBadge.textContent = v.platePhotoPath ? 'Unclear' : '—';
        pBadge.style.cursor = 'pointer';
        pBadge.title = 'Click to enter or re-read plate';
        pBadge.addEventListener('click', () => openPhotoLightbox(v));
      }
      plateWrap.appendChild(pBadge);
      tdPlate.appendChild(plateWrap);
      tr.appendChild(tdPlate);

      const tdCam = document.createElement('td');
      tdCam.textContent = v.cameraName;
      tr.appendChild(tdCam);

      const tdType = document.createElement('td');
      tdType.innerHTML = '';
      const strong = document.createElement('strong');
      strong.textContent = v.vehicleType;
      const conf = document.createElement('div');
      conf.className = 'small muted mono';
      conf.textContent = `${(v.confidence * 100).toFixed(0)}% conf`;
      tdType.append(strong, conf);
      tr.appendChild(tdType);

      const tdEntry = document.createElement('td');
      tdEntry.className = 'mono';
      tdEntry.textContent = formatTimeOnly(v.entryTime);
      const entryDate = document.createElement('div');
      entryDate.className = 'small muted';
      entryDate.textContent = v.entryTime.split(' ')[0] || '';
      tdEntry.appendChild(entryDate);
      tr.appendChild(tdEntry);

      const tdExit = document.createElement('td');
      tdExit.className = 'mono';
      tdExit.textContent = v.exitTime ? formatTimeOnly(v.exitTime) : '—';
      tr.appendChild(tdExit);

      const tdDwell = document.createElement('td');
      tdDwell.className = 'mono';
      const dwellStrong = document.createElement('strong');
      dwellStrong.textContent = formatDuration(v.dwellSeconds);
      tdDwell.appendChild(dwellStrong);
      tr.appendChild(tdDwell);

      const tdStatus = document.createElement('td');
      const badge = document.createElement('span');
      badge.className = `status-badge ${v.status}`;
      badge.textContent = v.status === 'standing' ? 'Standing' : 'Completed';
      tdStatus.appendChild(badge);
      tr.appendChild(tdStatus);

      const tdNotes = document.createElement('td');
      tdNotes.className = 'small muted';
      tdNotes.textContent = v.notes || '—';
      tr.appendChild(tdNotes);

      const tdAct = document.createElement('td');
      const delBtn = document.createElement('button');
      delBtn.type = 'button';
      delBtn.className = 'btn btn-danger-ghost';
      delBtn.textContent = 'Delete';
      delBtn.addEventListener('click', () => deleteVisit(v.id));
      tdAct.appendChild(delBtn);
      tr.appendChild(tdAct);

      tbody.appendChild(tr);
    }
  }

  async function deleteVisit(id) {
    if (!confirm('Delete this captured vehicle record and its photos?')) return;
    try {
      await api(`/api/visits/${id}`, { method: 'DELETE' });
      showToast('Record deleted.');
      refreshVisits();
      refreshStatus();
    } catch (err) {
      showToast('Delete failed: ' + err.message);
    }
  }

  // ---- Photo Lightbox ----
  function openPhotoLightbox(v) {
    currentLightboxVisit = v;
    $('photoTitle').textContent = `${v.cameraName} — ${v.vehicleType} (#${v.Id ?? v.id})`;
    $('photoFullImg').src = v.fullPhotoPath || v.cropPhotoPath || '';
    $('photoCropImg').src = v.cropPhotoPath || v.fullPhotoPath || '';
    const plateImg = $('photoPlateImg');
    const plateEmpty = $('photoPlateEmpty');
    if (v.platePhotoPath) {
      plateImg.src = v.platePhotoPath + '?t=' + Date.now();
      plateImg.classList.remove('hidden');
      plateEmpty.classList.add('hidden');
    } else {
      plateImg.src = '';
      plateImg.classList.add('hidden');
      plateEmpty.classList.remove('hidden');
    }
    $('photoPlateInput').value = v.licensePlate || '';
    $('photoNotesInput').value = v.notes || '';

    const meta = $('photoMeta');
    meta.innerHTML = '';
    const items = [
      ['Entered', v.entryTime],
      ['Left', v.exitTime || 'Still standing'],
      ['Standing Time', formatDuration(v.dwellSeconds)],
      ['Status', v.status === 'standing' ? 'Standing' : 'Completed'],
      ['Number Plate', v.licensePlate || 'Not read'],
      ['Confidence', `${(v.confidence * 100).toFixed(1)}%`]
    ];
    for (const [k, val] of items) {
      const div = document.createElement('div');
      const b = document.createElement('strong');
      b.textContent = k + ': ';
      const span = document.createElement('span');
      span.className = 'mono';
      span.textContent = val;
      div.append(b, span);
      meta.appendChild(div);
    }
    $('photoDialog').showModal();
  }

  // ---- Settings Modal ----
  async function openSettings() {
    try {
      appConfig = await api('/api/config');
      populateSettingsForm(appConfig);
      $('settingsDialog').showModal();
    } catch (err) {
      showToast('Failed to load settings: ' + err.message);
    }
  }

  function populateSettingsForm(cfg) {
    $('schedEnabled').checked = !!cfg.schedule.enabled;
    $('schedStart').value = cfg.schedule.startTime;
    $('schedEnd').value = cfg.schedule.endTime;
    $('schedOverride').checked = !!cfg.schedule.manualOverride;

    const daysEl = $('daysContainer');
    daysEl.innerHTML = '';
    for (const day of DAYS) {
      const lbl = document.createElement('label');
      lbl.className = 'day-chip';
      const cb = document.createElement('input');
      cb.type = 'checkbox';
      cb.value = day;
      cb.checked = (cfg.schedule.activeDays || []).some(d => d.toLowerCase() === day.toLowerCase());
      lbl.append(cb, document.createTextNode(day.slice(0, 3)));
      daysEl.appendChild(lbl);
    }

    $('detMinDwell').value = cfg.detection.minDwellSeconds;
    $('detExitTimeout').value = cfg.detection.exitTimeoutSeconds;
    $('detFps').value = cfg.detection.detectionFps;
    $('detMode').value = cfg.detection.detectorMode;
    $('detConf').value = cfg.detection.confidenceThreshold;
    $('detMinArea').value = cfg.detection.minBoxAreaRatio;
    $('detEnablePlateOcr').checked = cfg.detection.enablePlateOcr !== false;

    renderCameraSettingsList(cfg);
  }

  function renderCameraSettingsList(cfg) {
    const container = $('cameraSettingsContainer');
    container.innerHTML = '';
    const canRemove = cfg.cameras.length > 1;
    cfg.cameras.forEach((cam, idx) => {
      const fs = document.createElement('fieldset');
      fs.className = 'fieldset';
      fs.dataset.camIdx = idx;

      const optionsHtml = Object.entries(RTSP_PRESETS)
        .map(([k, v]) => `<option value="${k}" ${cam.brandPreset === k ? 'selected' : ''}>${v.label}</option>`)
        .join('');

      fs.innerHTML = `
        <legend>Camera ${idx + 1} (${cam.id.toUpperCase()})</legend>
        ${canRemove ? `<div class="fieldset-legend-row"><span class="small muted">Configure video source and display options</span><button type="button" class="btn btn-sm btn-danger-ghost cam-remove-btn">Remove Camera</button></div>` : ''}
        <div class="grid-3">
          <label class="field">
            <span>Display Name</span>
            <input type="text" class="input cam-name" value="" />
          </label>
          <label class="field">
            <span>Source Type</span>
            <select class="input cam-type">
              <option value="demo">Demo Simulation (Test Mode)</option>
              <option value="rtsp">CCTV / DVR / IP Camera (RTSP / HTTP)</option>
              <option value="file">Local Video File (.mp4 / .avi)</option>
              <option value="webcam">USB Webcam (index 0, 1)</option>
            </select>
          </label>
          <label class="field">
            <span>Video Fit</span>
            <select class="input cam-fit">
              <option value="contain">Fit (Original Aspect)</option>
              <option value="fill">Stretch 16:9 (No Side Bars)</option>
            </select>
          </label>
        </div>
        <div class="grid-2" style="margin-top: 10px;">
          <label class="field" style="grid-column: span 2;">
            <span>Stream URL / File Path / Webcam Index</span>
            <input type="text" class="input mono cam-url" placeholder="rtsp://username:password@192.168.1.100:554/stream1" />
          </label>
        </div>
        <div class="rtsp-helper">
          <div class="small"><strong>Quick RTSP Builder</strong> — pick your brand, enter DVR/camera IP &amp; login, then click Build:</div>
          <div class="rtsp-helper-grid">
            <label class="field"><span>Brand</span><select class="input helper-brand">${optionsHtml}</select></label>
            <label class="field"><span>DVR / Camera IP</span><input type="text" class="input mono helper-ip" placeholder="192.168.1.100" value="" /></label>
            <label class="field"><span>Ch #</span><input type="number" class="input mono helper-ch" min="1" max="32" value="${idx + 1}" /></label>
            <label class="field"><span>User:Pass</span><input type="text" class="input mono helper-auth" placeholder="username:password" /></label>
            <button type="button" class="btn btn-sm btn-outline helper-build-btn">Build URL</button>
          </div>
          <div class="grid-2" style="margin-top:8px;">
            <label class="checkbox-label">
              <input type="checkbox" class="cam-enabled" />
              <span class="small">Camera Enabled</span>
            </label>
            <label class="checkbox-label">
              <input type="checkbox" class="cam-tcp" />
              <span class="small">Use TCP transport for RTSP (recommended for Wi-Fi)</span>
            </label>
          </div>
        </div>
      `;

      fs.querySelector('.cam-name').value = cam.name || `Bay ${idx + 1}`;
      fs.querySelector('.cam-type').value = cam.sourceType || 'demo';
      fs.querySelector('.cam-fit').value = cam.fitMode === 'fill' ? 'fill' : 'contain';
      fs.querySelector('.cam-enabled').checked = cam.enabled !== false;
      fs.querySelector('.cam-url').value = cam.sourceUrl || '';
      fs.querySelector('.cam-tcp').checked = cam.useTcpForRtsp !== false;

      fs.querySelector('.helper-build-btn').addEventListener('click', () => {
        const brand = fs.querySelector('.helper-brand').value;
        const ip = fs.querySelector('.helper-ip').value.trim();
        if (!ip) {
          showToast('Enter the DVR or camera IP address first (or use “Find Wi-Fi Cameras”).');
          fs.querySelector('.helper-ip').focus();
          return;
        }
        const ch = Math.max(1, Number(fs.querySelector('.helper-ch').value) || 1);
        const auth = fs.querySelector('.helper-auth').value.trim();
        const [u, ...rest] = (auth || 'USER:PASSWORD').split(':');
        const p = rest.join(':') || 'PASSWORD';
        const url = RTSP_PRESETS[brand].tpl(ip, encodeURIComponent(u), encodeURIComponent(p), ch);
        fs.querySelector('.cam-url').value = url;
        fs.querySelector('.cam-type').value = 'rtsp';
        showToast(`Built Channel ${ch} RTSP URL — click Save & Apply to connect.`);
      });

      const removeBtn = fs.querySelector('.cam-remove-btn');
      if (removeBtn) {
        removeBtn.addEventListener('click', () => {
          syncDraftCamerasFromDom(cfg);
          cfg.cameras.splice(idx, 1);
          renderCameraSettingsList(cfg);
        });
      }

      container.appendChild(fs);
    });
    const addBtn = $('addCameraBtn');
    if (addBtn) addBtn.disabled = cfg.cameras.length >= 8;
  }

  function syncDraftCamerasFromDom(cfg) {
    const fieldsets = $('cameraSettingsContainer').querySelectorAll('fieldset[data-cam-idx]');
    fieldsets.forEach((fs) => {
      const idx = Number(fs.dataset.camIdx);
      const cam = cfg.cameras[idx];
      if (!cam) return;
      cam.name = fs.querySelector('.cam-name').value.trim() || cam.name;
      cam.sourceType = fs.querySelector('.cam-type').value;
      cam.fitMode = fs.querySelector('.cam-fit').value === 'fill' ? 'fill' : 'contain';
      cam.enabled = fs.querySelector('.cam-enabled').checked;
      cam.sourceUrl = fs.querySelector('.cam-url').value.trim();
      cam.brandPreset = fs.querySelector('.helper-brand').value;
      cam.useTcpForRtsp = fs.querySelector('.cam-tcp').checked;
    });
  }

  async function saveSettings(e) {
    e.preventDefault();
    if (!appConfig) return;

    const activeDays = Array.from($('daysContainer').querySelectorAll('input:checked')).map(cb => cb.value);
    syncDraftCamerasFromDom(appConfig);
    const updated = structuredClone(appConfig);
    updated.schedule = {
      enabled: $('schedEnabled').checked,
      startTime: $('schedStart').value || '08:00',
      endTime: $('schedEnd').value || '22:00',
      activeDays: activeDays.length ? activeDays : DAYS,
      manualOverride: $('schedOverride').checked
    };
    updated.detection = {
      minDwellSeconds: Number($('detMinDwell').value) || 5,
      exitTimeoutSeconds: Number($('detExitTimeout').value) || 8,
      detectionFps: Number($('detFps').value) || 2,
      detectorMode: $('detMode').value,
      confidenceThreshold: Number($('detConf').value) || 0.42,
      minBoxAreaRatio: Number($('detMinArea').value) || 0.04,
      enablePlateOcr: $('detEnablePlateOcr').checked
    };

    try {
      await api('/api/config', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(updated)
      });
      $('settingsDialog').close();
      showToast('Settings saved & applied!');
      // Refresh MJPEG tags in case source changed
      renderedCamIds = '';
      refreshStatus();
    } catch (err) {
      showToast('Failed to save: ' + err.message);
    }
  }

  // ---- Wi-Fi Camera Scanner ----
  async function runNetworkScan() {
    const box = $('scanResultBox');
    const btn = $('startScanBtn');
    btn.disabled = true;
    box.textContent = 'Scanning your local Wi-Fi network (takes ~5–10 seconds)…';
    try {
      const res = await api('/api/network/scan');
      box.innerHTML = '';
      const head = document.createElement('p');
      head.className = 'small muted';
      head.textContent = `Scanned subnet ${res.subnet} — found ${res.devices.length} device(s) with open camera/web ports:`;
      box.appendChild(head);

      if (!res.devices.length) {
        const empty = document.createElement('p');
        empty.textContent = 'No RTSP or camera ports responded. Make sure both cameras are powered on and on the same Wi-Fi network.';
        box.appendChild(empty);
      } else {
        for (const d of res.devices) {
          const card = document.createElement('div');
          card.className = 'scan-card';
          const info = document.createElement('div');
          const strong = document.createElement('strong');
          strong.textContent = `${d.ip} — ${d.hint}`;
          const ports = document.createElement('div');
          ports.className = 'small muted';
          ports.textContent = `Open ports: ${d.openPorts.join(', ')}`;
          const url = document.createElement('code');
          url.textContent = d.suggestedRtspUrl;
          info.append(strong, ports, url);

          const actions = document.createElement('div');
          actions.className = 'scan-card-actions';
          const cams = (lastStatus?.cameras && lastStatus.cameras.length)
            ? lastStatus.cameras
            : [{ cameraId: 'cam1', cameraName: 'Bay 1' }, { cameraId: 'cam2', cameraName: 'Bay 2' }];
          cams.forEach((c) => {
            const b = document.createElement('button');
            b.type = 'button';
            b.className = 'btn btn-sm btn-outline';
            b.textContent = `Use for ${c.cameraName}`;
            b.addEventListener('click', () => applyScannedCamera(c.cameraId, d));
            actions.appendChild(b);
          });

          card.append(info, actions);
          box.appendChild(card);
        }
      }
    } catch (err) {
      box.textContent = 'Scan failed: ' + err.message;
    } finally {
      btn.disabled = false;
    }
  }

  async function applyScannedCamera(camId, device) {
    $('scanDialog').close();
    await openSettings();
    const idx = appConfig.cameras.findIndex(c => c.id === camId);
    if (idx < 0) return;
    const fs = $('cameraSettingsContainer').querySelector(`fieldset[data-cam-idx="${idx}"]`);
    if (!fs) return;
    fs.querySelector('.cam-type').value = 'rtsp';
    fs.querySelector('.helper-ip').value = device.ip;
    fs.querySelector('.cam-url').value = device.suggestedRtspUrl;
    fs.querySelector('.cam-url').focus();
    showToast(`Copied ${device.ip} to Bay ${idx + 1} — replace PASSWORD and click Save & Apply.`);
  }

  // ---- Interactive ROI Zone Editor ----
  async function openRoiEditor(camId) {
    roiCamId = camId;
    const cam = (lastStatus?.cameras || []).find(c => c.cameraId === camId);
    $('roiTitle').textContent = `Wash Bay Zone — ${cam ? cam.cameraName : camId}`;
    $('roiEnabledToggle').checked = cam ? !!cam.roiEnabled : true;
    roiRect = cam?.roi ? { ...cam.roi } : { x1: 0.14, y1: 0.24, x2: 0.86, y2: 0.88 };

    const img = new Image();
    img.crossOrigin = 'anonymous';
    img.onload = () => { roiBgImg = img; drawRoiCanvas(); };
    img.onerror = () => { roiBgImg = null; drawRoiCanvas(); };
    img.src = `/api/cameras/${encodeURIComponent(camId)}/snapshot?t=${Date.now()}`;
    drawRoiCanvas();
    $('roiDialog').showModal();
  }

  function drawRoiCanvas() {
    const canvas = $('roiCanvas');
    const ctx = canvas.getContext('2d');
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    if (roiBgImg) {
      ctx.drawImage(roiBgImg, 0, 0, canvas.width, canvas.height);
    } else {
      ctx.fillStyle = '#0f172a';
      ctx.fillRect(0, 0, canvas.width, canvas.height);
      ctx.fillStyle = '#94a3b8';
      ctx.font = '18px system-ui';
      ctx.fillText('Camera snapshot unavailable', 280, 230);
    }

    const x = roiRect.x1 * canvas.width;
    const y = roiRect.y1 * canvas.height;
    const w = (roiRect.x2 - roiRect.x1) * canvas.width;
    const h = (roiRect.y2 - roiRect.y1) * canvas.height;

    if ($('roiEnabledToggle').checked) {
      ctx.fillStyle = 'rgba(250, 204, 21, 0.16)';
      ctx.fillRect(x, y, w, h);
      ctx.strokeStyle = '#facc15';
      ctx.lineWidth = 3;
      ctx.strokeRect(x, y, w, h);
    }

    $('roiCoordsText').textContent =
      `Zone: X ${(roiRect.x1 * 100).toFixed(0)}%–${(roiRect.x2 * 100).toFixed(0)}%  |  Y ${(roiRect.y1 * 100).toFixed(0)}%–${(roiRect.y2 * 100).toFixed(0)}%`;
  }

  function bindRoiPointer() {
    const canvas = $('roiCanvas');
    const toNorm = (evt) => {
      const r = canvas.getBoundingClientRect();
      return {
        x: Math.max(0, Math.min(1, (evt.clientX - r.left) / r.width)),
        y: Math.max(0, Math.min(1, (evt.clientY - r.top) / r.height))
      };
    };

    canvas.addEventListener('pointerdown', (e) => {
      roiDragging = true;
      roiDragStart = toNorm(e);
      canvas.setPointerCapture(e.pointerId);
    });
    canvas.addEventListener('pointermove', (e) => {
      if (!roiDragging || !roiDragStart) return;
      const p = toNorm(e);
      roiRect = {
        x1: Math.min(roiDragStart.x, p.x),
        y1: Math.min(roiDragStart.y, p.y),
        x2: Math.max(roiDragStart.x, p.x),
        y2: Math.max(roiDragStart.y, p.y)
      };
      drawRoiCanvas();
    });
    canvas.addEventListener('pointerup', () => { roiDragging = false; });
    $('roiEnabledToggle').addEventListener('change', drawRoiCanvas);
    $('roiResetBtn').addEventListener('click', () => {
      roiRect = { x1: 0.02, y1: 0.05, x2: 0.98, y2: 0.95 };
      drawRoiCanvas();
    });
    $('roiSaveBtn').addEventListener('click', async () => {
      if (!roiCamId) return;
      try {
        await api(`/api/cameras/${encodeURIComponent(roiCamId)}/roi`, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            enabled: $('roiEnabledToggle').checked,
            x1: roiRect.x1,
            y1: roiRect.y1,
            x2: roiRect.x2,
            y2: roiRect.y2
          })
        });
        $('roiDialog').close();
        showToast('Wash bay zone saved.');
        refreshStatus();
      } catch (err) {
        showToast('Failed to save zone: ' + err.message);
      }
    });
  }

  // ---- Wire Events ----
  function init() {
    $('filterDate').value = currentDateFilter;

    document.querySelectorAll('[data-close]').forEach(btn =>
      btn.addEventListener('click', () => $(btn.dataset.close).close()));

    $('dismissBannerBtn').addEventListener('click', () => {
      bannerDismissed = true;
      $('infoBanner').classList.add('hidden');
    });

    $('overrideBtn').addEventListener('click', async () => {
      const next = !(lastStatus?.schedule?.manualOverride);
      try {
        await api('/api/schedule/override', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ enabled: next })
        });
        showToast(next ? 'Force Capture enabled.' : 'Returned to daily schedule.');
        refreshStatus();
      } catch (err) {
        showToast('Failed: ' + err.message);
      }
    });

    $('settingsBtn').addEventListener('click', openSettings);
    $('settingsForm').addEventListener('submit', saveSettings);
    $('addCameraBtn').addEventListener('click', () => {
      if (!appConfig || appConfig.cameras.length >= 8) return;
      syncDraftCamerasFromDom(appConfig);
      let nextNum = appConfig.cameras.length + 1;
      const existingIds = new Set(appConfig.cameras.map(c => c.id.toLowerCase()));
      while (existingIds.has(`cam${nextNum}`)) nextNum++;
      appConfig.cameras.push({
        id: `cam${nextNum}`,
        name: `Bay ${nextNum}`,
        enabled: true,
        sourceType: 'demo',
        sourceUrl: '',
        brandPreset: 'generic',
        useTcpForRtsp: true,
        fitMode: 'contain',
        roi: { enabled: true, x1: 0.14, y1: 0.24, x2: 0.86, y2: 0.88 }
      });
      renderCameraSettingsList(appConfig);
    });
    $('scanBtn').addEventListener('click', () => $('scanDialog').showModal());
    $('startScanBtn').addEventListener('click', runNetworkScan);

    $('uploadModelBtn').addEventListener('click', () => $('modelFileInput').click());
    $('modelFileInput').addEventListener('change', async (e) => {
      const file = e.target.files[0];
      if (!file) return;
      const fd = new FormData();
      fd.append('model', file);
      showToast('Uploading & loading YOLOv8 ONNX model…');
      try {
        const res = await api('/api/model/upload', { method: 'POST', body: fd });
        showToast(res.message || 'Model loaded!');
        refreshStatus();
      } catch (err) {
        showToast('Upload error: ' + err.message);
      } finally {
        e.target.value = '';
      }
    });

    $('filterDate').addEventListener('change', () => {
      currentDateFilter = $('filterDate').value || todayStr();
      refreshVisits();
    });
    $('allDatesBtn').addEventListener('click', () => {
      currentDateFilter = 'all';
      $('filterDate').value = '';
      refreshVisits();
    });
    $('filterCamera').addEventListener('change', refreshVisits);
    let searchTimer;
    $('filterSearch').addEventListener('input', () => {
      clearTimeout(searchTimer);
      searchTimer = setTimeout(refreshVisits, 200);
    });

    $('exportCsvBtn').addEventListener('click', () => {
      const cam = $('filterCamera').value || 'all';
      window.location.href = `/api/visits/export?date=${encodeURIComponent(currentDateFilter)}&cameraId=${encodeURIComponent(cam)}`;
    });
    $('openFolderBtn').addEventListener('click', async () => {
      try {
        const res = await api('/api/captures/open-folder', { method: 'POST' });
        if (res.ok) showToast('Opened photos folder on PC.');
        else showToast(res.error || 'Could not open folder.');
      } catch (err) {
        showToast('Failed: ' + err.message);
      }
    });

    $('uploadPlateModelBtn').addEventListener('click', () => $('plateModelFileInput').click());
    $('plateModelFileInput').addEventListener('change', async (e) => {
      const file = e.target.files[0];
      if (!file) return;
      const fd = new FormData();
      fd.append('model', file);
      showToast('Uploading & loading license plate detector…');
      try {
        const res = await api('/api/plate-model/upload', { method: 'POST', body: fd });
        showToast(res.message || 'Plate model loaded!');
        refreshStatus();
      } catch (err) {
        showToast('Upload error: ' + err.message);
      } finally {
        e.target.value = '';
      }
    });

    $('savePlateBtn').addEventListener('click', async () => {
      if (!currentLightboxVisit) return;
      const plate = $('photoPlateInput').value.trim().toUpperCase();
      try {
        const res = await api(`/api/visits/${currentLightboxVisit.id}/plate`, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ licensePlate: plate })
        });
        currentLightboxVisit.licensePlate = res.licensePlate || plate;
        showToast('Number plate saved.');
        refreshVisits();
      } catch (err) {
        showToast('Failed: ' + err.message);
      }
    });

    $('rereadPlateBtn').addEventListener('click', async () => {
      if (!currentLightboxVisit) return;
      const btn = $('rereadPlateBtn');
      btn.disabled = true;
      btn.textContent = 'Reading…';
      try {
        const res = await api(`/api/visits/${currentLightboxVisit.id}/reread-plate`, { method: 'POST' });
        currentLightboxVisit.licensePlate = res.licensePlate || '';
        currentLightboxVisit.platePhotoPath = res.platePhotoPath || currentLightboxVisit.platePhotoPath;
        openPhotoLightbox(currentLightboxVisit);
        showToast(res.licensePlate ? `Detected: ${res.licensePlate}` : 'No clear plate text found.');
        refreshVisits();
      } catch (err) {
        showToast('Re-read failed: ' + err.message);
      } finally {
        btn.disabled = false;
        btn.textContent = 'Re-read Plate';
      }
    });

    $('saveNotesBtn').addEventListener('click', async () => {
      if (!currentLightboxVisit) return;
      const notes = $('photoNotesInput').value.trim();
      try {
        await api(`/api/visits/${currentLightboxVisit.id}/notes`, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ notes })
        });
        currentLightboxVisit.notes = notes;
        showToast('Note saved.');
        refreshVisits();
      } catch (err) {
        showToast('Failed: ' + err.message);
      }
    });

    bindRoiPointer();
    refreshStatus();
    refreshVisits();
    setInterval(refreshStatus, 1500);
    setInterval(refreshVisits, 3000);
  }

  document.addEventListener('DOMContentLoaded', init);
})();
