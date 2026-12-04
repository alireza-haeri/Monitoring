// Checks the admin console: the page Razor renders, the stylesheet, and the script that fills it.
//
// The console is three files now - Pages/Admin/Index.cshtml, wwwroot/admin/admin.css and
// wwwroot/admin/admin.js - and each of them can fail in a way the .NET suite cannot see. A Razor
// file with a typo in an attribute compiles and renders the wrong thing. A script with a syntax
// error leaves an empty <div id="view"> and no error anywhere. An icon name that does not exist
// in AdminIcons draws an empty box next to a word.
//
// So this renders the shell the way Razor would - the navigation is built from the same list the
// model holds, read out of IndexModel.cs rather than copied here - runs the real admin.js inside
// it, and asserts that the panel is actually usable: that signing in reaches the login endpoint,
// that every section draws something, that a project can be created before any project exists,
// and that the Host and password forms post the fields the endpoints bind to.
//
// Run from the repository root:  node ai/tools/check-admin-page.mjs

import { readFileSync } from "node:fs";
import { JSDOM, VirtualConsole } from "jsdom";

const problems = [];
const notes = [];

const read = path => readFileSync(path, "utf8");

const pageSource = read("Web.Monitoring/Pages/Admin/Index.cshtml");
const layoutSource = read("Web.Monitoring/Pages/Shared/_AdminLayout.cshtml");
const modelSource = read("Web.Monitoring/Pages/Admin/IndexModel.cs");
const iconSource = read("Web.Monitoring/Admin/AdminIcons.cs");
const script = read("Web.Monitoring/wwwroot/admin/admin.js");
const stylesheet = read("Web.Monitoring/wwwroot/admin/admin.css");

// ---------------------------------------------------------------- the page and its model

if (!pageSource.includes('@page "/admin"')) {
    problems.push('Index.cshtml has no @page "/admin" directive, so the console is not routed');
}

for (const attribute of ["data-csrf", "data-signed-in", "data-username", "data-db-path", "data-using-db"]) {
    if (!pageSource.includes(attribute)) {
        problems.push(`the page does not expose ${attribute}, so the script cannot be told who is signed in`);
    }
}

for (const id of ["view", "message", "sign-in", "project-picker", "new-project", "sign-out", "page-head", "status-pills"]) {
    if (!pageSource.includes(`id="${id}"`)) {
        problems.push(`the page has no element with id="${id}", which the script looks for by name`);
    }
}

if (!layoutSource.includes('href="/admin/admin.css"') || !layoutSource.includes('src="/admin/admin.js"')) {
    problems.push("the layout does not reference the stylesheet and the script");
}

if (!stylesheet.includes("--accent") || !stylesheet.includes("prefers-color-scheme")) {
    problems.push("the stylesheet has lost its design tokens or its light theme");
}

