// Serves the admin panel with a stubbed backend, so the design can be looked at without a
// database, a monitored application, or a running monitor.
//
// The page is embedded in AdminPage.cs and fetches its state from /admin/api/state, so this
// installs a fetch in front of the page's own script that answers with a representative
// configuration: two projects, two health targets, a retention rule, a database that is a third
// full, and an audit trail. Everything the panel can show, it shows.
//
// Run from the repository root:  node tools/preview-admin.mjs [port]

import { createServer } from "node:http";
import { readFileSync } from "node:fs";

const port = Number(process.argv[2] ?? 4173);
const source = readFileSync("Web.Monitoring/Admin/AdminPage.cs", "utf8");
const start = source.indexOf("<script>");
const end = source.indexOf("</script>");

if (start < 0 || end < 0) {
    console.error("AdminPage.cs has no <script> block");
    process.exit(1);
}

const page = source
    .slice(start + "<script>".length, end)
    .replaceAll("__CSRF__", "preview-token")
    .replaceAll("__SIGNED_IN__", "true")
    .replaceAll("__ENABLED__", "true")
    .replaceAll("__USERNAME__", "admin")
    .replaceAll("__DBPATH__", "/srv/monitoring/App_Data/monitoring-config.db")
    .replaceAll("__USINGDB__", "true");

const projects = [
    {
        name: "billing",
        enabled: true,
        sortOrder: 0,
        database: "MonitoringBilling",
        connectionString: "Server=localhost,1433;Database=MonitoringBilling;User Id=monitor;Password=…;TrustServerCertificate=True",
        metricProbe: { enabled: true, url: "http://localhost:5105/metrics", intervalSeconds: 60, initialDelaySeconds: 5, hasToken: false },
        healthTargets: [
            { target: "api", url: "http://localhost:5105/health", intervalSeconds: 60, initialDelaySeconds: 0, enabled: true },
            { target: "ui", url: "http://localhost:5212/health", intervalSeconds: 120, initialDelaySeconds: 10, enabled: true }
        ],
        retention: {
            enabled: true,
            minimumRawMinutes: 30,
            tightenUnderPressure: true,
            rules: [
                { name: "instant", pattern: "*_in_flight", rawRetentionMinutes: 60, levels: [{ bucketMinutes: 60, retentionDays: 2 }] },
                { name: "business", pattern: "*_business_*", rawRetentionMinutes: 2880, levels: [{ bucketMinutes: 5, retentionDays: 14 }, { bucketMinutes: 60, retentionDays: 90 }] },
                { name: "everything else", pattern: "*", rawRetentionMinutes: 1440, levels: [] }
            ]
        },
        storage: { spanMinutes: 5, maxSpanMinutes: 1440, maxRowsPerTransaction: 5000, maxSpansPerPass: 200, spanPauseMilliseconds: 250, emergencyBatchRows: 20000, commandTimeoutSeconds: 120, runLogRetentionDays: 30, deduplicatePayloads: false },
        capacity: { enabled: true, budgetTargetPercent: 75, compactEarlyPercent: 75, trimPercent: 85, healthOnlyPercent: 93, emergencyPercent: 97, pollMinutes: 5, maxDatabaseSizeMb: 2048, emergencyMaxBatchesPerCycle: 200 },
        compaction: { enabled: true, triggerOnCapacity: true, shrinkAfterCompaction: false, pollMinutes: 15, minIntervalMinutes: 60, shrinkMinimumDeletedRows: 50000, passTimeoutSeconds: 900, runAtHoursUtc: [2, 8, 14, 20] },
        storageState: {
            writeFaults: 0,
            metricWritesPaused: false,
            capacity: { usedMb: 812, maxMb: 2048, usedPercentOfMax: 39.6, level: "normal" },
            lastCompaction: { status: "completed", trigger: "schedule" }
        }
    },
    {
        name: "landing",
        enabled: true,
        sortOrder: 1,
        database: "MonitoringLanding",
        connectionString: "Server=localhost,1433;Database=MonitoringLanding;User Id=monitor;Password=…;TrustServerCertificate=True",
        metricProbe: { enabled: false, url: "", intervalSeconds: 300, initialDelaySeconds: 30, hasToken: false },
        healthTargets: [
            { target: "landing", url: "http://localhost:5213/health", intervalSeconds: 90, initialDelaySeconds: 20, enabled: true }
        ],
        retention: { enabled: true, minimumRawMinutes: 30, tightenUnderPressure: true, rules: [] },
        storage: { spanMinutes: 10, maxSpanMinutes: 1440, maxRowsPerTransaction: 2000, maxSpansPerPass: 100, spanPauseMilliseconds: 500, emergencyBatchRows: 10000, commandTimeoutSeconds: 120, runLogRetentionDays: 30, deduplicatePayloads: false },
        capacity: { enabled: true, budgetTargetPercent: 75, compactEarlyPercent: 75, trimPercent: 85, healthOnlyPercent: 93, emergencyPercent: 97, pollMinutes: 5, maxDatabaseSizeMb: null, emergencyMaxBatchesPerCycle: 200 },
        compaction: { enabled: true, triggerOnCapacity: true, shrinkAfterCompaction: false, pollMinutes: 15, minIntervalMinutes: 60, shrinkMinimumDeletedRows: 50000, passTimeoutSeconds: 900, runAtHoursUtc: [2, 8, 14, 20] },
        storageState: {
            writeFaults: 2,
            metricWritesPaused: false,
            capacity: { usedMb: 1890, maxMb: 2048, usedPercentOfMax: 92.3, level: "health-only" },
            lastCompaction: { status: "partial", trigger: "capacity" }
        }
    }
];

