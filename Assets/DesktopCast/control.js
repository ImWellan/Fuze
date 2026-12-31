(() => {
  "use strict";
  const labels = {
    fr: {intro:"La télé lit la vidéo directement depuis ce PC. Laissez Fuze ouvert pendant la diffusion.",
      quality:"Qualité de diffusion", auto:"Automatique · original en priorité", stable:"Diffusion stable · 1080p puis 720p",
      q1080:"Commencer en 1080p", q720:"Commencer en 720p",
      hint:"Le mode stable prépare plus de vidéo à l’avance. La qualité ne descend pas sous 720p.",
      connect:"Choisir un Chromecast", early:"Lire la partie prête", stop:"Arrêter", search:"Recherche de Chromecast…",
      none:"Aucun Chromecast détecté. Vérifiez que Chrome et la télé sont sur le même réseau.",
      expired:"Le lien a expiré. Revenez dans Fuze pour relancer la diffusion.",
      unavailable:"Google Cast n’est pas disponible dans ce navigateur.", select:"Choisissez votre télé dans Chrome.",
      prepare:"Préparation de la vidéo", sending:"Démarrage sur la télé…", playing:"Diffusion en cours",
      failed:"Impossible de démarrer. Vérifiez le réseau, puis réessayez en 720p.",
      stopped:"Diffusion arrêtée. Revenez dans Fuze pour lancer une nouvelle diffusion.",
      pause:"Pause", play:"Lire", seek:"Position de lecture", ready:"Chromecast détecté. Vous pouvez choisir la télé.",
      disconnected:"Chromecast déconnecté. Choisissez de nouveau votre télé.", original:"Original"},
    en: {intro:"The TV plays video from this PC without mirroring the screen. Keep Fuze open.",
      quality:"Streaming quality", auto:"Automatic · try original first", stable:"Stable streaming · 1080p then 720p",
      q1080:"Start at 1080p", q720:"Start at 720p",
      hint:"Stable mode buffers more video ahead. Quality won’t drop below 720p.",
      connect:"Choose a Chromecast", early:"Play the prepared portion", stop:"Stop", search:"Looking for Chromecast…",
      none:"No Chromecast detected. Check that Chrome and the TV are on the same network.",
      expired:"The link has expired. Return to Fuze to cast again.",
      unavailable:"Google Cast is not available in this browser.", select:"Choose your TV in Chrome.",
      prepare:"Preparing video", sending:"Starting playback on the TV…", playing:"Casting",
      failed:"Could not start playback. Check the network, then try again at 720p.",
      stopped:"Casting stopped. Return to Fuze to start casting again.",
      pause:"Pause", play:"Play", seek:"Playback position", ready:"Chromecast found. You can choose a TV.",
      disconnected:"Chromecast disconnected. Choose your TV again.", original:"Original"}
  };
  const el = id => document.getElementById(id);
  let copy = labels[navigator.language.toLowerCase().startsWith("fr") ? "fr" : "en"];
  let data, sdk, remote, controls, generation = 0, working = false, started = false;
  let activeId = "", mediaWasPlaying = false, earlyRequested = false, stopped = false;
  let stopRequest = null, preparationAbort = null;
  const hls = "application/vnd.apple.mpegurl";
  const assets = { "1080p":"1080.m3u8", "720p":"720.m3u8" };
  const message = key => { el("status").textContent = copy[key]; };

  function translate() {
    document.documentElement.lang = copy === labels.fr ? "fr" : "en";
    for (const [id, key] of [["intro","intro"], ["quality-label","quality"], ["quality-hint","hint"],
        ["connect","connect"], ["early","early"], ["stop","stop"], ["toggle","pause"], ["seek-label","seek"]]) {
      el(id).textContent = copy[key];
    }
    el("quality").replaceChildren(...[["auto","auto"], ["stable","stable"], ["1080p","q1080"], ["720p","q720"]].map(([v,k]) => new Option(copy[k], v)));
  }
  async function control(path, { method = "GET", signal } = {}) {
    const response = await fetch(path, { method, headers: {"X-Fuze-Desktop":"1"}, credentials:"omit",
      cache:"no-store", redirect:"error", signal });
    if (!response.ok) throw new Error(String(response.status));
    return response.status === 204 ? null : response.json();
  }
  function busy(value) {
    working = value;
    el("connect").disabled = value || started || stopped || !sdk || sdk.getCastState() === cast.framework.CastState.NO_DEVICES_AVAILABLE;
    el("quality").disabled = value || started || stopped || !sdk;
    el("stop").disabled = stopped || (!value && !started);
  }
  function showDevices() {
    if (!sdk || stopped || working || started) return;
    busy(false);
    message(sdk.getCastState() === cast.framework.CastState.NO_DEVICES_AVAILABLE ? "none" : "ready");
  }
  const format = value => {
    const total = Math.floor(Math.max(0, Number(value) || 0));
    const mm = Math.floor(total / 60) % 60, ss = String(total % 60).padStart(2, "0");
    return total < 3600 ? mm + ":" + ss : Math.floor(total / 3600) + ":" + String(mm).padStart(2, "0") + ":" + ss;
  };
  function playbackState() {
    if (started && !remote?.isConnected) {
      activeId = "";
      started = false;
      stopRequest = null;
      el("playback").hidden = true;
      busy(false);
      message("disconnected");
      return;
    }
    if (!started || !remote || remote.mediaInfo?.contentId !== activeId) {
      el("playback").hidden = true;
      return;
    }
    const length = data.durationMilliseconds > 0 ? data.durationMilliseconds / 1000 : remote.duration;
    const time = remote.currentTime;
    el("playback").hidden = false;
    el("seek").max = String(Math.max(1, Math.floor(length || 0)));
    if (!el("seek").matches(":active")) el("seek").value = String(Math.max(0, time || 0));
    el("seek").disabled = !remote.canSeek;
    el("time").textContent = format(time) + " / " + format(length);
    el("toggle").textContent = copy[remote.isPaused ? "play" : "pause"];
    if (!mediaWasPlaying && remote.playerState === chrome.cast.media.PlayerState.PLAYING) {
      mediaWasPlaying = true;
      void control("playing", { method:"POST" }).catch(() => {});
    }
    const level = remote.mediaInfo.customData?.fuzeLevel;
    if (mediaWasPlaying) el("status").textContent =
      copy.playing + (level === "original" ? " · " + copy.original : level === "1080p" || level === "720p" ? " · " + level : "");
  }
  const wait = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));
  async function prepare(profile, stable, request) {
    const limit = Date.now() + 25 * 60 * 1000;
    while (request === generation && Date.now() < limit) {
      let progress;
      try { progress = await control("prepare/" + profile, { method:"POST", signal:preparationAbort.signal }); }
      catch (error) {
        if (request !== generation || error.message !== "429") throw error;
        message("prepare");
        await wait(2000);
        continue;
      }
      if (request !== generation) throw new Error("cancelled");
      const pct = progress.percent;
      el("progress").hidden = false;
      if (pct < 0) el("progress").removeAttribute("value"); else el("progress").value = pct;
      el("status").textContent = copy.prepare + " · " + profile + (pct < 0 ? "" : " · " + pct + " %");
      const ahead = progress.availableMilliseconds - data.positionMilliseconds;
      const early = progress.canStart && (!stable || ahead >= 15000);
      el("early").hidden = !early || progress.complete;
      if (progress.complete || (early && earlyRequested)) return;
      await wait(1500);
    }
    throw new Error("conversion stopped");
  }
  async function load(session, level, stable, request) {
    const mime = level === "original" ? data.originalMime : hls;
    const part = level === "original" ? (mime === "video/webm" ? "original.webm" : "original.mp4") : assets[level];
    if (level !== "original") await prepare(level, stable, request);
    if (request !== generation) throw new Error("cancelled");
    el("early").hidden = el("progress").hidden = true;
    message("sending");
    const url = data.base + part;
    const info = new chrome.cast.media.MediaInfo(url, mime);
    info.streamType = chrome.cast.media.StreamType.BUFFERED;
    if (data.durationMilliseconds > 0) info.duration = data.durationMilliseconds / 1000;
    if (level !== "original") {
      info.hlsSegmentFormat = chrome.cast.media.HlsSegmentFormat.TS;
      info.hlsVideoSegmentFormat = chrome.cast.media.HlsVideoSegmentFormat.MPEG2_TS;
    }
    info.metadata = new chrome.cast.media.MovieMediaMetadata();
    info.metadata.title = data.title;
    info.customData = {fuzeBase:data.base, fuzeLevel:level, fuzeDurationMs:data.durationMilliseconds, fuzeStable:stable};
    const load = new chrome.cast.media.LoadRequest(info);
    load.currentTime = data.positionMilliseconds / 1000;
    load.autoplay = true;
    stopRequest = session;
    await session.loadMedia(load);
    if (request !== generation) return;
    activeId = url;
    started = true;
    busy(false);
    playbackState();
  }
  el("connect").onclick = async () => {
    if (!sdk || working || started || stopped) return;
    const request = ++generation;
    preparationAbort = new AbortController();
    earlyRequested = mediaWasPlaying = false;
    const mode = el("quality").value;
    message("select");
    busy(true);
    try {
      // requestSession needs the original browser click, before async work.
      await sdk.requestSession();
      if (request !== generation) return;
      const session = sdk.getCurrentSession();
      if (!session) throw new Error("missing selection");
      const levels = mode === "720p" ? ["720p"] : mode === "auto" && data.originalMime ?
        ["original","1080p","720p"] : ["1080p","720p"];
      for (const [index, level] of levels.entries()) {
        if (request !== generation) return;
        try { await load(session, level, mode === "stable", request); return; }
        catch (error) { if (index === levels.length - 1) throw error; }
      }
    } catch (error) {
      if (request !== generation) return;
      el("early").hidden = el("progress").hidden = true;
      busy(false);
      if (String(error).toLowerCase().includes("cancel")) showDevices(); else message("failed");
    }
  };
  el("early").onclick = () => { earlyRequested = true; el("early").hidden = true; };
  el("stop").onclick = () => {
    ++generation;
    stopped = true;
    preparationAbort?.abort();
    if (stopRequest && sdk.getCurrentSession() === stopRequest) sdk.endCurrentSession(true);
    void control("release", { method:"POST" }).catch(() => {});
    el("early").hidden = el("progress").hidden = el("playback").hidden = true;
    busy(false);
    message("stopped");
  };
  el("toggle").onclick = () => { if (started && remote.mediaInfo?.contentId === activeId) controls.playOrPause(); };
  el("seek").onchange = () => {
    if (started && remote.canSeek && remote.mediaInfo?.contentId === activeId) {
      remote.currentTime = Number(el("seek").value);
      controls.seek();
    }
  };
  translate();
  message("search");
  control("state").then(state => {
    data = state;
    copy = state.french ? labels.fr : labels.en;
    translate();
    el("title").textContent = data.title || "Chromecast";
    message("search");
    const timeout = setTimeout(() => { if (!sdk && !stopped) message("unavailable"); }, 15000);
    window.__onGCastApiAvailable = available => {
      clearTimeout(timeout);
      if (!available) { message("unavailable"); return; }
      try {
        const instance = cast.framework.CastContext.getInstance();
        instance.setOptions({receiverApplicationId:"7C1C934A", autoJoinPolicy:chrome.cast.AutoJoinPolicy.TAB_AND_ORIGIN_SCOPED});
        remote = new cast.framework.RemotePlayer();
        controls = new cast.framework.RemotePlayerController(remote);
        sdk = instance;
        controls.addEventListener(cast.framework.RemotePlayerEventType.ANY_CHANGE, playbackState);
        sdk.addEventListener(cast.framework.CastContextEventType.CAST_STATE_CHANGED, showDevices);
        showDevices();
      } catch { message("unavailable"); }
    };
    const script = document.createElement("script");
    script.src = "https://www.gstatic.com/cv/js/sender/v1/cast_sender.js?loadCastFramework=1";
    script.onerror = () => { clearTimeout(timeout); message("unavailable"); };
    document.head.append(script);
  }).catch(() => message("expired"));
})();
