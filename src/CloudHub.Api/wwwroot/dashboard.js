"use strict";

const metrics = [
  { key: "cpuPercent", name: "CPU", css: "cpu", caption: "Prozessorauslastung" },
  { key: "ramPercent", name: "Arbeitsspeicher", css: "ram", caption: "Physischer RAM belegt" },
  { key: "diskUsedPercent", name: "Systemlaufwerk", css: "disk", caption: "Speicherplatz belegt" }
];
const rateMetrics = [
  { key: "networkInBytesPerSecond", name: "Download", css: "net-in", arrow: "↓" },
  { key: "networkOutBytesPerSecond", name: "Upload", css: "net-out", arrow: "↑" }
];
// Bytes per second in binary units, e.g. "1,2 MB/s".
function formatRate(value) {
  if (!Number.isFinite(value)) return "–";
  const units = ["B/s", "KB/s", "MB/s", "GB/s"];
  let index = 0;
  while (value >= 1024 && index < units.length - 1) { value /= 1024; index++; }
  return new Intl.NumberFormat("de-DE", { maximumFractionDigits: value < 10 && index > 0 ? 1 : 0 }).format(value) + " " + units[index];
}
const driveName = metric => metric.startsWith("drive:") ? "Laufwerk " + metric.slice(6) : null;
const number = new Intl.NumberFormat("de-DE", { maximumFractionDigits: 1 });
const clock = new Intl.DateTimeFormat("de-DE", { timeStyle: "medium" });
const byId = id => document.getElementById(id);
const chart = byId("chart");
let snapshot = null;
let snapshotAt = 0;
let online = false;

byId("metrics").innerHTML = metrics.map(metric => `
  <article id="${metric.key}" class="metric ${metric.css}">
    <div class="metric-head"><h2>${metric.name}</h2><span class="metric-state">Wartet</span></div>
    <p class="value"><span class="digits">–</span><span class="unit">%</span></p>
    <div class="track" aria-hidden="true"><div class="fill" style="width:0%"></div></div>
    <span class="caption">${metric.caption}</span>
  </article>`).join("") + `
  <article id="network" class="metric net">
    <div class="metric-head"><h2>Netzwerk</h2><span class="metric-state">Wartet</span></div>
    <p class="rates">${rateMetrics.map(rate => `<span class="${rate.css}"><span class="sr-only">${rate.name}</span><span aria-hidden="true">${rate.arrow}</span> <b>–</b></span>`).join("")}</p>
    <span class="caption">Download und Upload aller aktiven Adapter</span>
  </article>`;

function serverTime() {
  return snapshot ? Date.parse(snapshot.now) + performance.now() - snapshotAt : Date.now();
}