// The navigation is built from the model's list, so the model is the only place the sections are
// named. Reading it out here keeps this check honest: it tests the shell that will exist, not a
// copy of it.
const sections = [...modelSource.matchAll(/new\("([^"]+)", "([^"]+)", "([^"]+)", "([^"]+)", "([^"]+)",/g)]
    .map(match => ({ key: match[1], label: match[2], icon: match[3], title: match[4], group: match[5] }));

if (sections.length < 8) {
    problems.push(`the model lists ${sections.length} sections; the console needs eight`);
}

const definedIcons = new Set([...iconSource.matchAll(/\["([^"]+)"\] =/g)].map(match => match[1]));

for (const section of sections) {
    if (!definedIcons.has(section.icon)) {
        problems.push(`the "${section.key}" section asks for an icon named "${section.icon}" that AdminIcons does not define`);
    }
}

const usedIcons = [...iconSource.matchAll(/Paths\[/g)].length;
if (usedIcons > definedIcons.size) {
    notes.push("AdminIcons reads its own table by index; harmless, but worth a look");
}

// ---------------------------------------------------------------- running it

const settle = () => new Promise(resolve => setTimeout(resolve, 0));

async function settleAsync(rounds = 8) {
    for (let i = 0; i < rounds; i += 1) await settle();
}

function navigation() {
    const groups = new Map();
    for (const section of sections) {
        if (!groups.has(section.group)) groups.set(section.group, []);
        groups.get(section.group).push(section);
    }

    return [...groups].map(([group, items]) => `<div class="nav-group"><p>${group}</p>${items.map(item =>
        `<button class="nav-item" type="button" data-section="${item.key}" data-title="${item.title}" data-sub="${item.key} of the console" aria-current="${item.key === sections[0].key ? "true" : "false"}">${item.label}</button>`).join("")}</div>`).join("");
}

function shell({ signedIn, projects, username = "admin" }) {
    const attributes = [
        'data-csrf="token"',
        `data-signed-in="${signedIn ? "true" : "false"}"`,
        `data-username="${username}"`,
        'data-db-path="/srv/app/App_Data/monitoring-config.db"',
        'data-using-db="true"'
    ].join(" ");

    const body = !signedIn
        ? `<div class="auth"><div class="auth-card"><form id="sign-in" class="stack" novalidate>
             <label class="field"><span>Username</span><input name="username" autocomplete="username"></label>
             <label class="field"><span>Password</span><input name="password" type="password" autocomplete="current-password"></label>
             <button class="btn btn-primary" type="submit">Sign in</button>
           </form></div></div>`
        : `<div class="shell"><aside class="side"><nav>${navigation()}</nav>
             <div class="nav-group"><p>Watching</p>
               <select id="project-picker">${projects.map(p => `<option value="${p.name}">${p.name}</option>`).join("")}</select>
               <button class="nav-item" type="button" id="new-project">New project</button>
             </div>
             <div class="side-foot"><div class="side-foot-row">
               <span class="tiny muted">${username}</span>
               <button class="btn btn-ghost btn-sm" type="button" id="sign-out">out</button>
             </div></div>
           </aside>
           <main class="main"><div class="wrap">
             <div class="top"><div id="page-head"><h1>Project</h1><p class="sub">the first section</p></div>
               <div class="top-right" id="status-pills"></div></div>
             <div id="view"></div>
           </div></main>
           </div>`;

    return `<!doctype html><html><head><link rel="stylesheet" href="/admin/admin.css"></head>
      <body><div id="console" ${attributes}>${body}</div>
      <div id="message" class="toast" role="status" aria-live="polite"></div></body></html>`;
}

function render(html, prepare) {
    const console_ = new VirtualConsole();
    console_.on("jsdomError", error => {
        // The page reloads after signing in and jsdom does not implement navigation. That is the
        // browser's job to prove; here it is noise that hides real errors.
        if (!/Not implemented: navigation/.test(error.message)) {
            problems.push(`the page threw while running: ${error.message}`);
        }
    });

    // The script is the real file, inlined as the page's own script rather than linked: jsdom
    // would have to fetch it from a server that is not running. beforeParse is where the fetch
    // stub goes, because the page's script runs as soon as the document is parsed and anything
    // assigned afterwards is too late.
    const withScript = html.replace("</body>", "<script>" + script + "</script></body>");

    return new JSDOM(withScript, {
        runScripts: "dangerously",
        url: "http://localhost:5214/admin",
        virtualConsole: console_,
        beforeParse: window => { if (prepare) prepare(window); }
    });
}

const button = (document, text) =>
    [...document.querySelectorAll("button")].find(b => b.textContent.trim().toLowerCase() === text.toLowerCase());

const click = async (element, event) => {
    if (!element) return false;
    if (typeof element.onclick === "function") element.onclick(event ?? { preventDefault() {}, target: {}, currentTarget: element });
    else element.dispatchEvent(new element.ownerDocument.defaultView.MouseEvent("click", { bubbles: true }));
    await settleAsync();
    return true;
};

// ---------------------------------------------------------------- signed out

{
    const calls = [];

    const dom = render(shell({ signedIn: false, projects: [] }), window => {
        window.fetch = (url, options) => {
            calls.push({ url: String(url), method: options?.method ?? "GET" });
            return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({}) });
        };
    });

    await settleAsync();

    const document = dom.window.document;
    const form = document.getElementById("sign-in");

    if (!form) {
        problems.push("there is no sign-in form, so nobody can sign in");
    } else {
        form.elements.username.value = "admin";
        form.elements.password.value = "a-password";

        form.dispatchEvent(new dom.window.Event("submit", { bubbles: true, cancelable: true }));
        await settleAsync();

        if (!calls.some(call => call.url.includes("/admin/api/login"))) {
            problems.push("submitting the sign-in form did not call the login endpoint");
        }
    }
}

// ---------------------------------------------------------------- signed in, with a project

{
    const configured = {
        name: "billing",
        enabled: true,
        sortOrder: 0,
        database: "MonitoringBilling",
        metricProbe: { enabled: true, url: "http://localhost:5105/metrics", intervalSeconds: 60, initialDelaySeconds: 5, hasToken: false },
        healthTargets: [
            { target: "api", url: "http://localhost:5105/health", intervalSeconds: 60, initialDelaySeconds: 0, enabled: true }
        ],
        retention: {
            enabled: true,
            minimumRawMinutes: 30,
            tightenUnderPressure: true,
            rules: [{ name: "instant", pattern: "*_in_flight", rawRetentionMinutes: 60, levels: [{ bucketMinutes: 60, retentionDays: 2 }] }]
        },
        // Every setting each section draws, under the names the API writes them with. A section
        // that asks for a name the state does not carry draws an empty field, and an empty field
        // that is saved writes an empty value over a setting that was working - so the fixture
        // carries all of them and the check below insists none of them came back empty.
        storage: {
            spanMinutes: 5, maxSpanMinutes: 1440, maxRowsPerTransaction: 50000, maxSpansPerPass: 500,
            spanPauseMilliseconds: 250, emergencyBatchRows: 20000, commandTimeoutSeconds: 120, runLogRetentionDays: 30
        },
        capacity: {
            enabled: true, budgetTargetPercent: 75, compactEarlyPercent: 75, trimPercent: 85,
            healthOnlyPercent: 93, emergencyPercent: 97, pollMinutes: 5, maxDatabaseSizeMb: 20480,
            emergencyMaxBatchesPerCycle: 200
        },
        compaction: {
            enabled: true, runAtHoursUtc: [2, 8], pollMinutes: 15, minIntervalMinutes: 120,
            shrinkMinimumDeletedRows: 50000, passTimeoutSeconds: 1800
        },
        storageState: {
            writeFaults: 0,
            metricWritesPaused: false,
            capacity: { usedMb: 812, maxMb: 2048, usedPercentOfMax: 39.6, level: "normal" },
            lastCompaction: { status: "completed", trigger: "schedule" }
        }
    };

    const calls = [];

    const dom = render(shell({ signedIn: true, projects: [configured] }), window => {
        window.fetch = (url, options) => {
            const method = options?.method ?? "GET";
            calls.push({ url: String(url), method, body: options?.body });

            const payload = String(url).includes("/admin/api/state")
                ? {
                    status: "ok",
                    projects: [configured],
                    probes: [],
                    audit: [{ atUtc: "2026-12-03T04:20:00Z", actor: "admin", action: "login", detail: "session" }],
                    runningProbes: 4,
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
                }
                : { status: "ok" };

            return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve(payload) });
        };
    });

    await settleAsync();

    const document = dom.window.document;
    const view = document.getElementById("view");

    if (!view || view.children.length === 0) {
        problems.push("the console drew nothing: #view is empty after the state was fetched");
    }

    const navItems = [...document.querySelectorAll(".nav-item[data-section]")];
    const expected = sections.map(section => section.label);

    for (const label of expected) {
        const item = navItems.find(candidate => candidate.textContent.trim() === label);

        if (!item) {
            problems.push(`there is no ${label} section in the navigation`);
            continue;
        }

        const before = problems.length;
        await click(item);

        if (problems.length > before) continue;

        if (document.querySelectorAll("#view .card, #view table.data, #view .banner").length === 0) {
            problems.push(`the ${label} section rendered nothing`);
        }

        if (label === "Capacity" && !document.querySelector("#view .meter > i")) {
            problems.push("the Capacity section has no meter, so how full the database is cannot be seen at a glance");
        }

        if (label === "Activity" && !document.querySelector("#view table.data")) {
            problems.push("the Activity section has no table, so nothing that has been changed can be seen");
        }

        // A number field drawn empty is a field whose name does not match the name the API wrote
        // the setting under. It looks like an unset option and behaves worse than one: saving it
        // sends an empty value, and the setting it overwrote was working.
        if (label === "Writing" || label === "Compaction" || label === "Capacity") {
            for (const input of document.querySelectorAll('#view input[type="number"][data-property]')) {
                if (String(input.value).trim() === "") {
                    problems.push(`the ${label} section drew ${input.getAttribute("data-property")} empty`);
                }
            }
        }
    }

    // Host: every field is read by the property it is tagged with, so the posted body has to carry
    // all of them under the names the endpoint binds to.
    await click(navItems.find(item => item.textContent.trim() === "Host"));

    const timeout = document.querySelector('input[data-property="httpTimeoutSeconds"]');

    if (!timeout) {
        problems.push("the Host section has no field tagged httpTimeoutSeconds");
    } else {
        timeout.value = "22";
        calls.length = 0;

        await click(button(document, "Save"));

        const posted = calls.find(call => call.method === "POST" && call.url.includes("/admin/api/host"));

        if (!posted) {
            problems.push("saving the Host section did not post to /admin/api/host");
        } else {
            let body = {};
            try { body = JSON.parse(posted.body); } catch { /* not json */ }

            if (body.httpTimeoutSeconds !== 22) {
                problems.push(`the host timeout was posted as ${body.httpTimeoutSeconds}, not 22 - the fields are being read by position`);
            }

            for (const key of ["selfHealth", "configPollSeconds", "watchdogPollSeconds", "sessionHours", "loginMaxAttempts"]) {
                if (body[key] === undefined) problems.push(`the host payload is missing ${key}`);
            }
        }
    }

    // Password: the endpoint this used to break on the server side. The panel has to send both
    // fields under the names the request record binds to.
    const current = document.querySelector('input[data-property="currentPassword"]');
    const next = document.querySelector('input[data-property="newPassword"]');

    if (!current || !next) {
        problems.push("the Host section has no password fields tagged currentPassword and newPassword");
    } else {
        current.value = "the-old-one";
        next.value = "a-new-long-one";
        calls.length = 0;

        await click(button(document, "Change password"));

        const posted = calls.find(call => call.method === "POST" && call.url.includes("/admin/api/password"));

        if (!posted) {
            problems.push("changing the password did not post to /admin/api/password");
        } else {
            let body = {};
            try { body = JSON.parse(posted.body); } catch { /* not json */ }

            if (body.currentPassword !== "the-old-one" || body.newPassword !== "a-new-long-one") {
                problems.push("the password change posted the wrong fields");
            }
        }
    }
}

