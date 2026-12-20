const $ = (id) => document.getElementById(id);
let tabId = null;

async function refresh() {
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  tabId = tab && tab.id;
  const s = await chrome.runtime.sendMessage({ type: "status" });
  $("dot").className = "dot" + (s.connected ? " ok" : "");
  $("state").textContent = s.connected ? "Connected to AudioRouter" : "Not connected (check token in Options)";
  const sel = $("sink");
  const cur = s.captured[tabId];
  sel.innerHTML = '<option value="">(system default device)</option>';
  for (const l of s.sinks || []) { const o = document.createElement("option"); o.value = l; o.textContent = l; sel.appendChild(o); }
  if (cur) sel.value = cur;
  if (!(s.sinks || []).length) $("state").textContent += " - device names hidden: use Options > Grant device names";
}

$("capture").onclick = async () => {
  const r = await chrome.runtime.sendMessage({ type: "capture", tabId });
  if (!r.ok) $("state").textContent = "Capture failed: " + r.error;
  setTimeout(refresh, 500);
};
$("sink").onchange = () => chrome.runtime.sendMessage({ type: "setSinkLocal", tabId, label: $("sink").value });
$("release").onclick = () => chrome.runtime.sendMessage({ type: "releaseLocal", tabId }).then(() => setTimeout(refresh, 300));
$("opts").onclick = () => chrome.runtime.openOptionsPage();
refresh();