function render() {
  const latest = snapshot?.latest;
  const warnings = snapshot?.warnings ?? [];
  const age = latest ? serverTime() - Date.parse(latest.receivedAt) : Infinity;
  const state = !online ? "offline" : !latest ? "waiting" : age > 15000 ? "stale" : "live";
  byId("agent-help").hidden = !online || state === "live";
  byId("agent-command").textContent = ".\\scripts\\Start-Agent.ps1 -Port " + (location.port || (location.protocol === "https:" ? "443" : "80"));
  const status = byId("status");
  status.dataset.state = state;
  status.textContent = { live: "Messung aktuell", stale: "Messung veraltet", waiting: "Warte auf Agent", offline: "API nicht erreichbar" }[state];
  byId("last-update").textContent = latest
    ? "Letzte Messung um " + clock.format(new Date(latest.receivedAt)) + " Uhr"
    : online ? "Starte den Windows-Agenten für die erste Messung." : "Verbindung zur lokalen API wird erneut versucht.";

  for (const metric of metrics) {
    const card = byId(metric.key);
    const value = latest?.values[metric.key];
    const present = Number.isFinite(value);
    const warn = warnings.some(warning => warning.metric === metric.key);
    card.querySelector(".digits").textContent = present ? number.format(value) : "–";
    card.querySelector(".fill").style.width = (present ? value : 0) + "%";
    const badge = card.querySelector(".metric-state");
    badge.textContent = !present ? "Kein Wert" : state !== "live" ? "Letzter Wert" : warn ? "Warnung" : "Normal";
    badge.classList.toggle("warn", warn && state === "live");
  }
  const network = byId("network");
  const networkPresent = rateMetrics.some(rate => Number.isFinite(latest?.values[rate.key]));
  for (const rate of rateMetrics)
    network.querySelector("." + rate.css + " b").textContent = formatRate(latest?.values[rate.key]);
  network.querySelector(".metric-state").textContent = !networkPresent ? "Kein Wert" : state !== "live" ? "Letzter Wert" : "Live";

  const count = byId("count");
  count.textContent = latest ? warnings.length : "–";
  count.classList.toggle("active", warnings.length > 0);
  let content;
  if (warnings.length) {
    content = warnings.map(warning => {
      const metric = metrics.find(item => item.key === warning.metric);
      const drive = driveName(warning.metric);
      const value = metric ? latest.values[metric.key]
        : latest.values.drives?.find(item => "drive:" + item.name === warning.metric)?.usedPercent;
      if ((!metric && !drive) || !Number.isFinite(value)) return "";
      const label = metric ? metric.name + " erhöht" : escapeHtml(drive) + " fast voll";
      return `<div class="warning"><span class="symbol" aria-hidden="true">!</span><div><strong>${label}</strong>
        <small>Gemessen: ${number.format(value)} % · Schwelle: ${number.format(warning.threshold)} %</small></div></div>`;
    }).join("");
  } else {
    const heading = latest ? "Keine Warnungen" : "Noch keine Auswertung";
    const limits = snapshot?.thresholds;
    const limitText = limits ? ` Schwellen: CPU ${number.format(limits.cpuPercent)} %, RAM ${number.format(limits.ramPercent)} %, Speicherplatz ${number.format(limits.diskUsedPercent)} %.` : "";
    const description = (latest ? "Alle gemeldeten Werte lagen bei der letzten Messung unter ihrer Warnschwelle." : "Die Regeln werden mit jeder neuen Messung geprüft.") + limitText;
    content = `<div class="empty-alert"><strong>${heading}</strong><p>${description}</p></div>`;
  }
  if (byId("warnings").innerHTML !== content) byId("warnings").innerHTML = content;
  drawChart();
  renderProcesses(latest?.values.processes ?? []);
}