// ---------------------------------------------------------------- signed in, no projects

{
    const created = [];
    const calls = [];

    const dom = render(shell({ signedIn: true, projects: [] }), window => {
        window.fetch = (url, options) => {
            const method = options?.method ?? "GET";
            calls.push({ url: String(url), method, body: options?.body });

            if (method === "POST" && String(url).includes("/admin/api/projects")) {
                let body = {};
                try { body = JSON.parse(options.body); } catch { /* not json */ }

                if (body.name && !created.some(p => p.name === body.name)) {
                    created.push({ name: body.name, database: "Monitoring", healthTargets: [], retention: {}, storage: {}, capacity: {}, compaction: {} });
                }
            }

            const payload = String(url).includes("/admin/api/state")
                ? { status: "ok", projects: created, probes: [], audit: [], runningProbes: 0, host: {} }
                : { status: "ok" };

            return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve(payload) });
        };
    });

    await settleAsync();

    const document = dom.window.document;

    // A project that exists must be selectable, and the empty state must offer the way to create
    // one: the moment the create form is needed most is the moment there is nothing to select.
    const create = button(document, "New project");

    if (!create) {
        problems.push("there is no way to create a project when none exists");
    } else {
        await click(create);

        const name = document.querySelector('input[placeholder="my-project"]');
        const connection = document.querySelector('input[placeholder^="Server="]');

        if (!name) problems.push("New project does not open a form with a name field");
        else if (name.hasAttribute("readonly")) problems.push("the name field of the create form is read-only");
        if (!connection) problems.push("New project does not open a form with a connection string field");

        if (name && connection) {
            name.value = "billing";
            connection.value = "Server=localhost,1433;Database=MonitoringBilling;TrustServerCertificate=True";
            calls.length = 0;

            await click(button(document, "Create project"));

            const posted = calls.find(call => call.method === "POST" && call.url.includes("/admin/api/projects"));

            if (!posted) {
                problems.push("clicking Create project did not post to /admin/api/projects");
            } else {
                let body = {};
                try { body = JSON.parse(posted.body); } catch { /* not json */ }

                if (body.name !== "billing") problems.push(`the project was posted as '${body.name}', not 'billing'`);
                if (!body.connectionString) problems.push("the project was posted without a connection string");
            }

            if (created.length !== 1) {
                problems.push(`the panel kept ${created.length} project(s) after creating one; it should keep 1`);
            }
        }
    }

    const picker = document.getElementById("project-picker");

    if (created.length > 0 && !picker) {
        notes.push("the project was created but the selector did not appear");
    }
}

// ---------------------------------------------------------------- report

if (problems.length > 0) {
    for (const problem of problems) console.error(`::error title=admin console::${problem}`);
    for (const note of notes) console.error(`::warning title=admin console::${note}`);
    console.error(`\n${problems.length} problem(s) with the admin console`);
    process.exit(1);
}

for (const note of notes) console.log(`note: ${note}`);
console.log(`the admin console renders ${sections.length} sections, signs in, creates a project, and posts the host and password forms`);