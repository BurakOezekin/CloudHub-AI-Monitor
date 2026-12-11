"use strict";

(() => {
  const status = document.getElementById("forecast-status");
  const list = document.getElementById("forecast-list");
  const labels = { waiting: "Noch keine Messungen", learning: "Lernphase (mind. 1 Stunde)",
    stable: "Stabil", decreasing: "Nimmt ab", rising: "Nimmt zu" };
  const number = value => new Intl.NumberFormat("de-DE", { maximumFractionDigits: 2 }).format(value);
  const size = bytes => {
    const units = ["B", "KB", "MB", "GB", "TB", "PB"];
    let index = 0;
    while (bytes >= 1024 && index < units.length - 1) { bytes /= 1024; index++; }
    return new Intl.NumberFormat("de-DE", { maximumFractionDigits: bytes < 10 ? 1 : 0 }).format(bytes) + " " + units[index];
  };
  const when = value => value == null ? "nicht innerhalb eines Jahres"
    : new Date(value) <= new Date() ? "bereits erreicht"
    : new Date(value).toLocaleString("de-DE", { dateStyle: "medium", timeStyle: "short" });

  function row(name, usedPercent, space, report) {
    const rising = report.status === "rising";
    const trend = report.trendPercentPerDay == null ? labels[report.status] ?? "–"
      : (report.trendPercentPerDay > 0 ? "+" : "") + number(report.trendPercentPerDay) + " PP/Tag";
    const quality = report.rSquared == null ? "–"
      : number(report.rSquared) + " (" + report.buckets + " Fenster, " + number(report.spanHours) + " h)";
    const tr = document.createElement("tr");
    for (const value of [name, usedPercent == null ? "–" : number(usedPercent) + " %", space, trend,
      rising ? when(report.warningAt) : "–", rising ? when(report.fullAt) : "–", quality]) {
      const cell = document.createElement("td");
      cell.textContent = value;
      tr.append(cell);
    }
    return tr;
  }

  async function load(path) {
    const response = await fetch(path, { cache: "no-store" });
    if (!response.ok) throw new Error("Forecast unavailable");
    return response.json();
  }

  async function refresh() {
    try {
      const { drives } = await load("/api/forecast/drives");
      if (drives.length) {
        const rising = drives.filter(drive => drive.forecast.status === "rising").length;
        status.textContent = drives.length + (drives.length === 1 ? " Laufwerk" : " Laufwerke") +
          (rising ? " · bei " + rising + " nimmt der belegte Speicherplatz zu." : " · kein Laufwerk füllt sich messbar.");
        list.replaceChildren(...drives.map(drive => row(drive.drive, drive.usedPercent,
          size(drive.freeBytes) + " / " + size(drive.totalBytes), drive.forecast)));
        return;
      }
      // Older agents report only the system drive as a percentage.
      const report = await load("/api/forecast/disk");
      status.textContent = "Nur das Systemlaufwerk wird gemeldet. Starte den aktuellen Agent für alle Laufwerke.";
      list.replaceChildren(...(report.currentPercent == null ? []
        : [row("Systemlaufwerk", report.currentPercent, "–", report)]));
    } catch {
      status.textContent = "Speicherplatz-Prognose derzeit nicht verfügbar.";
      list.replaceChildren();
    } finally {
      setTimeout(refresh, 60000);
    }
  }
  refresh();
})();
