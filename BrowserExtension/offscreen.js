// Offscreen document: owns the captured tab streams and plays them to a chosen output device (setSinkId).
// Device LABELS are only visible once the extension origin has microphone permission:
// open the extension options page and press "Grant device names" once.

const streams = new Map();   // tabId -> { stream, audio, sink }

chrome.runtime.onMessage.addListener((msg) => {
  if (msg.target !== "offscreen") return;
  if (msg.type === "start") start(msg.tabId, msg.streamId);
  else if (msg.type === "setSink") setSink(msg.tabId, msg.label);
  else if (msg.type === "release") release(msg.tabId);
  else if (msg.type === "report") report();   // the service worker restarted and lost its copy of our state
});

async function start(tabId, streamId) {
  release(tabId, true);
  try {
    const stream = await navigator.mediaDevices.getUserMedia({
      audio: { mandatory: { chromeMediaSource: "tab", chromeMediaSourceId: streamId } },
      video: false
    });
    const audio = new Audio();
    audio.srcObject = stream;
    await audio.play();
    stream.getAudioTracks()[0]?.addEventListener("ended", () => release(tabId));
    streams.set(tabId, { stream, audio, sink: "" });
  } catch (e) { console.warn("capture failed", e); }
  report();
}

async function outputs() {
  const devs = await navigator.mediaDevices.enumerateDevices();
  return devs.filter((d) => d.kind === "audiooutput" && d.deviceId !== "default" && d.deviceId !== "communications");
}

async function setSink(tabId, label) {
  const e = streams.get(tabId);
  if (!e) return;
  if (!label) {
    // "(system default device)": back to whatever Windows uses as default.
    try { await e.audio.setSinkId(""); e.sink = ""; } catch (err) { console.warn(err); }
    report();
    return;
  }
  const list = await outputs();
  const d = list.find((x) => x.label === label) || list.find((x) => label && x.label.includes(label));
  if (!d) { console.warn("no output device matches", label); return; }
  try { await e.audio.setSinkId(d.deviceId); e.sink = d.label; } catch (err) { console.warn(err); }
  report();
}

function release(tabId, silent) {
  const e = streams.get(tabId);
  if (!e) return;
  try { e.audio.pause(); e.audio.srcObject = null; e.stream.getTracks().forEach((t) => t.stop()); } catch {}
  streams.delete(tabId);
  if (!silent) report();
}

async function report() {
  const tabs = {};
  for (const [id, e] of streams) tabs[id] = e.sink;
  let sinks = [];
  try { sinks = (await outputs()).map((d) => d.label).filter(Boolean); } catch {}
  chrome.runtime.sendMessage({ target: "background", type: "state", tabs, sinks }).catch(() => {});
}

navigator.mediaDevices.addEventListener("devicechange", report);
report();
