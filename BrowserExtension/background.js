// AudioRouter companion - service worker (Manifest V3).
// Talks to the Windows app over ws://127.0.0.1:<port>/ws (loopback only, shared-secret token).

const DEFAULTS = { token: "", port: 47820 };
const browserName = /Edg\//.test(navigator.userAgent) ? "edge" : "chrome";

let ws = null;
let retryTimer = null;
let captured = {};      // tabId -> sink label ("" = default device)
let sinkLabels = [];

async function cfg() {
  return { ...DEFAULTS, ...(await chrome.storage.local.get(DEFAULTS)) };
}

async function connect() {
  if (ws && (ws.readyState === WebSocket.CONNECTING || ws.readyState === WebSocket.OPEN)) return;
  const c = await cfg();
  if (!c.token) return;
  try { ws = new WebSocket(`ws://127.0.0.1:${c.port}/ws`); } catch { return; }

  ws.onopen = () => {
    ws.send(JSON.stringify({ type: "hello", token: c.token, browser: browserName }));
    sendTabs();
    sendSinks();
  };
  ws.onmessage = (ev) => { try { onAppMessage(JSON.parse(ev.data)); } catch { /* ignore */ } };
  ws.onclose = () => {
    ws = null;
    clearTimeout(retryTimer);
    retryTimer = setTimeout(connect, 3000);
  };
  ws.onerror = () => { /* onclose follows */ };
}

function send(obj) {
  if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(obj));
}

async function sendTabs() {
  const tabs = await chrome.tabs.query({});
  const out = tabs
    .filter((t) => t.audible || captured[t.id] !== undefined || (t.mutedInfo && t.mutedInfo.reason === "extension"))
    .map((t) => ({
      id: t.id,
      title: t.title || t.url || "",
      audible: !!t.audible,
      muted: !!(t.mutedInfo && t.mutedInfo.muted),
      captured: captured[t.id] !== undefined,
      sink: captured[t.id] || ""
    }));
  send({ type: "tabs", tabs: out });
}

function sendSinks() { send({ type: "sinks", labels: sinkLabels }); }

let debounce = null;
function scheduleTabs() { clearTimeout(debounce); debounce = setTimeout(sendTabs, 150); }

chrome.tabs.onUpdated.addListener((id, change) => {
  if ("audible" in change || "mutedInfo" in change || "title" in change) scheduleTabs();
});
chrome.tabs.onRemoved.addListener(async (id) => {
  if (captured[id] !== undefined) {
    delete captured[id];
    chrome.runtime.sendMessage({ target: "offscreen", type: "release", tabId: id }).catch(() => {});
  }
  scheduleTabs();
});
chrome.tabs.onCreated.addListener(scheduleTabs);

async function ensureOffscreen() {
  const ctx = await chrome.runtime.getContexts({ contextTypes: ["OFFSCREEN_DOCUMENT"] });
  if (ctx.length) return;
  await chrome.offscreen.createDocument({
    url: "offscreen.html",
    reasons: ["USER_MEDIA", "AUDIO_PLAYBACK"],
    justification: "Replay captured tab audio through a user-selected output device."
  });
}

async function captureTab(tabId) {
  await ensureOffscreen();
  // Requires the extension to have been invoked on this tab (popup opened on it) - a Chrome security rule.
  const streamId = await chrome.tabCapture.getMediaStreamId({ targetTabId: tabId });
  await chrome.runtime.sendMessage({ target: "offscreen", type: "start", tabId, streamId });
}

function onAppMessage(m) {
  switch (m.type) {
    case "setMuted":
      chrome.tabs.update(m.tabId, { muted: !!m.muted }).then(sendTabs).catch(() => {});
      break;
    case "setSink":
      if (captured[m.tabId] !== undefined)
        chrome.runtime.sendMessage({ target: "offscreen", type: "setSink", tabId: m.tabId, label: m.label }).catch(() => {});
      break;
    case "release":
      chrome.runtime.sendMessage({ target: "offscreen", type: "release", tabId: m.tabId }).catch(() => {});
      break;
  }
}

chrome.runtime.onMessage.addListener((msg, _sender, respond) => {
  if (msg.target === "background") {
    if (msg.type === "state") {
      captured = msg.tabs || {};
      sinkLabels = msg.sinks || [];
      sendTabs(); sendSinks();
    }
    return;
  }
  // from popup / options
  if (msg.type === "capture") {
    captureTab(msg.tabId).then(() => respond({ ok: true })).catch((e) => respond({ ok: false, error: String(e) }));
    return true;
  }
  if (msg.type === "status") {
    respond({ connected: !!(ws && ws.readyState === WebSocket.OPEN), captured, sinks: sinkLabels });
    return;
  }
  if (msg.type === "reconnect") { connect(); respond({ ok: true }); return; }
  if (msg.type === "setSinkLocal") {
    chrome.runtime.sendMessage({ target: "offscreen", type: "setSink", tabId: msg.tabId, label: msg.label }).catch(() => {});
    respond({ ok: true });
    return;
  }
  if (msg.type === "releaseLocal") {
    chrome.runtime.sendMessage({ target: "offscreen", type: "release", tabId: msg.tabId }).catch(() => {});
    respond({ ok: true });
  }
});

chrome.storage.onChanged.addListener(() => { if (ws) ws.close(); connect(); });

// Keep the worker alive / reconnecting: MV3 workers sleep, alarms wake them.
chrome.alarms.create("reconnect", { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener((a) => {
  if (a.name === "reconnect") { connect(); if (ws && ws.readyState === WebSocket.OPEN) sendTabs(); }
});
// A restarted service worker starts with an empty `captured`: ask a running offscreen page for the real state.
chrome.runtime.getContexts({ contextTypes: ["OFFSCREEN_DOCUMENT"] })
  .then((ctx) => { if (ctx.length) chrome.runtime.sendMessage({ target: "offscreen", type: "report" }).catch(() => {}); })
  .catch(() => {});
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
connect();
