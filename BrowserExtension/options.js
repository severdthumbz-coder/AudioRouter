const $ = (id) => document.getElementById(id);
chrome.storage.local.get({ token: "", port: 47820 }).then((c) => { $("token").value = c.token; $("port").value = c.port; });
$("save").onclick = async () => {
  await chrome.storage.local.set({ token: $("token").value.trim(), port: parseInt($("port").value, 10) || 47820 });
  $("saved").textContent = "Saved.";
};
$("grant").onclick = async () => {
  try {
    const s = await navigator.mediaDevices.getUserMedia({ audio: true });
    s.getTracks().forEach((t) => t.stop());
    $("granted").textContent = "Granted. Device names are now visible.";
  } catch (e) { $("granted").textContent = "Denied: " + e.message; }
};