function escapeHtml(text) {
  return String(text).replace(/[&<>"']/g, char => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[char]);
}

function drawChart() {
  drawPlot(chart, metrics, byId("plot-empty"), null);
  drawPlot(byId("net-chart"), rateMetrics, byId("net-plot-empty"), formatRate);
}

// Percent series use a fixed 0–100 axis; rate series (formatter given) scale to their maximum.
function drawPlot(canvas, series, plotEmpty, formatter) {
  const ctx = canvas.getContext("2d");
  const width = canvas.clientWidth, height = canvas.clientHeight;
  if (!ctx || width < 80 || height < 80) return;
  const ratio = window.devicePixelRatio || 1;
  canvas.width = Math.round(width * ratio);
  canvas.height = Math.round(height * ratio);
  ctx.scale(ratio, ratio);
  const right = width - 6, top = 10, bottom = height - 24;
  const selected = byId("window").value, range = ranges[selected];
  const end = serverTime(), seconds = range ? range.seconds : Number(selected), start = end - seconds * 1000;
  const source = range ? (stored?.range === selected ? stored.points : []) : snapshot?.history ?? [];
  const history = source.filter(point => Date.parse(point.receivedAt) >= start);
  const maxGap = range ? Math.max(15000, seconds * 1000 / 240 * 2.5) : 15000;
  const hasValues = history.some(point => series.some(item => Number.isFinite(point.values[item.key])));
  plotEmpty.hidden = hasValues;
  plotEmpty.textContent = range && storedError ? storedError : "Noch keine Messpunkte";
  // Round the rate axis up to 1/2/5 × 10^n in the displayed unit (KB/s, MB/s …) so labels stay readable.
  let max = 100;
  if (formatter) {
    const peak = Math.max(1024, ...history.flatMap(point => series.map(item => point.values[item.key]).filter(Number.isFinite)));
    let unit = 1;
    while (peak / unit >= 1024 && unit < 1024 ** 3) unit *= 1024;
    const scaled = peak / unit, magnitude = 10 ** Math.floor(Math.log10(scaled));
    max = [1, 2, 5, 10].map(step => step * magnitude).find(value => value >= scaled) * unit;
  }
  const left = formatter ? 62 : 36;
  ctx.font = '11px "Segoe UI", sans-serif';
  for (const percent of [100, 75, 50, 25, 0]) {
    const y = bottom - (bottom - top) * percent / 100;
    ctx.fillStyle = "#b0c1cd";
    ctx.textAlign = "left";
    ctx.fillText(formatter ? formatter(max * percent / 100) : percent + "%", 0, y + 4);
    ctx.beginPath();
    ctx.strokeStyle = "#344a5a";
    ctx.moveTo(left, y);
    ctx.lineTo(right, y);
    ctx.stroke();
  }
  const ago = value => range ? "−" + number.format(value / range.unit) + " " + range.label : "−" + value + " s";
  for (const [fraction, label] of [[0, ago(seconds)], [0.5, ago(seconds / 2)], [1, "Jetzt"]]) {
    ctx.textAlign = fraction === 0 ? "left" : fraction === 1 ? "right" : "center";
    ctx.fillText(label, left + fraction * (right - left), height - 4);
  }
  for (const metric of series) {
    const legend = canvas.closest(".plot-group").querySelector(".legend ." + metric.css);
    const color = getComputedStyle(legend).getPropertyValue("--accent").trim();
    ctx.strokeStyle = ctx.fillStyle = color;
    ctx.lineWidth = 2;
    let previous = null;
    for (const point of history) {
      const value = point.values[metric.key];
      if (!Number.isFinite(value)) { previous = null; continue; }
      const time = Date.parse(point.receivedAt);
      const x = left + (time - start) / (end - start) * (right - left);
      const y = bottom - Math.min(value, max) / max * (bottom - top);
      if (previous && time - previous.time <= maxGap) {
        ctx.beginPath();
        ctx.moveTo(previous.x, previous.y);
        ctx.lineTo(x, y);
        ctx.stroke();
      }
      ctx.beginPath();
      ctx.arc(x, y, 2.1, 0, 2 * Math.PI);
      ctx.fill();
      previous = { time, x, y };
    }
  }
}

async function refresh() {
  try {
    const response = await fetch("/api/dashboard", { cache: "no-store", signal: AbortSignal.timeout(4500) });
    if (!response.ok) throw new Error("HTTP " + response.status);
    snapshot = await response.json();
    snapshotAt = performance.now();
    online = true;
  } catch {
    online = false;
  }
  render();
  setTimeout(refresh, 5000);
}

const ranges = {
  "1h": { seconds: 3600, unit: 60, label: "min" },
  "24h": { seconds: 86400, unit: 3600, label: "h" },
  "7d": { seconds: 604800, unit: 86400, label: "Tage" }
};
let stored = null;
let storedError = "";
let storedAt = 0;

async function loadStoredHistory(force) {
  const selected = byId("window").value;
  if (!ranges[selected] || (!force && stored?.range === selected && performance.now() - storedAt < 30000)) return;
  try {
    const response = await fetch("/api/history?range=" + encodeURIComponent(selected), { cache: "no-store", signal: AbortSignal.timeout(8000) });
    const data = await response.json();
    if (!response.ok) throw new Error(data.message ?? "HTTP " + response.status);
    stored = {
      range: data.range,
      points: data.points.map(point => ({
        receivedAt: point.at,
        values: { cpuPercent: point.cpuPercent, ramPercent: point.ramPercent, diskUsedPercent: point.diskUsedPercent,
          networkInBytesPerSecond: point.networkInBytesPerSecond, networkOutBytesPerSecond: point.networkOutBytesPerSecond }
      }))
    };
    storedError = "";
  } catch (error) {
    stored = null;
    storedError = "Gespeicherter Verlauf nicht verfügbar: " + error.message;
  }
  storedAt = performance.now();
  drawChart();
}

byId("window").addEventListener("change", () => { drawChart(); loadStoredHistory(true); });
setInterval(() => loadStoredHistory(false), 5000);
const resizeObserver = new ResizeObserver(drawChart);
resizeObserver.observe(chart);
resizeObserver.observe(byId("net-chart"));
refresh();

function renderProcesses(processes) {
  const rows = [];
  for (const process of [...processes].sort((a, b) => b.cpuPercent - a.cpuPercent || b.ramMb - a.ramMb)) {
    const row = document.createElement("tr");
    for (const value of [process.name, process.pid, number.format(process.cpuPercent) + " %", number.format(process.ramMb) + " MB"]) {
      const cell = document.createElement("td");
      cell.textContent = value;
      row.append(cell);
    }
    rows.push(row);
  }
  if (!rows.length) {
    const row = document.createElement("tr"), cell = document.createElement("td");
    cell.colSpan = 4;
    cell.textContent = "Noch keine Prozessdaten. Starte den aktuellen Windows-Agenten.";
    row.append(cell);
    rows.push(row);
  }
  byId("process-list").replaceChildren(...rows);
}

let activeCheck = null;
let timer = null;
let remaining = 0;
let previousReport = null;
let keyConfigured = false;

async function api(path, body) {
  const response = await fetch(path, {
    method: "POST", headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body ?? {}), signal: AbortSignal.timeout(125000)
  });
  const data = await response.json();
  if (!response.ok) throw new Error(data.message ?? "Die Anfrage ist fehlgeschlagen.");
  return data;
}

function invalidateReview() {
  activeCheck = null;
  byId("review").hidden = true;
  byId("consent").checked = false;
  byId("analyze").disabled = true;
}

for (const id of ["question", "model", "strict-privacy"]) byId(id).addEventListener("input", () => {
  invalidateReview();
  byId("check-status").textContent = "Frage, Modell oder Datenschutz geändert. Bitte einen neuen Check starten.";
});
byId("consent").addEventListener("change", () => {
  byId("analyze").disabled = !byId("consent").checked || !activeCheck || !keyConfigured;
});

async function loadKeyStatus() {
  try {
    const response = await fetch("/api/ai/status", { cache: "no-store" });
    if (!response.ok) throw new Error();
    keyConfigured = (await response.json()).configured;
    byId("key-status").textContent = keyConfigured
      ? "OpenRouter-Key im Backend eingerichtet."
      : "Key fehlt. Richte ihn lokal mit scripts/Set-OpenRouter.ps1 ein und starte die API neu. Messen und Vorschau funktionieren bereits.";
  } catch {
    byId("key-status").textContent = "Schlüsselstatus konnte nicht abgerufen werden.";
  }
}
loadKeyStatus();

byId("start-check").addEventListener("click", async () => {
  const question = byId("question").value.trim(), model = byId("model").value.trim();
  const strictPrivacy = byId("strict-privacy").checked;
  if (!question || !/^[a-zA-Z0-9_.-]+\/[a-zA-Z0-9_.:/-]+$/.test(model)) {
    byId("check-status").textContent = "Bitte beschreibe dein Problem und trage die Modell-ID ein.";
    return;
  }
  if (!online || !snapshot?.latest || serverTime() - Date.parse(snapshot.latest.receivedAt) > 15000) {
    byId("check-status").textContent = "Bitte zuerst den Windows-Agenten starten und eine aktuelle Messung abwarten.";
    return;
  }
  invalidateReview();
  byId("answer-section").hidden = true;
  byId("start-check").disabled = true;
  byId("check-inputs").disabled = true;
  try {
    const check = await api("/api/checks");
    activeCheck = check.id;
    const deadline = performance.now() + 61000;
    remaining = 61;
    byId("cancel-check").hidden = false;
    byId("check-status").textContent = "Messung läuft – noch 60 Sekunden.";
    timer = setInterval(async () => {
      remaining = Math.max(0, Math.ceil((deadline - performance.now()) / 1000));
      byId("check-status").textContent = "Messung läuft – noch " + remaining + " Sekunden.";
      if (remaining > 0) return;
      clearInterval(timer);
      timer = null;
      byId("cancel-check").hidden = true;
      byId("check-status").textContent = "Datenvorschau wird erstellt …";
      try {
        const preview = await api("/api/checks/" + check.id + "/preview", { question, model, strictPrivacy });
        byId("preview").textContent = JSON.stringify(preview.body, null, 2);
        byId("aliases").textContent = preview.aliases.map(item => item.alias + " = " + item.name + " (PID " + item.pid + ")").join("\n") || "Keine lesbaren Prozesse im Messfenster.";
        const report = JSON.parse(preview.body.messages[1].content);
        byId("comparison").textContent = compareReports(previousReport, report);
        previousReport = report;
        byId("review").hidden = false;
        byId("check-status").textContent = "Messung beendet. Prüfe die Vorschau vor dem Senden.";
        await loadKeyStatus();
      } catch (error) {
        activeCheck = null;
        byId("check-status").textContent = error.message;
      } finally {
        byId("start-check").disabled = false;
        byId("check-inputs").disabled = false;
      }
    }, 250);
  } catch (error) {
    byId("check-status").textContent = error.message;
    byId("start-check").disabled = false;
    byId("check-inputs").disabled = false;
  }
});

byId("cancel-check").addEventListener("click", () => {
  clearInterval(timer);
  timer = null;
  invalidateReview();
  byId("cancel-check").hidden = true;
  byId("start-check").disabled = false;
  byId("check-inputs").disabled = false;
  byId("check-status").textContent = "PC-Check abgebrochen.";
});

function compareReports(before, after) {
  if (!before) return "Starte nach einer manuellen Änderung einen weiteren Check, um die Durchschnittswerte zu vergleichen. Der Vergleich bleibt bis zum Neuladen lokal in dieser Seite.";
  return "Änderung zum vorherigen Check: " + [
    ["CPU", "cpu"], ["RAM", "ram"], ["Speicherplatz", "diskUsed"]
  ].map(([label, key]) => {
    if (before[key].averagePercent === null || after[key].averagePercent === null) return label + " ohne Vergleichswert";
    const delta = after[key].averagePercent - before[key].averagePercent;
    return label + " " + (delta > 0 ? "+" : "") + number.format(delta) + " Prozentpunkte";
  }).join(" · ") + ". Verwende für den Vergleich möglichst dieselbe Aufgabe und Belastung.";
}

byId("analyze").addEventListener("click", async () => {
  if (!activeCheck || !byId("consent").checked || !keyConfigured) return;
  const id = activeCheck;
  byId("analyze").disabled = true;
  byId("start-check").disabled = true;
  byId("check-inputs").disabled = true;
  byId("check-status").textContent = "Analyse läuft. Die geprüften Daten werden an OpenRouter gesendet …";
  try {
    const result = await api("/api/checks/" + id + "/analyze");
    activeCheck = null;
    byId("answer").textContent = result.answer;
    byId("answer-section").hidden = false;
    byId("check-status").textContent = result.truncated
      ? "Die Antwort wurde am Tokenlimit abgeschnitten. Für eine vollständigere Antwort kannst du die Frage kürzen und einen neuen Check starten."
      : "Analyse abgeschlossen. Für eine Rückfrage kannst du deine Frage anpassen und einen neuen Check starten.";
  } catch (error) {
    byId("check-status").textContent = error.message;
  } finally {
    byId("start-check").disabled = false;
    byId("check-inputs").disabled = false;
    byId("analyze").disabled = !activeCheck || !byId("consent").checked || !keyConfigured;
  }
});


// Poll separately: unavailable history must not break the live dashboard.
async function refreshAnomalies() {
  const status = byId("anomaly-status"), list = byId("anomaly-list");
  const format = (value, suffix = "") => Number.isFinite(value) ? number.format(value) + suffix : "–";
  try {
    const response = await fetch("/api/anomalies", { cache: "no-store", signal: AbortSignal.timeout(8000) });
    if (!response.ok) throw new Error("Anomalieerkennung nicht verfügbar.");
    const report = await response.json();
    const messages = {
      waiting: "Warte auf eine Messung.", stale: "Messung veraltet – keine aktuelle Bewertung.",
      learning: "Lernphase: mindestens 30 gültige Messungen über mindestens 2 Minuten je Messwert.",
      normal: "Keine ungewöhnliche Abweichung bei den bewertbaren Messwerten.",
      anomaly: "Ungewöhnliche Abweichung erkannt. Bitte Ursache prüfen."
    };
    status.textContent = messages[report.status] ?? "Keine Bewertung verfügbar.";
    const rows = report.metrics.map(item => {
      const row = document.createElement("tr");
      const rate = rateMetrics.find(metric => metric.key === item.metric);
      const label = (rate ? "Netzwerk " + rate.name : metrics.find(metric => metric.key === item.metric)?.name) ?? item.metric;
      const value = (v, suffix) => rate ? formatRate(v) : format(v, suffix);
      const state = item.status === "anomaly" ? (item.direction === "high" ? "Ungewöhnlich hoch" : "Ungewöhnlich niedrig")
        : item.status === "learning" ? "Lernphase (" + item.baselineSamples + ")"
        : item.status === "normal" ? "Normal" : "Kein Wert";
      for (const text of [label, value(item.current, " %"), value(item.median, " %"), value(item.threshold, " PP"), state]) {
        const cell = document.createElement("td");
        cell.textContent = text;
        row.append(cell);
      }
      return row;
    });
    list.replaceChildren(...rows);
  } catch {
    status.textContent = "Anomalieerkennung derzeit nicht verfügbar.";
    list.replaceChildren();
  } finally {
    setTimeout(refreshAnomalies, 5000);
  }
}
refreshAnomalies();
