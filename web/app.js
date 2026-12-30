(() => {
  "use strict";

  const state = {
    full: null,
    stateVersion: 0,
    pinned: false,
    sse: null,
    draggingMaster: false,
    draggingMic: false,
    draggingSession: new Set(),
    draggingExtraOut: new Set(),
    draggingExtraIn: new Set(),
    wheelLockMasterUntil: 0,
    wheelLockMicUntil: 0,
    wheelLockExtraOut: new Map(),
    wheelLockExtraIn: new Map(),
    extraWheelTimers: new Map(),
    extraWheelThrottles: new Map(),
    masterWheelCommitTimer: null,
    micWheelCommitTimer: null,
    masterWheelThrottle: 0,
    micWheelThrottle: 0,
    lastLimitToastAt: 0,
    micMaxVolume: 100,
    micBoostStepPct: 2,
    micBoostMode: "none",
    toastTimer: null,
    vuHold: new Map(),
    refreshPending: false,
    lastSentHeight: 0,
    updatePollTimer: null,
    updateInfo: null
  };

  const els = {
    shell: document.getElementById("deckShell"),
    connBox: document.getElementById("connBox"),
    updBadge: document.getElementById("updBadge"),
    hdrVol: document.getElementById("hdrVol"),
    syncToggleBtn: document.getElementById("syncToggleBtn"),
    syncCheckBox: document.getElementById("syncCheckBox"),
    syncNowBtn: document.getElementById("syncNowBtn"),
    pinBtn: document.getElementById("pinBtn"),
    closeBtn: document.getElementById("closeBtn"),

    presetList: document.getElementById("presetList"),
    presetForm: document.getElementById("presetForm"),
    presetNameInput: document.getElementById("presetNameInput"),
    presetAddBtn: document.getElementById("presetAddBtn"),
    presetCancelBtn: document.getElementById("presetCancelBtn"),

    outCount: document.getElementById("outCount"),
    inMultiBadge: document.getElementById("inMultiBadge"),
    outputPanel: document.getElementById("outputPanel"),
    inputPanel: document.getElementById("inputPanel"),
    outputList: document.getElementById("outputList"),
    inputList: document.getElementById("inputList"),
    extraOutputList: document.getElementById("extraOutputList"),
    extraInputList: document.getElementById("extraInputList"),

    masterPct: document.getElementById("masterPct"),
    masterDb: document.getElementById("masterDb"),
    masterVuL: document.getElementById("masterVuL"),
    masterVuR: document.getElementById("masterVuR"),
    masterSlider: document.getElementById("masterSlider"),
    masterMuteBtn: document.getElementById("masterMuteBtn"),
    masterDimBtn: document.getElementById("masterDimBtn"),

    micLiveTag: document.getElementById("micLiveTag"),
    micLiveText: document.getElementById("micLiveText"),
    micPct: document.getElementById("micPct"),
    micDb: document.getElementById("micDb"),
    micVu: document.getElementById("micVu"),
    micFaderRow: document.getElementById("micFaderRow"),
    micSlider: document.getElementById("micSlider"),
    micMuteBtn: document.getElementById("micMuteBtn"),
    micProbeBtn: document.getElementById("micProbeBtn"),

    sessionCount: document.getElementById("sessionCount"),
    mixerList: document.getElementById("mixerList"),
    osdToast: document.getElementById("osdToast")
  };

  async function apiGet(path) {
    const res = await fetch(path, { cache: "no-store" });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return res.json();
  }

  async function apiPost(path, body = {}) {
    const res = await fetch(path, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body)
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
    return data;
  }

  async function apiDelete(path) {
    const res = await fetch(path, { method: "DELETE" });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
    return data;
  }

  function showToast(msg) {
    if (!msg) return;
    els.osdToast.textContent = msg;
    els.osdToast.classList.add("is-visible");
    clearTimeout(state.toastTimer);
    state.toastTimer = setTimeout(() => {
      els.osdToast.classList.remove("is-visible");
    }, 1800);
  }

  let deckAnimTimer = null;
  function playDeckAnim(mode) {
    if (!els.shell) return;
    if (mode === "close" && els.shell.classList.contains("is-closing")) return;

    clearTimeout(deckAnimTimer);
    els.shell.classList.remove("is-opening", "is-closing");
    // Force reflow so consecutive open/close transitions always restart cleanly
    void els.shell.offsetWidth;

    if (mode === "open") {
      els.shell.classList.add("is-opening");
      deckAnimTimer = setTimeout(() => {
        els.shell.classList.remove("is-opening");
      }, 320);
    } else if (mode === "close") {
      els.shell.classList.add("is-closing");
    }
  }

  function syncWindowHeight() {
    if (!els.shell) return;
    // Measure natural content height including top/bottom 1px shell border
    let contentH = 2; // 1px top + 1px bottom border of .deck-shell
    for (const child of els.shell.children) {
      if (child.classList.contains("apps-frame")) {
        const legend = child.querySelector(".apps-legend");
        const list = child.querySelector(".mixer-list");
        const legendH = legend ? legend.offsetHeight : 0;
        const listH = list ? Math.min(218, list.scrollHeight) : 0;
        contentH += legendH + listH;
      } else {
        contentH += child.offsetHeight;
      }
    }
    const h = Math.min(760, Math.max(320, Math.ceil(contentH)));
    if (Math.abs(h - state.lastSentHeight) >= 1) {
      state.lastSentHeight = h;
      apiPost("/api/window", { height: h }).catch(() => {});
    }
  }

  // =========================================================================
  // 1-Bit Segmented VU Meter
  // =========================================================================

  function initVuBar(container, segments = 18) {
    container.innerHTML = "";
    const count = parseInt(container.dataset.segments || String(segments), 10);
    for (let i = 0; i < count; i++) {
      const seg = document.createElement("span");
      seg.className = "vu-seg";
      container.appendChild(seg);
    }
  }

  function peakToRatio(linearPeak) {
    const p = Math.max(0, Math.min(1, Number(linearPeak) || 0));
    if (p <= 0.0005) return 0;
    return Math.min(1, Math.pow(p, 0.55));
  }

  function renderVu(container, key, rawPeak) {
    if (!container || !container.children.length) return;
    const segs = container.children;
    const total = segs.length;
    const litCount = Math.round(peakToRatio(rawPeak) * total);

    const now = performance.now();
    let hold = state.vuHold.get(key) || { level: 0, ts: 0 };
    if (litCount >= hold.level) {
      hold = { level: litCount, ts: now };
    } else if (now - hold.ts > 380) {
      hold.level = Math.max(litCount, hold.level - 1);
      hold.ts = now - 310;
    }
    state.vuHold.set(key, hold);

    const hotStart = Math.floor(total * 0.84);

    for (let i = 0; i < total; i++) {
      const el = segs[i];
      const lit = i < litCount || (hold.level > 0 && i === hold.level - 1);
      let cls = "vu-seg";
      if (lit) {
        cls += i >= hotStart ? " lit-hot" : " lit-ok";
      }
      if (el.className !== cls) el.className = cls;
    }
  }

  // =========================================================================
  // Render Full State
  // =========================================================================

  function renderFullState(full) {
    if (!full) return;
    state.full = full;
    state.stateVersion = full.stateVersion || 0;

    const syncOn = !!full.policySync?.syncAllApps;
    els.syncCheckBox.textContent = syncOn ? "X" : "";
    els.syncToggleBtn.classList.toggle("is-active", syncOn);

    const extraOuts = full.extraOutputs || [];
    const extraIns = full.extraInputs || [];
    const extraOutIds = new Set(extraOuts.map((x) => x.deviceId));
    const extraInIds = new Set(extraIns.map((x) => x.deviceId));

    renderPresets(full);
    renderDeviceList(els.outputList, full.outputs || [], "output", extraOutIds);
    renderDeviceList(els.inputList, full.inputs || [], "input", extraInIds);

    const outTotalStr = String((full.outputs || []).length).padStart(2, "0");
    if (extraOuts.length > 0) {
      els.outCount.textContent = `${extraOuts.length + 1}X · ${outTotalStr}`;
      els.outCount.classList.add("is-multi");
    } else {
      els.outCount.textContent = outTotalStr;
      els.outCount.classList.remove("is-multi");
    }

    if (els.inMultiBadge) {
      if (extraIns.length > 0) {
        els.inMultiBadge.textContent = `${extraIns.length + 1}X`;
        els.inMultiBadge.classList.remove("is-hidden");
      } else {
        els.inMultiBadge.classList.add("is-hidden");
      }
    }

    renderMaster(full.master);
    renderMic(full.mic);
    renderExtraOutputs(extraOuts);
    renderExtraInputs(extraIns);
    renderSessions(full.sessions || []);

    requestAnimationFrame(syncWindowHeight);
  }

  function renderPresets(full) {
    const presets = full.presets || [];
    const curOut = full.master?.deviceId;
    const curIn = full.mic?.deviceId;

    els.presetList.innerHTML = "";
    presets.forEach((p) => {
      const chip = document.createElement("div");
      const matched =
        (!p.outputId || p.outputId === curOut) &&
        (!p.inputId || p.inputId === curIn);
      chip.className = "preset-chip" + (matched ? " is-matched" : "");
      chip.title = `${p.outputName || "-"} / ${p.inputName || "-"}`;

      const applyBtn = document.createElement("button");
      applyBtn.type = "button";
      applyBtn.className = "preset-apply-btn";
      applyBtn.textContent = p.name;
      applyBtn.addEventListener("click", () => applyPreset(p.id));

      const delBtn = document.createElement("button");
      delBtn.type = "button";
      delBtn.className = "preset-del-btn";
      delBtn.textContent = "×";
      delBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        deletePreset(p.id);
      });

      chip.appendChild(applyBtn);
      chip.appendChild(delBtn);
      els.presetList.appendChild(chip);
    });
  }

  function renderDeviceList(container, devices, flow, extraIds) {
    container.innerHTML = "";
    devices.forEach((dev) => {
      const isExtra = !dev.isDefault && extraIds && extraIds.has(dev.id);
      const row = document.createElement("div");
      row.className = "device-row" + (dev.isDefault ? " is-active" : "") + (isExtra ? " is-extra" : "");

      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "device-btn";
      btn.title = dev.name;

      const mark = document.createElement("span");
      mark.className = "dev-mark";

      const name = document.createElement("span");
      name.className = "device-name";
      name.textContent = dev.name;

      btn.appendChild(mark);
      btn.appendChild(name);
      btn.addEventListener("click", () => switchDevice(flow, dev.id, dev.shortName));
      row.appendChild(btn);

      if (!dev.isDefault) {
        const multiBtn = document.createElement("button");
        multiBtn.type = "button";
        multiBtn.className = "device-multi-btn" + (isExtra ? " is-on" : "");
        multiBtn.textContent = isExtra ? "×" : "+";
        multiBtn.title = flow === "output"
          ? (isExtra ? `Remove ${dev.shortName} from Multi-Out` : `Add ${dev.shortName} to Multi-Out`)
          : (isExtra ? `Remove ${dev.shortName} from Multi-In` : `Add ${dev.shortName} to Multi-In`);
        multiBtn.addEventListener("click", (e) => {
          e.stopPropagation();
          toggleExtraDevice(flow, dev.id, !isExtra, dev.shortName);
        });
        row.appendChild(multiBtn);
      }

      container.appendChild(row);
    });
  }

  function formatDb(val) {
    const r = Math.round(Number(val) || 0);
    return r > 0 ? `+${r}dB` : `${r}dB`;
  }

  function applyMicBoostUi(vol, db, maxVol, boostStepPct, boostMode) {
    const maxV = Math.max(100, Math.round(Number(maxVol) || 100));
    state.micMaxVolume = maxV;
    state.micBoostStepPct = Math.max(1, Number(boostStepPct) || 2);
    state.micBoostMode = boostMode || "none";

    if (els.micSlider.max !== String(maxV)) {
      els.micSlider.max = String(maxV);
    }
    if (els.micFaderRow) {
      els.micFaderRow.classList.toggle("has-boost", maxV > 100);
    }

    const roundedVol = Math.round(Number(vol) || 0);
    const boosted = roundedVol > 100;
    els.micPct.textContent = `${roundedVol}%`;
    if (db !== undefined && db !== null) {
      els.micDb.textContent = formatDb(db);
    }
    els.micPct.classList.toggle("is-boosted", boosted);
    els.micDb.classList.toggle("is-boosted", boosted);
    els.micSlider.classList.toggle("is-boosted", boosted);
  }

  function renderMaster(master) {
    if (!master) return;
    const pctText = `${Math.round(master.volume)}%`;
    if (!state.draggingMaster && performance.now() >= state.wheelLockMasterUntil) {
      els.masterPct.textContent = pctText;
      els.hdrVol.textContent = master.muted ? "MUTE" : pctText;
      els.masterDb.textContent = formatDb(master.volumeDb);
      els.masterSlider.value = String(Math.round(master.volume));
    }
    els.masterSlider.classList.toggle("is-muted", !!master.muted);
    els.masterMuteBtn.classList.toggle("is-active", !!master.muted);
    els.masterDimBtn.classList.toggle("is-active", !!master.dimmed);

    renderVu(els.masterVuL, "master-L", master.muted ? 0 : master.peakL);
    renderVu(els.masterVuR, "master-R", master.muted ? 0 : master.peakR);
  }

  function renderMic(mic) {
    if (!mic) return;
    const maxVol = mic.maxVolume ?? state.micMaxVolume ?? 100;
    const stepPct = mic.boostStepPct ?? state.micBoostStepPct ?? 2;
    const mode = mic.boostMode ?? state.micBoostMode ?? "none";

    if (!state.draggingMic && performance.now() >= state.wheelLockMicUntil) {
      applyMicBoostUi(mic.volume, mic.volumeDb, maxVol, stepPct, mode);
      els.micSlider.value = String(Math.round(mic.volume));
    } else {
      state.micMaxVolume = Math.max(100, Math.round(Number(maxVol) || 100));
      state.micBoostStepPct = Math.max(1, Number(stepPct) || 2);
      state.micBoostMode = mode;
      if (els.micSlider.max !== String(state.micMaxVolume)) {
        els.micSlider.max = String(state.micMaxVolume);
      }
      if (els.micFaderRow) {
        els.micFaderRow.classList.toggle("has-boost", state.micMaxVolume > 100);
      }
    }
    els.micSlider.classList.toggle("is-muted", !!mic.muted);
    els.micMuteBtn.classList.toggle("is-active", !!mic.muted);
    els.micLiveTag.classList.toggle("is-muted", !!mic.muted);
    els.micLiveText.textContent = mic.muted ? "MUTE" : "LIVE";
    els.micProbeBtn.classList.toggle("is-active", !!mic.probeActive);

    renderVu(els.micVu, "mic", mic.muted ? 0 : mic.peak);
  }

  function renderExtraOutputs(extraOutputs) {
    if (!els.extraOutputList) return;
    els.extraOutputList.classList.toggle("is-hidden", extraOutputs.length === 0);
    els.extraOutputList.innerHTML = "";

    extraOutputs.forEach((ch) => {
      const card = document.createElement("div");
      card.className = "extra-ch";
      card.dataset.deviceId = ch.deviceId;

      const top = document.createElement("div");
      top.className = "extra-top";

      const dot = document.createElement("span");
      dot.className = "extra-dot" + (ch.routingActive ? " is-live" : "");
      dot.title = ch.routingActive ? "Multi-Out active" : "Connecting...";

      const name = document.createElement("span");
      name.className = "extra-name";
      name.textContent = ch.name;
      name.title = ch.name;

      const pct = document.createElement("span");
      pct.className = "extra-pct";
      pct.textContent = `${Math.round(ch.volume)}%`;

      const db = document.createElement("span");
      db.className = "extra-db";
      db.textContent = formatDb(ch.volumeDb);

      const muteBtn = document.createElement("button");
      muteBtn.type = "button";
      muteBtn.className = "extra-btn" + (ch.muted ? " is-active" : "");
      muteBtn.textContent = "M";
      muteBtn.title = "Mute output";
      muteBtn.addEventListener("click", () => {
        apiPost("/api/output-device", { deviceId: ch.deviceId, muted: !ch.muted })
          .then((r) => r.state && renderFullState(r.state))
          .catch(() => {});
      });

      const rmBtn = document.createElement("button");
      rmBtn.type = "button";
      rmBtn.className = "extra-btn extra-rm";
      rmBtn.textContent = "×";
      rmBtn.title = "Remove from Multi-Out";
      rmBtn.addEventListener("click", () => toggleExtraDevice("output", ch.deviceId, false, ch.shortName));

      top.append(dot, name, pct, db, muteBtn, rmBtn);

      const faderWrap = document.createElement("div");
      faderWrap.className = "extra-fader-wrap";

      const faderRow = document.createElement("div");
      faderRow.className = "fader-row extra-fader-row";

      const slider = document.createElement("input");
      slider.type = "range";
      slider.min = "0";
      slider.max = "100";
      slider.step = "1";
      slider.value = String(Math.round(ch.volume));
      slider.className = "hw-slider hw-slider-sm slider-master" + (ch.muted ? " is-muted" : "");
      slider.setAttribute("aria-label", ch.name);

      faderRow.appendChild(slider);

      const vu = document.createElement("div");
      vu.className = "vu-bar vu-bar-mini";
      vu.dataset.segments = "24";
      initVuBar(vu, 24);
      renderVu(vu, `xout-${ch.deviceId}`, ch.muted ? 0 : ch.peak);

      faderWrap.append(faderRow, vu);

      let throttle = 0;
      slider.addEventListener("pointerdown", () => state.draggingExtraOut.add(ch.deviceId));
      slider.addEventListener("pointerup", () => state.draggingExtraOut.delete(ch.deviceId));
      slider.addEventListener("input", () => {
        const v = Number(slider.value);
        pct.textContent = `${v}%`;
        const now = performance.now();
        if (now - throttle >= 35) {
          throttle = now;
          apiPost("/api/output-device", { deviceId: ch.deviceId, volume: v }).catch(() => {});
        }
      });
      slider.addEventListener("change", () => {
        state.draggingExtraOut.delete(ch.deviceId);
        apiPost("/api/output-device", { deviceId: ch.deviceId, volume: Number(slider.value) })
          .then((r) => r.state && renderFullState(r.state))
          .catch(() => {});
      });

      card.addEventListener("wheel", (e) => {
        if (e.deltaY === 0) return;
        e.preventDefault();
        e.stopPropagation();
        const dir = e.deltaY < 0 ? 1 : -1;
        const step = e.shiftKey ? 1 : (e.ctrlKey ? 5 : 2);
        const cur = Number(slider.value) || 0;
        const next = Math.max(0, Math.min(100, Math.round(cur + dir * step)));
        if (next === cur) return;

        const now = performance.now();
        const key = `out:${ch.deviceId}`;
        state.wheelLockExtraOut.set(ch.deviceId, now + 300);
        slider.value = String(next);
        pct.textContent = `${next}%`;

        if (now - (state.extraWheelThrottles.get(key) || 0) >= 35) {
          state.extraWheelThrottles.set(key, now);
          apiPost("/api/output-device", { deviceId: ch.deviceId, volume: next }).catch(() => {});
        }
        clearTimeout(state.extraWheelTimers.get(key));
        state.extraWheelTimers.set(key, setTimeout(() => {
          apiPost("/api/output-device", { deviceId: ch.deviceId, volume: Number(slider.value) })
            .then((r) => {
              if (r.state && performance.now() >= (state.wheelLockExtraOut.get(ch.deviceId) || 0)) {
                renderFullState(r.state);
              }
            })
            .catch(() => {});
        }, 140));
      }, { passive: false });

      card.append(top, faderWrap);
      els.extraOutputList.appendChild(card);
    });
  }

  function renderExtraInputs(extraInputs) {
    if (!els.extraInputList) return;
    els.extraInputList.classList.toggle("is-hidden", extraInputs.length === 0);
    els.extraInputList.innerHTML = "";

    extraInputs.forEach((ch) => {
      const maxVol = Math.max(100, Math.round(Number(ch.maxVolume) || 100));
      const boostStep = Math.max(1, Number(ch.boostStepPct) || 2);
      const boosted = Math.round(ch.volume) > 100;

      const card = document.createElement("div");
      card.className = "extra-ch";
      card.dataset.deviceId = ch.deviceId;
      card.dataset.maxVolume = String(maxVol);
      card.dataset.boostStep = String(boostStep);

      const top = document.createElement("div");
      top.className = "extra-top";

      const dot = document.createElement("span");
      dot.className = "extra-dot" + (ch.muted ? "" : " is-live");

      const name = document.createElement("span");
      name.className = "extra-name";
      name.textContent = ch.name;
      name.title = ch.name;

      const pct = document.createElement("span");
      pct.className = "extra-pct is-resettable" + (boosted ? " is-boosted" : "");
      pct.textContent = `${Math.round(ch.volume)}%`;
      pct.title = "Double-click to reset to 100% (0dB)";

      const db = document.createElement("span");
      db.className = "extra-db" + (boosted ? " is-boosted" : "");
      db.textContent = formatDb(ch.volumeDb);

      const muteBtn = document.createElement("button");
      muteBtn.type = "button";
      muteBtn.className = "extra-btn" + (ch.muted ? " is-active" : "");
      muteBtn.textContent = "M";
      muteBtn.title = "Mute input";
      muteBtn.addEventListener("click", () => {
        apiPost("/api/input-device", { deviceId: ch.deviceId, muted: !ch.muted })
          .then((r) => r.state && renderFullState(r.state))
          .catch(() => {});
      });

      const rmBtn = document.createElement("button");
      rmBtn.type = "button";
      rmBtn.className = "extra-btn extra-rm";
      rmBtn.textContent = "×";
      rmBtn.title = "Remove from Multi-In";
      rmBtn.addEventListener("click", () => toggleExtraDevice("input", ch.deviceId, false, ch.shortName));

      top.append(dot, name, pct, db, muteBtn, rmBtn);

      const faderWrap = document.createElement("div");
      faderWrap.className = "extra-fader-wrap";

      const faderRow = document.createElement("div");
      faderRow.className = "fader-row extra-fader-row" + (maxVol > 100 ? " has-boost" : "");

      const unityMark = document.createElement("span");
      unityMark.className = "fader-unity-mark";
      unityMark.setAttribute("aria-hidden", "true");

      const slider = document.createElement("input");
      slider.type = "range";
      slider.min = "0";
      slider.max = String(maxVol);
      slider.step = "1";
      slider.value = String(Math.round(ch.volume));
      slider.className = "hw-slider hw-slider-sm slider-mic" +
        (ch.muted ? " is-muted" : "") +
        (boosted ? " is-boosted" : "");
      slider.setAttribute("aria-label", ch.name);
      slider.title = "Scroll to adjust · Double-click to reset to 100%";

      faderRow.append(unityMark, slider);

      const vu = document.createElement("div");
      vu.className = "vu-bar vu-bar-mini";
      vu.dataset.segments = "24";
      initVuBar(vu, 24);
      renderVu(vu, `xin-${ch.deviceId}`, ch.muted ? 0 : ch.peak);

      faderWrap.append(faderRow, vu);

      const updateBoostClasses = (v) => {
        const isB = Math.round(v) > 100;
        pct.textContent = `${Math.round(v)}%`;
        pct.classList.toggle("is-boosted", isB);
        db.classList.toggle("is-boosted", isB);
        slider.classList.toggle("is-boosted", isB);
      };

      const resetTo100 = () => {
        state.wheelLockExtraIn.delete(ch.deviceId);
        slider.value = "100";
        updateBoostClasses(100);
        db.textContent = "0dB";
        apiPost("/api/input-device", { deviceId: ch.deviceId, volume: 100 })
          .then((r) => r.state && renderFullState(r.state))
          .catch(() => {});
        showToast("IN 100% (0dB)");
      };
      slider.addEventListener("dblclick", resetTo100);
      pct.addEventListener("dblclick", resetTo100);

      let throttle = 0;
      slider.addEventListener("pointerdown", () => state.draggingExtraIn.add(ch.deviceId));
      slider.addEventListener("pointerup", () => state.draggingExtraIn.delete(ch.deviceId));
      slider.addEventListener("input", () => {
        const v = Number(slider.value);
        updateBoostClasses(v);
        const now = performance.now();
        if (now - throttle >= 35) {
          throttle = now;
          apiPost("/api/input-device", { deviceId: ch.deviceId, volume: v }).catch(() => {});
        }
      });
      slider.addEventListener("change", () => {
        state.draggingExtraIn.delete(ch.deviceId);
        apiPost("/api/input-device", { deviceId: ch.deviceId, volume: Number(slider.value) })
          .then((r) => r.state && renderFullState(r.state))
          .catch(() => {});
      });

      card.addEventListener("wheel", (e) => {
        if (e.deltaY === 0) return;
        e.preventDefault();
        e.stopPropagation();
        const dir = e.deltaY < 0 ? 1 : -1;
        const baseStep = e.shiftKey ? 1 : (e.ctrlKey ? 5 : 2);
        const cur = Number(slider.value) || 0;
        const now = performance.now();

        if (dir > 0 && cur >= maxVol && maxVol <= 100) {
          if (now - state.lastLimitToastAt > 1500) {
            state.lastLimitToastAt = now;
            showToast("MIC MAX 100% (HW 0dB)");
          }
          return;
        }

        const inBoostZone = maxVol > 100 && (cur > 100 || (cur === 100 && dir > 0));
        const step = inBoostZone ? Math.max(baseStep, boostStep) : baseStep;
        let next = cur + dir * step;
        if ((cur < 100 && next > 100) || (cur > 100 && next < 100)) {
          next = 100;
        }
        next = Math.max(0, Math.min(maxVol, Math.round(next)));
        if (next === cur) return;

        const key = `in:${ch.deviceId}`;
        state.wheelLockExtraIn.set(ch.deviceId, now + 300);
        slider.value = String(next);
        updateBoostClasses(next);

        if (now - (state.extraWheelThrottles.get(key) || 0) >= 35) {
          state.extraWheelThrottles.set(key, now);
          apiPost("/api/input-device", { deviceId: ch.deviceId, volume: next }).catch(() => {});
        }
        clearTimeout(state.extraWheelTimers.get(key));
        state.extraWheelTimers.set(key, setTimeout(() => {
          apiPost("/api/input-device", { deviceId: ch.deviceId, volume: Number(slider.value) })
            .then((r) => {
              if (r.state && performance.now() >= (state.wheelLockExtraIn.get(ch.deviceId) || 0)) {
                renderFullState(r.state);
              }
            })
            .catch(() => {});
        }, 140));
      }, { passive: false });

      card.append(top, faderWrap);
      els.extraInputList.appendChild(card);
    });
  }

  function renderSessions(sessions) {
    els.sessionCount.textContent = String(sessions.length).padStart(2, "0");
    els.mixerList.innerHTML = "";

    sessions.forEach((sess) => {
      const row = document.createElement("div");
      row.className = "app-row";
      if (sess.state === "active") row.classList.add("is-playing");
      if (!sess.isOnDefaultDevice) row.classList.add("is-stranded");
      row.dataset.sessionKey = sess.key;

      const meta = document.createElement("div");
      meta.className = "app-meta";
      meta.title = sess.name;

      const dot = document.createElement("span");
      dot.className = "app-dot";

      const name = document.createElement("span");
      name.className = "app-name";
      name.textContent = sess.name;

      meta.appendChild(dot);
      meta.appendChild(name);

      const faderCol = document.createElement("div");
      faderCol.className = "app-fader-col";

      const slider = document.createElement("input");
      slider.type = "range";
      slider.min = "0";
      slider.max = "100";
      slider.step = "1";
      slider.value = String(Math.round(sess.volume));
      slider.className = "hw-slider hw-slider-sm slider-app" + (sess.muted ? " is-muted" : "");
      slider.setAttribute("aria-label", sess.name);

      const vu = document.createElement("div");
      vu.className = "vu-bar vu-bar-mini";
      vu.dataset.segments = "28";
      initVuBar(vu, 28);
      renderVu(vu, `sess-${sess.key}`, sess.muted ? 0 : sess.peak);

      faderCol.appendChild(slider);
      faderCol.appendChild(vu);

      const pct = document.createElement("span");
      pct.className = "app-pct";
      pct.textContent = `${Math.round(sess.volume)}%`;

      let throttle = 0;
      slider.addEventListener("pointerdown", () => state.draggingSession.add(sess.key));
      slider.addEventListener("pointerup", () => state.draggingSession.delete(sess.key));
      slider.addEventListener("input", () => {
        const v = Number(slider.value);
        pct.textContent = `${v}%`;
        const now = performance.now();
        if (now - throttle >= 40) {
          throttle = now;
          apiPost("/api/session", { key: sess.key, volume: v }).catch(() => {});
        }
      });
      slider.addEventListener("change", () => {
        state.draggingSession.delete(sess.key);
        apiPost("/api/session", { key: sess.key, volume: Number(slider.value) })
          .then((r) => r.state && renderFullState(r.state))
          .catch(() => {});
      });

      const muteBtn = document.createElement("button");
      muteBtn.type = "button";
      muteBtn.className = "hw-btn app-m-btn" + (sess.muted ? " is-active" : "");
      muteBtn.innerHTML = '<span class="px">M</span>';
      muteBtn.addEventListener("click", () => {
        apiPost("/api/session", { key: sess.key, muted: !sess.muted })
          .then((r) => r.state && renderFullState(r.state))
          .catch(() => {});
      });

      row.appendChild(meta);
      row.appendChild(faderCol);
      row.appendChild(pct);
      row.appendChild(muteBtn);
      els.mixerList.appendChild(row);
    });
  }

  // =========================================================================
  // Live SSE Meter Tick
  // =========================================================================

  function applyMeterTick(tick) {
    const now = performance.now();
    renderVu(els.masterVuL, "master-L", tick.masterMuted ? 0 : tick.masterPeakL);
    renderVu(els.masterVuR, "master-R", tick.masterMuted ? 0 : tick.masterPeakR);
    renderVu(els.micVu, "mic", tick.micMuted ? 0 : tick.micPeak);

    if (!state.draggingMaster && now >= state.wheelLockMasterUntil) {
      const pctText = `${Math.round(tick.masterVolume)}%`;
      els.masterPct.textContent = pctText;
      els.hdrVol.textContent = tick.masterMuted ? "MUTE" : pctText;
      els.masterDb.textContent = formatDb(tick.masterVolumeDb);
      els.masterSlider.value = String(Math.round(tick.masterVolume));
      els.masterSlider.classList.toggle("is-muted", !!tick.masterMuted);
      els.masterMuteBtn.classList.toggle("is-active", !!tick.masterMuted);
      els.masterDimBtn.classList.toggle("is-active", !!tick.masterDimmed);
    }

    if (!state.draggingMic && now >= state.wheelLockMicUntil) {
      applyMicBoostUi(
        tick.micVolume,
        tick.micVolumeDb,
        tick.micMaxVolume ?? state.micMaxVolume,
        tick.micBoostStepPct ?? state.micBoostStepPct,
        tick.micBoostMode ?? state.micBoostMode
      );
      els.micSlider.value = String(Math.round(tick.micVolume));
      els.micSlider.classList.toggle("is-muted", !!tick.micMuted);
      els.micMuteBtn.classList.toggle("is-active", !!tick.micMuted);
      els.micLiveTag.classList.toggle("is-muted", !!tick.micMuted);
      els.micLiveText.textContent = tick.micMuted ? "MUTE" : "LIVE";
      els.micProbeBtn.classList.toggle("is-active", !!tick.micProbeActive);
    }

    const extraOutTicks = tick.extraOutputTicks || {};
    els.extraOutputList?.querySelectorAll(".extra-ch").forEach((card) => {
      const id = card.dataset.deviceId;
      const t = id && extraOutTicks[id];
      if (!t) return;
      const vu = card.querySelector(".vu-bar");
      if (vu) renderVu(vu, `xout-${id}`, t.muted ? 0 : t.peak);
      const dot = card.querySelector(".extra-dot");
      if (dot) dot.classList.toggle("is-live", !!t.routingActive);
      const muteBtn = card.querySelector(".extra-btn:not(.extra-rm)");
      if (muteBtn) muteBtn.classList.toggle("is-active", !!t.muted);
      const slider = card.querySelector(".hw-slider");
      if (slider) slider.classList.toggle("is-muted", !!t.muted);

      if (!state.draggingExtraOut.has(id) && now >= (state.wheelLockExtraOut.get(id) || 0)) {
        if (slider) slider.value = String(Math.round(t.volume));
        const pct = card.querySelector(".extra-pct");
        if (pct) pct.textContent = `${Math.round(t.volume)}%`;
        const db = card.querySelector(".extra-db");
        if (db) db.textContent = formatDb(t.volumeDb);
      }
    });

    const extraInTicks = tick.extraInputTicks || {};
    els.extraInputList?.querySelectorAll(".extra-ch").forEach((card) => {
      const id = card.dataset.deviceId;
      const t = id && extraInTicks[id];
      if (!t) return;
      const vu = card.querySelector(".vu-bar");
      if (vu) renderVu(vu, `xin-${id}`, t.muted ? 0 : t.peak);
      const dot = card.querySelector(".extra-dot");
      if (dot) dot.classList.toggle("is-live", !t.muted);
      const muteBtn = card.querySelector(".extra-btn:not(.extra-rm)");
      if (muteBtn) muteBtn.classList.toggle("is-active", !!t.muted);
      const slider = card.querySelector(".hw-slider");
      if (slider) slider.classList.toggle("is-muted", !!t.muted);

      if (!state.draggingExtraIn.has(id) && now >= (state.wheelLockExtraIn.get(id) || 0)) {
        const rounded = Math.round(t.volume);
        const boosted = rounded > 100;
        if (slider) {
          slider.value = String(rounded);
          slider.classList.toggle("is-boosted", boosted);
        }
        const pct = card.querySelector(".extra-pct");
        if (pct) {
          pct.textContent = `${rounded}%`;
          pct.classList.toggle("is-boosted", boosted);
        }
        const db = card.querySelector(".extra-db");
        if (db) {
          db.textContent = formatDb(t.volumeDb);
          db.classList.toggle("is-boosted", boosted);
        }
      }
    });

    const peaks = tick.sessionPeaks || {};
    els.mixerList.querySelectorAll(".app-row").forEach((row) => {
      const key = row.dataset.sessionKey;
      const vu = row.querySelector(".vu-bar");
      if (key && vu) renderVu(vu, `sess-${key}`, peaks[key] || 0);
    });

    if (
      tick.stateVersion &&
      tick.stateVersion !== state.stateVersion &&
      !state.refreshPending &&
      !state.draggingMaster &&
      !state.draggingMic &&
      state.draggingSession.size === 0 &&
      state.draggingExtraOut.size === 0 &&
      state.draggingExtraIn.size === 0
    ) {
      state.refreshPending = true;
      loadFullState().finally(() => {
        state.refreshPending = false;
      });
    }
  }

  function connectStream() {
    if (state.sse) {
      state.sse.close();
      state.sse = null;
    }
    const es = new EventSource("/api/stream");
    state.sse = es;
    es.onopen = () => els.connBox.classList.remove("is-warn");
    es.onmessage = (ev) => {
      try { applyMeterTick(JSON.parse(ev.data)); } catch {}
    };
    es.onerror = () => {
      els.connBox.classList.add("is-warn");
      es.close();
      setTimeout(connectStream, 1500);
    };
  }

  // =========================================================================
  // Actions
  // =========================================================================

  async function loadFullState() {
    try {
      const data = await apiGet("/api/state");
      renderFullState(data);
    } catch {
      els.connBox.classList.add("is-warn");
    }
  }

  async function switchDevice(flow, deviceId, shortName) {
    try {
      const res = await apiPost("/api/switch", { flow, deviceId });
      if (res.state) renderFullState(res.state);
      showToast(`${flow === "output" ? "OUT" : "IN"} > ${shortName}`);
    } catch (e) {
      showToast(e.message);
    }
  }

  async function toggleExtraDevice(flow, deviceId, enabled, shortName) {
    try {
      const endpoint = flow === "output" ? "/api/multi-output" : "/api/multi-input";
      const res = await apiPost(endpoint, { deviceId, enabled });
      if (res.state) renderFullState(res.state);
      const tag = flow === "output" ? "MULTI-OUT" : "MULTI-IN";
      showToast(`${tag} ${enabled ? "+" : "-"} ${shortName}`);
    } catch (e) {
      showToast(e.message);
    }
  }

  async function syncAllApps() {
    try {
      const res = await apiPost("/api/sync");
      if (res.state) renderFullState(res.state);
      showToast("SYNC OK");
    } catch (e) {
      showToast(e.message);
    }
  }

  async function toggleSyncSetting() {
    const next = !(state.full?.policySync?.syncAllApps ?? true);
    try {
      const res = await apiPost("/api/settings", { syncAllApps: next });
      if (res.state) renderFullState(res.state);
    } catch {}
  }

  async function applyPreset(id) {
    try {
      const res = await apiPost(`/api/presets/${encodeURIComponent(id)}/apply`);
      if (res.state) renderFullState(res.state);
      showToast("PRESET OK");
    } catch (e) {
      showToast(e.message);
    }
  }

  async function deletePreset(id) {
    try {
      const res = await apiDelete(`/api/presets/${encodeURIComponent(id)}`);
      if (res.state) renderFullState(res.state);
    } catch {}
  }

  function renderUpdateBadge(upd) {
    if (!els.updBadge || !upd) return;
    state.updateInfo = upd;

    if (upd.status === "available" && upd.availableVersion) {
      els.updBadge.textContent = `[UPD ${upd.availableVersion}]`;
      els.updBadge.title = `Update from ${upd.currentVersion} to ${upd.availableVersion} and restart`;
      els.updBadge.disabled = false;
      els.updBadge.classList.remove("is-hidden");
      stopUpdateProgressPoll();
    } else if (upd.status === "downloading") {
      const pct = Math.max(0, Math.min(100, Number(upd.downloadProgress) || 0));
      els.updBadge.textContent = `[DL ${pct}%]`;
      els.updBadge.title = upd.message || "Downloading update...";
      els.updBadge.disabled = true;
      els.updBadge.classList.remove("is-hidden");
      startUpdateProgressPoll();
    } else if (upd.status === "ready") {
      els.updBadge.textContent = "[RESTART]";
      els.updBadge.title = "Applying update and restarting...";
      els.updBadge.disabled = true;
      els.updBadge.classList.remove("is-hidden");
      stopUpdateProgressPoll();
    } else {
      els.updBadge.classList.add("is-hidden");
      els.updBadge.disabled = false;
      stopUpdateProgressPoll();
    }
  }

  function startUpdateProgressPoll() {
    if (state.updatePollTimer) return;
    state.updatePollTimer = setInterval(async () => {
      try {
        const upd = await apiGet("/api/update");
        renderUpdateBadge(upd);
        if (upd.status === "error") {
          stopUpdateProgressPoll();
          showToast(upd.message || "UPDATE FAILED");
        }
      } catch {
        stopUpdateProgressPoll();
      }
    }, 500);
  }

  function stopUpdateProgressPoll() {
    if (state.updatePollTimer) {
      clearInterval(state.updatePollTimer);
      state.updatePollTimer = null;
    }
  }

  async function refreshUpdateStatus() {
    try {
      const upd = await apiGet("/api/update");
      renderUpdateBadge(upd);
    } catch {}
  }

  async function triggerApplyUpdate() {
    if (!els.updBadge || els.updBadge.disabled) return;
    els.updBadge.disabled = true;
    els.updBadge.textContent = "[DL 0%]";
    try {
      const res = await apiPost("/api/update/apply");
      if (res.update) renderUpdateBadge(res.update);
      startUpdateProgressPoll();
      showToast("DOWNLOADING UPDATE...");
    } catch (e) {
      els.updBadge.disabled = false;
      showToast(e.message || "UPDATE FAILED");
      refreshUpdateStatus();
    }
  }

  function showPresetForm(show) {
    els.presetForm.classList.toggle("is-hidden", !show);
    els.presetAddBtn.classList.toggle("is-hidden", show);
    if (show) {
      els.presetNameInput.value = "";
      els.presetNameInput.focus();
    }
  }

  function bindEvents() {
    els.updBadge?.addEventListener("click", triggerApplyUpdate);
    els.syncToggleBtn.addEventListener("click", toggleSyncSetting);
    els.syncNowBtn.addEventListener("click", syncAllApps);

    els.pinBtn.addEventListener("click", () => {
      state.pinned = !state.pinned;
      els.pinBtn.classList.toggle("is-active", state.pinned);
      apiPost("/api/window", { pinned: state.pinned }).catch(() => {});
    });

    els.closeBtn.addEventListener("click", () => {
      playDeckAnim("close");
      apiPost("/api/window", { action: "hide" }).catch(() => {});
    });

    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape") {
        if (!els.presetForm.classList.contains("is-hidden")) {
          showPresetForm(false);
          return;
        }
        playDeckAnim("close");
        apiPost("/api/window", { action: "hide" }).catch(() => {});
      }
    });

    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.addEventListener("message", (ev) => {
        if (ev.data === "deck:open") {
          playDeckAnim("open");
          refreshUpdateStatus();
        } else if (ev.data === "deck:close") {
          playDeckAnim("close");
        }
      });
    }

    els.presetAddBtn.addEventListener("click", () => showPresetForm(true));
    els.presetCancelBtn.addEventListener("click", () => showPresetForm(false));
    els.presetForm.addEventListener("submit", async (e) => {
      e.preventDefault();
      const name = els.presetNameInput.value.trim();
      if (!name) return;
      try {
        const res = await apiPost("/api/presets", { name });
        showPresetForm(false);
        if (res.state) renderFullState(res.state);
        showToast(`SAVED ${name}`);
      } catch (err) {
        showToast(err.message);
      }
    });

    // Master fader
    let masterThrottle = 0;
    els.masterSlider.addEventListener("pointerdown", () => { state.draggingMaster = true; });
    els.masterSlider.addEventListener("pointerup", () => { state.draggingMaster = false; });
    els.masterSlider.addEventListener("input", () => {
      const v = Number(els.masterSlider.value);
      els.masterPct.textContent = `${v}%`;
      els.hdrVol.textContent = `${v}%`;
      const now = performance.now();
      if (now - masterThrottle >= 35) {
        masterThrottle = now;
        apiPost("/api/master", { volume: v }).catch(() => {});
      }
    });
    els.masterSlider.addEventListener("change", () => {
      state.draggingMaster = false;
      apiPost("/api/master", { volume: Number(els.masterSlider.value) })
        .then((r) => r.state && renderFullState(r.state))
        .catch(() => {});
    });

    els.masterMuteBtn.addEventListener("click", () => {
      apiPost("/api/master", { muted: !(state.full?.master?.muted ?? false) })
        .then((r) => r.state && renderFullState(r.state))
        .catch(() => {});
    });

    els.masterDimBtn.addEventListener("click", () => {
      apiPost("/api/master", { dimmed: !(state.full?.master?.dimmed ?? false) })
        .then((r) => r.state && renderFullState(r.state))
        .catch(() => {});
    });

    // Mic fader
    let micThrottle = 0;
    els.micSlider.addEventListener("pointerdown", () => { state.draggingMic = true; });
    els.micSlider.addEventListener("pointerup", () => { state.draggingMic = false; });
    els.micSlider.addEventListener("input", () => {
      const v = Number(els.micSlider.value);
      applyMicBoostUi(v, null, state.micMaxVolume, state.micBoostStepPct, state.micBoostMode);
      const now = performance.now();
      if (now - micThrottle >= 35) {
        micThrottle = now;
        apiPost("/api/mic", { volume: v }).catch(() => {});
      }
    });
    els.micSlider.addEventListener("change", () => {
      state.draggingMic = false;
      apiPost("/api/mic", { volume: Number(els.micSlider.value) })
        .then((r) => r.state && renderFullState(r.state))
        .catch(() => {});
    });

    const resetMicToDefault = () => {
      state.wheelLockMicUntil = 0;
      els.micSlider.value = "100";
      applyMicBoostUi(100, 0, state.micMaxVolume, state.micBoostStepPct, state.micBoostMode);
      apiPost("/api/mic", { volume: 100 })
        .then((r) => r.state && renderFullState(r.state))
        .catch(() => {});
      showToast("MIC 100% (0dB)");
    };
    els.micSlider.addEventListener("dblclick", resetMicToDefault);
    els.micPct.addEventListener("dblclick", resetMicToDefault);

    // Mouse wheel volume control for OUT & IN panels
    const isScrollableDeviceList = (target) => {
      const list = target?.closest?.(".device-list");
      return !!list && list.scrollHeight > list.clientHeight + 1;
    };

    const handleMasterWheel = (e) => {
      if (e.deltaY === 0 || isScrollableDeviceList(e.target) || e.target?.closest?.(".extra-ch")) return;
      e.preventDefault();
      const dir = e.deltaY < 0 ? 1 : -1;
      const step = e.shiftKey ? 1 : (e.ctrlKey ? 5 : 2);
      const cur = Number(els.masterSlider.value) || 0;
      const next = Math.max(0, Math.min(100, Math.round(cur + dir * step)));
      if (next === cur) return;

      const now = performance.now();
      state.wheelLockMasterUntil = now + 300;
      els.masterSlider.value = String(next);
      els.masterPct.textContent = `${next}%`;
      if (!(state.full?.master?.muted)) {
        els.hdrVol.textContent = `${next}%`;
      }

      if (now - state.masterWheelThrottle >= 35) {
        state.masterWheelThrottle = now;
        apiPost("/api/master", { volume: next }).catch(() => {});
      }
      clearTimeout(state.masterWheelCommitTimer);
      state.masterWheelCommitTimer = setTimeout(() => {
        apiPost("/api/master", { volume: Number(els.masterSlider.value) })
          .then((r) => {
            if (r.state && performance.now() >= state.wheelLockMasterUntil) {
              renderFullState(r.state);
            }
          })
          .catch(() => {});
      }, 140);
    };

    const handleMicWheel = (e) => {
      if (e.deltaY === 0 || isScrollableDeviceList(e.target) || e.target?.closest?.(".extra-ch")) return;
      e.preventDefault();
      const dir = e.deltaY < 0 ? 1 : -1;
      const baseStep = e.shiftKey ? 1 : (e.ctrlKey ? 5 : 2);
      const cur = Number(els.micSlider.value) || 0;
      const maxVol = state.micMaxVolume || 100;
      const now = performance.now();

      if (dir > 0 && cur >= maxVol && maxVol <= 100) {
        if (now - state.lastLimitToastAt > 1500) {
          state.lastLimitToastAt = now;
          showToast("MIC MAX 100% (HW 0dB)");
        }
        return;
      }

      const inBoostZone = maxVol > 100 && (cur > 100 || (cur === 100 && dir > 0));
      const step = inBoostZone ? Math.max(baseStep, state.micBoostStepPct || 2) : baseStep;
      let next = cur + dir * step;
      // Snap cleanly at 100% unity gain when crossing it
      if ((cur < 100 && next > 100) || (cur > 100 && next < 100)) {
        next = 100;
      }
      next = Math.max(0, Math.min(maxVol, Math.round(next)));
      if (next === cur) return;

      state.wheelLockMicUntil = now + 300;
      els.micSlider.value = String(next);
      applyMicBoostUi(next, null, maxVol, state.micBoostStepPct, state.micBoostMode);

      if (now - state.micWheelThrottle >= 35) {
        state.micWheelThrottle = now;
        apiPost("/api/mic", { volume: next }).catch(() => {});
      }
      clearTimeout(state.micWheelCommitTimer);
      state.micWheelCommitTimer = setTimeout(() => {
        apiPost("/api/mic", { volume: Number(els.micSlider.value) })
          .then((r) => {
            if (r.state && performance.now() >= state.wheelLockMicUntil) {
              renderFullState(r.state);
            }
          })
          .catch(() => {});
      }, 140);
    };

    els.outputPanel?.addEventListener("wheel", handleMasterWheel, { passive: false });
    els.hdrVol?.addEventListener("wheel", handleMasterWheel, { passive: false });
    els.inputPanel?.addEventListener("wheel", handleMicWheel, { passive: false });

    els.micMuteBtn.addEventListener("click", () => {
      apiPost("/api/mic", { muted: !(state.full?.mic?.muted ?? false) })
        .then((r) => r.state && renderFullState(r.state))
        .catch(() => {});
    });

    els.micProbeBtn.addEventListener("click", () => {
      apiPost("/api/mic", { probe: !(state.full?.mic?.probeActive ?? false) })
        .then((r) => r.state && renderFullState(r.state))
        .catch(() => {});
    });
  }

  // Boot
  initVuBar(els.masterVuL, 32);
  initVuBar(els.masterVuR, 32);
  initVuBar(els.micVu, 32);
  bindEvents();
  playDeckAnim("open");
  apiGet("/api/window")
    .then((w) => {
      state.pinned = !!w.pinned;
      els.pinBtn.classList.toggle("is-active", state.pinned);
    })
    .catch(() => {});
  loadFullState().then(connectStream);
  refreshUpdateStatus();
  setTimeout(refreshUpdateStatus, 7500);
})();
