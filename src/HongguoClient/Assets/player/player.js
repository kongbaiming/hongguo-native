// 哔哩哔哩风格：画面全铺 + 底栏悬停浮层；点击画面播/停。宿主只收业务消息。
(function () {
  const video = document.getElementById("video");
  const chrome = document.getElementById("chrome");
  const seek = document.getElementById("seek");
  const btnPlay = document.getElementById("btnPlay");
  const btnPrev = document.getElementById("btnPrev");
  const btnNext = document.getElementById("btnNext");
  const btnMute = document.getElementById("btnMute");
  const btnDanmaku = document.getElementById("btnDanmaku");
  const btnEpisodes = document.getElementById("btnEpisodes");
  const btnPip = document.getElementById("btnPip");
  const btnFs = document.getElementById("btnFs");
  const btnExit = document.getElementById("btnExit");
  const timeLabel = document.getElementById("time");
  const volume = document.getElementById("volume");
  const speed = document.getElementById("speed");
  const quality = document.getElementById("quality");
  const centerHint = document.getElementById("centerHint");
  const stage = document.getElementById("stage");

  let hls = null;
  let origin = 0;
  let token = 0;
  let opened = false;
  let clickTimer = 0;
  let retryTimer = 0;
  let hideTimer = 0;
  let fragStarted = false;
  let fragLoaded = 0;
  let mediaAttached = false;
  let scrubbing = false;
  let danmakuOn = true;
  let beginHandler = null;
  let timeDirty = false;

  function post(message) {
    try { window.chrome.webview.postMessage(message); } catch (e) { /* host gone */ }
  }

  function log(text) {
    post({ type: "log", message: String(text).slice(0, 300), token: token });
  }

  function clock(seconds) {
    if (!Number.isFinite(seconds) || seconds < 0) seconds = 0;
    const m = Math.floor(seconds / 60);
    const s = Math.floor(seconds % 60);
    return String(m).padStart(2, "0") + ":" + String(s).padStart(2, "0");
  }

  function showChrome(sticky) {
    chrome.classList.add("show");
    clearTimeout(hideTimer);
    if (!sticky && !video.paused) {
      hideTimer = setTimeout(function () { chrome.classList.remove("show"); }, 2200);
    }
  }

  function syncPlayButton() {
    btnPlay.textContent = video.paused ? "播放" : "暂停";
    centerHint.textContent = video.paused ? "▶" : "❚❚";
  }

  function syncTimeUi() {
    if (scrubbing) return;
    const duration = Number.isFinite(video.duration) ? video.duration : 0;
    const current = video.currentTime || 0;
    seek.max = 1000;
    seek.value = duration > 0 ? Math.round((current / duration) * 1000) : 0;
    timeLabel.textContent = clock(current) + " / " + (duration > 0.5 ? clock(duration) : "--:--");
  }

  function flashHint() {
    centerHint.classList.add("show");
    setTimeout(function () { centerHint.classList.remove("show"); }, 420);
  }

  function togglePlay() {
    if (video.paused) {
      video.play().catch(function (error) {
        log("手动 play() 被拒 " + (error && error.name) + ": " + (error && error.message));
      });
    } else {
      video.pause();
    }
    flashHint();
    syncPlayButton();
    showChrome(false);
  }

  function applyAudio(message) {
    if (typeof message.volume === "number") {
      video.volume = message.volume;
      volume.value = Math.round(message.volume * 100);
    }
    if (typeof message.muted === "boolean") {
      video.muted = message.muted;
      btnMute.textContent = video.muted ? "声" : "静音";
    }
    if (typeof message.rate === "number" && message.rate > 0) {
      video.playbackRate = message.rate;
      speed.value = String(message.rate);
    }
  }

  function setEpisodeLabels(pip) {
    if (btnPrev) {
      btnPrev.textContent = pip
        ? (btnPrev.getAttribute("data-pip") || "上集")
        : (btnPrev.getAttribute("data-full") || "上一集");
    }
    if (btnNext) {
      btnNext.textContent = pip
        ? (btnNext.getAttribute("data-pip") || "下集")
        : (btnNext.getAttribute("data-full") || "下一集");
    }
  }

  function shortenQualityLabels(pip) {
    if (!quality) return;
    Array.prototype.forEach.call(quality.options, function (opt) {
      if (!opt._fullLabel) opt._fullLabel = opt.textContent || "";
      if (!pip) {
        opt.textContent = opt._fullLabel;
        return;
      }
      // 小窗第二行：1080p · 1920x1080 → 1080p
      var full = opt._fullLabel;
      var short = full.split("·")[0].trim() || full;
      if (short.length > 10) short = short.slice(0, 10);
      opt.textContent = short;
    });
  }

  function applyPipLayout(pip) {
    document.body.classList.toggle("pip", !!pip);
    setEpisodeLabels(!!pip);
    shortenQualityLabels(!!pip);
    // 还原 / 关闭 / 全屏 / 选集：小窗已有 WPF 顶栏，避免底栏再挤一套
    [btnPip, btnExit, btnFs, btnEpisodes].forEach(function (el) {
      if (!el) return;
      el.classList.toggle("pip-hide", !!pip);
    });
    if (btnPip && !pip) {
      btnPip.textContent = "小窗";
      btnPip.title = "小窗播放";
    }
    if (btnExit && !pip) {
      btnExit.textContent = "退出";
      btnExit.title = "退出播放";
    }
    if (pip) {
      showChrome(true);
    }
  }

  function applyUiConfig(message) {
    if (Array.isArray(message.qualities)) {
      const current = quality.value;
      quality.innerHTML = "";
      message.qualities.forEach(function (item) {
        const opt = document.createElement("option");
        opt.value = item.id == null ? "" : String(item.id);
        opt.textContent = item.label || opt.value || "自动";
        quality.appendChild(opt);
      });
      if (message.qualityId != null) quality.value = String(message.qualityId);
      else if (current) quality.value = current;
    }
    if (typeof message.canPrev === "boolean") btnPrev.disabled = !message.canPrev;
    if (typeof message.canNext === "boolean") btnNext.disabled = !message.canNext;
    if (typeof message.danmaku === "boolean") {
      danmakuOn = message.danmaku;
      btnDanmaku.textContent = danmakuOn ? "弹" : "弹✕";
    }
    if (typeof message.pip === "boolean") {
      applyPipLayout(message.pip);
    }
  }

  function destroy() {
    opened = false;
    clearTimeout(retryTimer);
    if (beginHandler) {
      video.removeEventListener("loadedmetadata", beginHandler);
      beginHandler = null;
    }
    if (hls) { hls.destroy(); hls = null; }
    video.pause();
    video.removeAttribute("src");
    video.load();
    syncPlayButton();
    syncTimeUi();
  }

  function arm(message, start) {
    token = message.token || 0;
    origin = message.origin || 0;
    applyAudio(message);
    if (beginHandler) {
      video.removeEventListener("loadedmetadata", beginHandler);
    }
    beginHandler = function () {
      video.removeEventListener("loadedmetadata", beginHandler);
      beginHandler = null;
      if (start > 0 && Number.isFinite(video.duration) && start < video.duration - 1) {
        video.currentTime = start;
      }
      opened = true;
      timeDirty = true;
      video.play().catch(function () {
        post({ type: "state", value: "paused", token: token });
      });
      syncPlayButton();
      showChrome(true);
    };
    video.addEventListener("loadedmetadata", beginHandler);
  }

  function openFile(message) {
    destroy();
    video.src = message.url;
    arm(message, message.start || 0);
  }

  function startHls(message, mediaFirst) {
    hls = new Hls({
      enableWorker: false,
      lowLatencyMode: false,
      backBufferLength: 30,
      maxBufferLength: 30,
      manifestLoadingTimeOut: 30000,
      levelLoadingTimeOut: 30000,
      fragLoadingTimeOut: 30000,
    });

    hls.on(Hls.Events.MEDIA_ATTACHED, function () {
      mediaAttached = true;
    });
    hls.on(Hls.Events.ERROR, function (_, data) {
      const detail = (data.details || data.type || "未知") +
        (data.response ? " http=" + data.response.code : "") +
        (data.reason ? " 原因=" + data.reason : "");
      if (!data.fatal) return;
      log("hls 致命错误 " + detail);
      post({ type: "error", message: data.details || data.type || "分片出错", token: token });
      if (data.type === Hls.ErrorTypes.NETWORK_ERROR) hls.startLoad();
      else if (data.type === Hls.ErrorTypes.MEDIA_ERROR) hls.recoverMediaError();
    });
    hls.on(Hls.Events.FRAG_LOADING, function (_, data) {
      if (!fragStarted) {
        fragStarted = true;
        log("开始取分片 sn=" + (data.frag ? data.frag.sn : "?"));
      }
    });
    hls.on(Hls.Events.FRAG_LOADED, function (_, data) {
      fragLoaded += 1;
    });
    hls.on(Hls.Events.MANIFEST_PARSED, function () {
      opened = true;
      timeDirty = true;
      applyAudio(message);
      video.play().catch(function (error) {
        log("play() 被拒 " + (error && error.name) + ": " + (error && error.message));
        post({ type: "state", value: "paused", token: token });
      });
      syncPlayButton();
      showChrome(true);
    });

    if (mediaFirst) {
      hls.attachMedia(video);
      hls.loadSource(message.url);
    } else {
      hls.loadSource(message.url);
      hls.attachMedia(video);
    }

  }

  function openProgressive(message) {
    const url = String(message.url).replace(/index\.m3u8(\?.*)?$/, "all.mp4");
    destroy();
    applyAudio(message);
    opened = true;
    log("改用整段播放 可见性=" + document.visibilityState);
    post({ type: "state", value: "buffering", token: token });
    video.src = url;
    video.load();
    const playing = video.play();
    if (playing && playing.catch) {
      playing.catch(function (error) {
        log("整段地址 play() 被拒 " + (error && error.name) + ": " + (error && error.message));
      });
    }
    syncPlayButton();
    showChrome(true);

    clearTimeout(retryTimer);
    retryTimer = setTimeout(function () {
      if (video.readyState > 0) return;
      log("整段地址 1.5 秒内没有数据，交给宿主换播放器 readyState=" + video.readyState +
        " networkState=" + video.networkState + " 可见性=" + document.visibilityState);
      post({ type: "media-unavailable", token: token });
    }, 1500);
  }

  function openHls(message) {
    destroy();
    token = message.token || 0;
    origin = message.origin || 0;
    fragStarted = false;
    fragLoaded = 0;
    mediaAttached = false;
    log("收到 open-hls");
    if (!window.Hls || !Hls.isSupported()) {
      log("hls.js 不可用: " + (window.Hls ? "isSupported=false" : "Hls 未定义"));
      openProgressive(message);
      return;
    }

    try {
      if (document.visibilityState === "hidden") {
        log("页面可见性=hidden，跳过 hls.js，交给宿主系统播放器");
        post({ type: "media-unavailable", token: message.token || 0 });
        return;
      }

      applyAudio(message);
      startHls(message, false);
      clearTimeout(retryTimer);
      retryTimer = setTimeout(function () {
        if (mediaAttached || !hls) {
          if (!mediaAttached) {
            log("2.5 秒内媒体没有挂载，放弃 hls.js（可见性=" + document.visibilityState + "）");
            post({ type: "media-unavailable", token: token });
          }
          return;
        }
        if (video.readyState === 0) {
          log("媒体已挂载但 readyState=0，改试整段");
          try { openProgressive(message); }
          catch (error) {
            log("改用整段播放失败 " + (error && error.name) + ": " + (error && error.message));
            post({ type: "media-unavailable", token: token });
          }
        }
      }, 2500);
    } catch (error) {
      log("open-hls 抛出异常 " + (error && error.name) + ": " + (error && error.message));
      post({ type: "error", message: "播放页初始化失败", token: token });
    }
  }

  function rangeEnd(ranges) {
    if (!ranges || ranges.length === 0) return 0;
    return ranges.end(ranges.length - 1);
  }

  setInterval(function () {
    if (!opened) return;
    syncTimeUi();
    if (video.paused && !video.seeking && !timeDirty) return;
    timeDirty = false;
    post({
      type: "time",
      token: token,
      current: video.currentTime || 0,
      duration: Number.isFinite(video.duration) ? video.duration : 0,
      buffered: rangeEnd(video.buffered),
      seekable: rangeEnd(video.seekable),
      origin: origin,
    });
  }, 250);

  let lastProblemAt = 0;
  setInterval(function () {
    if (!hls && !opened) return;
    const problem = !!video.error || video.readyState < 2;
    if (!problem) return;
    const now = Date.now();
    if (now - lastProblemAt < 10000) return;
    lastProblemAt = now;
    const mediaError = video.error
      ? video.error.code + " " + (video.error.message || "")
      : "无";
    log("心跳 处于卡顿 hls=" + (hls ? "有" : "无") +
      " 已挂载=" + mediaAttached +
      " readyState=" + video.readyState +
      " networkState=" + video.networkState +
      " paused=" + video.paused +
      " 媒体错误=" + mediaError);
  }, 5000);

  ["loadstart", "emptied", "abort", "suspend", "stalled", "loadedmetadata", "canplay", "durationchange"]
    .forEach(function (name) {
      video.addEventListener(name, function () {
        if (name === "loadedmetadata" || name === "canplay" || name === "durationchange") {
          timeDirty = true;
        }
        syncTimeUi();
      });
    });

  video.addEventListener("play", function () {
    post({ type: "state", value: "playing", token: token });
    syncPlayButton();
    showChrome(false);
  });
  video.addEventListener("playing", function () {
    post({ type: "state", value: "playing", token: token });
    syncPlayButton();
  });
  video.addEventListener("pause", function () {
    timeDirty = true;
    post({ type: "state", value: "paused", token: token });
    syncPlayButton();
    showChrome(true);
  });
  video.addEventListener("waiting", function () { post({ type: "state", value: "buffering", token: token }); });
  video.addEventListener("ended", function () { post({ type: "state", value: "ended", token: token }); });
  video.addEventListener("error", function () {
    const code = video.error ? video.error.code : "?";
    const text = video.error && video.error.message ? video.error.message : "";
    log("video error 事件 code=" + code + " " + text);
    post({ type: "error", message: "视频解码失败", token: token });
  });
  video.addEventListener("contextmenu", function (event) { event.preventDefault(); });

  // 点击画面播停；双击全屏。控件区域不冒泡到 stage。
  stage.addEventListener("mousemove", function () { showChrome(false); });
  stage.addEventListener("mouseleave", function () {
    if (!video.paused) chrome.classList.remove("show");
  });
  chrome.addEventListener("mousemove", function (event) {
    event.stopPropagation();
    showChrome(true);
  });
  chrome.addEventListener("click", function (event) { event.stopPropagation(); });

  stage.addEventListener("click", function (event) {
    if (chrome.contains(event.target)) return;
    clearTimeout(clickTimer);
    clickTimer = setTimeout(function () { togglePlay(); }, 200);
  });
  stage.addEventListener("dblclick", function (event) {
    clearTimeout(clickTimer);
    event.preventDefault();
    post({ type: "dblclick" });
  });

  btnPlay.addEventListener("click", function () { togglePlay(); });
  btnPrev.addEventListener("click", function () { post({ type: "ui-prev" }); });
  btnNext.addEventListener("click", function () { post({ type: "ui-next" }); });
  btnEpisodes.addEventListener("click", function () { post({ type: "ui-episodes" }); });
  btnPip.addEventListener("click", function () { post({ type: "ui-pip" }); });
  btnFs.addEventListener("click", function () { post({ type: "dblclick" }); });
  if (btnExit) btnExit.addEventListener("click", function () { post({ type: "ui-exit" }); });
  btnDanmaku.addEventListener("click", function () {
    danmakuOn = !danmakuOn;
    btnDanmaku.textContent = danmakuOn ? "弹" : "弹✕";
    post({ type: "ui-danmaku", enabled: danmakuOn });
  });
  btnMute.addEventListener("click", function () {
    video.muted = !video.muted;
    btnMute.textContent = video.muted ? "声" : "静音";
    post({ type: "ui-mute", muted: video.muted });
  });
  volume.addEventListener("input", function () {
    const v = Number(volume.value) / 100;
    video.volume = v;
    if (v > 0 && video.muted) {
      video.muted = false;
      btnMute.textContent = "静音";
    }
    post({ type: "ui-volume", volume: v });
  });
  speed.addEventListener("change", function () {
    const rate = Number(speed.value) || 1;
    video.playbackRate = rate;
    post({ type: "ui-rate", rate: rate });
  });
  quality.addEventListener("change", function () {
    post({ type: "ui-quality", id: quality.value || null });
  });
  seek.addEventListener("pointerdown", function () {
    scrubbing = true;
    showChrome(true);
  });
  seek.addEventListener("pointerup", function () {
    scrubbing = false;
    const duration = Number.isFinite(video.duration) ? video.duration : 0;
    if (duration > 0) {
      const seconds = (Number(seek.value) / 1000) * duration;
      video.currentTime = seconds;
      post({ type: "ui-seek", seconds: seconds });
      timeDirty = true;
    }
    showChrome(false);
  });
  seek.addEventListener("input", function () {
    const duration = Number.isFinite(video.duration) ? video.duration : 0;
    if (duration > 0) {
      timeLabel.textContent = clock((Number(seek.value) / 1000) * duration) + " / " + clock(duration);
    }
  });

  window.addEventListener("keydown", function (event) {
    const handled = event.key === " " || event.key.indexOf("Arrow") === 0
      || event.key === "f" || event.key === "F" || event.key === "m" || event.key === "M"
      || event.key === "n" || event.key === "N" || event.key === "p" || event.key === "P"
      || event.key === "e" || event.key === "E"
      || event.key === "j" || event.key === "J" || event.key === "l" || event.key === "L"
      || event.key === "Home" || event.key === "End"
      || event.key === "Escape";
    if (!handled) return;
    event.preventDefault();
    if (event.key === " ") { togglePlay(); return; }
    if (event.key === "e" || event.key === "E") { post({ type: "ui-episodes" }); return; }
    post({ type: "key", key: event.key, shift: event.shiftKey });
  });

  window.addEventListener("error", function (event) {
    const file = String(event.filename || "").split("/").pop();
    log("页面未捕获错误 " + (event.message || "") + " @" + file + ":" + event.lineno);
  });
  window.addEventListener("unhandledrejection", function (event) {
    const reason = event.reason || {};
    log("未处理的 Promise 拒绝 " + (reason.name || "") + ": " + (reason.message || reason));
  });

  window.chrome.webview.addEventListener("message", function (event) {
    const message = event.data || {};
    try {
      if (message.type === "open-file") openFile(message);
      else if (message.type === "open-hls") openHls(message);
      else if (message.type === "play") video.play().catch(function (error) {
        log("手动 play() 被拒 " + (error && error.name) + ": " + (error && error.message));
      });
      else if (message.type === "pause") video.pause();
      else if (message.type === "seek" && typeof message.seconds === "number") {
        video.currentTime = message.seconds;
        timeDirty = true;
      }
      else if (message.type === "audio") applyAudio(message);
      else if (message.type === "ui-config") applyUiConfig(message);
      else if (message.type === "stop") destroy();
    } catch (error) {
      log("消息处理异常 " + message.type + " " + (error && error.name) + ": " + (error && error.message));
    }
  });

  syncPlayButton();
  showChrome(true);
  log("播放页脚本已加载，hls.js " + (window.Hls ? Hls.version : "缺失"));
  post({ type: "ready" });
})();
