"use strict";

(() => {
  const status = document.getElementById("forecast-status");
  const list = document.getElementById("forecast-list");
  const labels = { waiting: "Noch keine Speicherplatz-Messungen vorhanden.",
    learning: "Noch nicht genügend Messhistorie (mindestens 1 Stunde).",
    stable: "Belegter Speicherplatz ist stabil.", decreasing: "Belegter Speicherplatz nimmt ab.",
    rising: "Belegter Speicherplatz nimmt zu." };
  const number = value => new Intl.NumberFormat("de-DE", { maximumFractionDigits: 2 }).format(value);
  const when = value => value == null ? "nicht innerhalb eines Jahres"
    : new Date(value) <= new Date() ? "bereits erreicht"
    : new Date(value).toLocaleString("de-DE", { dateStyle: "medium", timeStyle: "short" });

  async function refresh() {
    try {
      const response = await fetch("/api/forecast/disk", { cache: "no-store" });
      if (!response.ok) throw new Error("Forecast unavailable");
      const report = await response.json();
      status.textContent = labels[report.status] ?? "Unbekannter Status.";
      if (report.trendPercentPerDay == null) { list.replaceChildren(); return; }
      const row = document.createElement("tr");
      const trend = (report.trendPercentPerDay > 0 ? "+" : "") + number(report.trendPercentPerDay) + " PP/Tag";
      const rising = report.status === "rising";
      for (const value of [number(report.currentPercent) + " %", trend,
        rising ? when(report.warningAt) : "–", rising ? when(report.fullAt) : "–",
        number(report.rSquared) + " (" + report.buckets + " Fenster, " + number(report.spanHours) + " h)"]) {
        const cell = document.createElement("td");
        cell.textContent = value;
        row.append(cell);
      }
      list.replaceChildren(row);
    } catch {
      status.textContent = "Speicherplatz-Prognose derzeit nicht verfügbar.";
      list.replaceChildren();
    } finally {
      setTimeout(refresh, 60000);
    }
  }
  refresh();
})();
