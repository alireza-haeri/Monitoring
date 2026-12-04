// Serves the admin console against a stub, so the design can be looked at without a database, a
// monitored application, or a running monitor.
//
// The console is a Razor Page, and rendering Razor needs the ASP.NET build - which is not what
// this is for. So it assembles the same document the page would: the navigation is read out of
// IndexModel.cs rather than copied here, so a section added to the model shows up here too. The
// stylesheet and the script are the real files, served from their real paths.
//
// Run from the repository root:  node ai/tools/preview-admin.mjs [port]

import { createServer } from "node:http";
import { readFileSync } from "node:fs";

const port = Number(process.argv[2] ?? 4173);

const read = path => readFileSync(path, "utf8");

const modelSource = read("Web.Monitoring/Pages/Admin/IndexModel.cs");
const iconSource = read("Web.Monitoring/Admin/AdminIcons.cs");
const stylesheet = read("Web.Monitoring/wwwroot/admin/admin.css");
const script = read("Web.Monitoring/wwwroot/admin/admin.js");

const sections = [...modelSource.matchAll(/new\("([^"]+)", "([^"]+)", "([^"]+)", "([^"]+)", "([^"]+)",/g)]
    .map(match => ({ key: match[1], label: match[2], icon: match[3], title: match[4], group: match[5] }));

const icons = Object.fromEntries([...iconSource.matchAll(/\["([^"]+)"\] = "([^"]+)"/g)].map(match => [match[1], match[2]]));

const svg = name =>
    `<span class="icon" aria-hidden="true"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="${icons[name] ?? ""}"/></svg></span>`;

const mark =
    `<span class="mark" aria-hidden="true"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 12h4l2.5-6 4 12 2.5-6h5"/></svg></span>`;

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
        healthTargets: [{ target: "landing", url: "http://localhost:5213/health", intervalSeconds: 90, initialDelaySeconds: 20, enabled: true }],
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

const host = {
    selfHealth: { enabled: true, url: "http://localhost:5214/health", intervalSeconds: 60, initialDelaySeconds: 10 },
    httpTimeoutSeconds: 15,
    unhealthyAfterConsecutiveFailures: 3,
    configPollSeconds: 20,
    watchdogPollSeconds: 60,
    watchdogStaleFactor: 4,
    sessionHours: 12,
    loginMaxAttempts: 5,
    loginLockMinutes: 15
};

// ---------------------------------------------------------------- the document

const groups = new Map();
for (const section of sections) {
    if (!groups.has(section.group)) groups.set(section.group, []);
    groups.get(section.group).push(section);
}

const navigation = [...groups].map(([group, items]) =>
    `<div class="nav-group"><p>${group}</p>${items.map(item =>
        `<button class="nav-item" type="button" data-section="${item.key}" data-title="${item.title}" data-sub="${item.key}" aria-current="${item.key === sections[0].key ? "true" : "false"}">${svg(item.icon)}<span>${item.label}</span></button>`).join("")}</div>`).join("");

const opening = sections[0];

const page = `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="color-scheme" content="dark light">
<title>Monitoring — design preview</title>
<link rel="stylesheet" href="/admin/admin.css">
<style>
  .preview-bar { position: sticky; top: 0; z-index: 999; display: flex; gap: 12px; align-items: center; flex-wrap: wrap;
    padding: 7px 16px; font: 12px/1.4 system-ui, sans-serif; background: #b45309; color: #fff; }
  .preview-bar b { font-weight: 700; }
</style>
</head>
<body>
<div class="preview-bar"><b>Design preview</b><span>Nothing here is real: the console is talking to a stub, so every button works and no change is saved. The second project shows a database in the health-only rung.</span></div>

<div id="console"
     data-csrf="preview-token"
     data-signed-in="true"
     data-username="admin"
     data-db-path="/srv/monitoring/App_Data/monitoring-config.db"
     data-using-db="true">
  <div class="shell">
    <aside class="side">
      <div class="brand">${mark}<div><b>Monitoring</b><span>admin console</span></div></div>
      <nav>${navigation}
        <div class="nav-group">
          <p>Watching</p>
          <select id="project-picker" aria-label="Project">
            ${projects.map(p => `<option value="${p.name}">${p.name} · ${p.database}</option>`).join("")}
          </select>
          <button class="nav-item" type="button" id="new-project">${svg("plus")}<span>New project</span></button>
        </div>
      </nav>
      <div class="side-foot"><div class="side-foot-row">
        <span class="tiny muted">admin</span>
        <button class="btn btn-ghost btn-sm" type="button" id="sign-out" title="Sign out" aria-label="Sign out">${svg("out")}</button>
      </div></div>
    </aside>

    <main class="main"><div class="wrap">
      <div class="top">
        <div id="page-head"><h1>${opening.title}</h1><p class="sub">${opening.key}</p></div>
        <div class="top-right" id="status-pills"></div>
      </div>
      <div id="view"></div>
    </div></main>
  </div>
</div>

<div id="message" class="toast" role="status" aria-live="polite"></div>

<script>
window.__preview = {
  projects: ${JSON.stringify(projects)},
  audit: ${JSON.stringify(audit)},
  host: ${JSON.stringify(host)}
};

window.fetch = (url, options) => {
  const path = String(url);
  const method = options?.method ?? "GET";
  const body = {};
  try { Object.assign(body, JSON.parse(options?.body ?? "{}")); } catch { /* not json */ }

  const store = window.__preview;

  if (path.includes("/admin/api/state")) {
    return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({
      status: "ok", projects: store.projects, probes: [], audit: store.audit,
      runningProbes: 5, host: store.host
    }) });
  }

  if (path.includes("/admin/api/projects") && method === "POST" && body.name) {
    const existing = store.projects.find(p => p.name === body.name);
    if (existing) Object.assign(existing, body);
    else store.projects.push(Object.assign({
      name: body.name, database: "Monitoring" + body.name, enabled: true, sortOrder: 0, connectionString: "",
      metricProbe: {}, healthTargets: [], retention: {}, storage: {}, capacity: {}, compaction: {}, storageState: {}
    }, body));
    return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ status: "ok" }) });
  }

  if (path.includes("/targets") && method === "POST") {
    const project = store.projects.find(p => p.name === body.name);
    if (project) {
      project.healthTargets = (project.healthTargets || []).filter(t => t.target !== body.target);
      project.healthTargets.push({
        target: body.target, url: body.url, intervalSeconds: body.intervalSeconds,
        initialDelaySeconds: body.initialDelaySeconds, enabled: body.enabled !== false
      });
    }
    return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ status: "ok" }) });
  }

  if (path.includes("/admin/api/projects/") && method === "DELETE") {
    store.projects = store.projects.filter(p => p.name !== decodeURIComponent(path.split("/").pop()));
    return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ status: "ok" }) });
  }

  return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({ status: "ok" }) });
};
</script>
<script>
${script}
</script>
</body>
</html>`;

// ---------------------------------------------------------------- the server

const server = createServer((request, response) => {
    const path = (request.url ?? "/").split("?")[0];

    if (path === "/admin/admin.css") {
        response.writeHead(200, { "Content-Type": "text/css; charset=utf-8", "Cache-Control": "no-store" });
        response.end(stylesheet);
        return;
    }

    if (path === "/admin/admin.js") {
        response.writeHead(200, { "Content-Type": "text/javascript; charset=utf-8", "Cache-Control": "no-store" });
        response.end(script);
        return;
    }

    response.writeHead(200, { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" });
    response.end(page);
});

server.listen(port, "0.0.0.0", () => {
    console.log(`the admin console preview is listening on http://0.0.0.0:${port} (${sections.length} sections, ${projects.length} projects)`);
});