const audit = [
    { atUtc: "2026-12-03T04:21:10Z", actor: "admin", action: "target-saved", detail: "billing/api" },
    { atUtc: "2026-12-03T04:18:02Z", actor: "admin", action: "project-created", detail: "landing" },
    { atUtc: "2026-12-03T04:02:44Z", actor: "admin", action: "login-failed", detail: "from 10.0.0.14" },
    { atUtc: "2026-12-03T04:02:31Z", actor: "admin", action: "login", detail: "session until 2026-12-03 16:02" }
];

const stub = `
window.fetch = (url, options) => {
  const path = String(url);
  const method = options?.method ?? "GET";
  const body = {};
  try { Object.assign(body, JSON.parse(options?.body ?? "{}")); } catch { /* not json */ }

  console.log("[preview]", method, path, body);

  if (path.includes("/admin/api/state")) {
    return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({
      status: "ok",
      projects: window.__projects,
      probes: [],
      audit: window.__audit,
      runningProbes: 5,
      runningProjects: ["billing", "landing"],
      host: {
        selfHealth: { enabled: true, url: "http://localhost:5214/health", intervalSeconds: 60, initialDelaySeconds: 10 },
        httpTimeoutSeconds: 15,
        unhealthyAfterConsecutiveFailures: 3,
        configPollSeconds: 20,
        watchdogPollSeconds: 60,
        watchdogStaleFactor: 4,
        sessionHours: 12,
        loginMaxAttempts: 5,
        loginLockMinutes: 15
      }
    }) });
  }

  if (path.includes("/admin/api/projects") && method === "POST" && body.name) {
    const existing = window.__projects.find(p => p.name === body.name);
    const next = Object.assign({}, existing || {
      name: body.name, database: "Monitoring" + body.name, enabled: true, sortOrder: 0,
      connectionString: "", metricProbe: {}, healthTargets: [], retention: {}, storage: {},
      capacity: {}, compaction: {}, storageState: {}
    }, body);
    if (existing) Object.assign(existing, body); else window.__projects.push(next);
    return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ status: "ok" }) });
  }

  if (path.includes("/targets") && method === "POST") {
    const project = window.__projects.find(p => p.name === (body.name || path.split("/")[4]));
    if (project) {
      project.healthTargets = (project.healthTargets || []).filter(t => t.target !== body.target);
      project.healthTargets.push({ target: body.target, url: body.url, intervalSeconds: body.intervalSeconds, initialDelaySeconds: body.initialDelaySeconds, enabled: body.enabled !== false });
    }
    return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ status: "ok" }) });
  }

  if (path.includes("/admin/api/projects/") && method === "DELETE") {
    const name = decodeURIComponent(path.split("/").pop());
    window.__projects = window.__projects.filter(p => p.name !== name);
    return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ status: "ok" }) });
  }

  return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ status: "ok" }) });
};
`;

const html = `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Monitoring — design preview</title>
<style>
  .preview-bar { position: fixed; left: 0; right: 0; top: 0; z-index: 999; display: flex; gap: 12px; align-items: center;
    padding: 6px 14px; font: 12px/1.4 system-ui, sans-serif; background: #b45309; color: #fff; }
  .preview-bar b { font-weight: 700; }
  body { padding-top: 30px; }
</style>
</head>
<body>
<div class="preview-bar"><b>Design preview</b><span>Nothing here is real: the panel is talking to a stub, so every button works and no change is saved. The amber project shows a database in the health-only rung.</span></div>
<script>window.__projects = ${JSON.stringify(projects)};window.__audit = ${JSON.stringify(audit)};</script>
<script>${stub}</script>
<script>${page}</script>
</body>
</html>`;

const server = createServer((request, response) => {
    response.writeHead(200, { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" });
    response.end(html);
});

server.listen(port, "0.0.0.0", () => {
    console.log(`the admin panel preview is listening on http://0.0.0.0:${port}`);
});