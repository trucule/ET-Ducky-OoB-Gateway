async function refresh() {
  try {
    const [health, summary] = await Promise.all([
      fetch("/health").then((r) => r.json()),
      fetch("/summary").then((r) => r.json()),
    ]);

    const cloudOk = !!health.cloudConnected;
    document.getElementById("cloud").textContent = cloudOk ? "Connected" : "Disconnected";
    const pill = document.getElementById("cloudPill");
    pill.textContent = cloudOk ? "Cloud connected" : "Cloud offline";
    pill.className = "pill " + (cloudOk ? "ok" : "bad");

    document.getElementById("discovery").textContent =
      summary.lastDiscovery || "—";
    const d = summary.devices || {};
    document.getElementById("devices").textContent =
      typeof d.total === "number"
        ? `${d.total} (AMT ${d.amt ?? 0}, DASH ${d.dash ?? 0}, IPMI ${d.ipmi ?? 0})`
        : "—";
    document.getElementById("ts").textContent = new Date().toISOString();
  } catch {
    document.getElementById("cloudPill").textContent = "Error loading status";
    document.getElementById("cloudPill").className = "pill bad";
  }
}

refresh();
setInterval(refresh, 5000);
