"use strict";

(() => {
  const status = document.getElementById("rca-status");
  const list = document.getElementById("rca-list");
  const labels = { waiting: "Warte auf Messwerte.", stale: "Messwerte sind veraltet.",
    learning: "Noch nicht genügend Messhistorie.", normal: "Keine Anomalien in den auswertbaren Messwerten.",
    anomaly: "Mögliche Ursachen; bitte durch weitere Messungen prüfen." };
  const number = value => new Intl.NumberFormat("de-DE", { maximumFractionDigits: 2 }).format(value);

  async function refresh() {
    try {
      const response = await fetch("/api/root-causes", { cache: "no-store" });
      if (!response.ok) throw new Error("RCA unavailable");
      const report = await response.json();
      status.textContent = (labels[report.status] ?? "Unbekannter Status.") +
        (report.multipleResources ? " Mehrere Ressourcen gleichzeitig auffällig; kein Kausalnachweis." : "");
      const rows = report.diagnoses.map(d => {
        const row = document.createElement("tr");
        const e = d.evidence;
        // Network metrics are rates in bytes per second; all other metrics are percentages.
        const rate = d.metric.startsWith("network");
        const value = v => rate ? formatRate(v) : number(v) + " %";
        const delta = v => rate ? formatRate(v) : number(v) + " PP";
        const evidence = value(e.current) + " (Median " + value(e.median) + ", Δ " +
          (e.deviationPoints < 0 ? "−" + delta(-e.deviationPoints) : delta(e.deviationPoints)) +
          ", Grenze " + delta(e.threshold) + ", Score " + number(e.score) + ", Baseline n=" + e.baselineSamples + ")";
        const pattern = (d.pattern === "sustained" ? "Anhaltend" : "Kurz / nicht bestätigt") +
          " · " + e.consecutiveSamples + " Messungen / " + number(e.spanSeconds) + " s";
        for (const value of [d.hypothesis, evidence, pattern, d.nextCheck]) {
          const cell = document.createElement("td");
          cell.textContent = value;
          row.append(cell);
        }
        return row;
      });
      list.replaceChildren(...rows);
    } catch {
      status.textContent = "Ursachenanalyse derzeit nicht verfügbar.";
      list.replaceChildren();
    } finally {
      setTimeout(refresh, 5000);
    }
  }
  refresh();
})();
