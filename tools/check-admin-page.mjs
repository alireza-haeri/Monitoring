// Renders the admin panel the way a browser does and asserts that it is actually usable.
//
// The panel is built entirely by JavaScript into an empty <div id="app">, so a single syntax
// error anywhere in the script leaves a blank white page - no error, no hint, and every test in
// the .NET suite still passing. That is what happened: the page parsed as C#, compiled, served,
// and rendered nothing at all.
//
// It also checks the two things that are easy to get wrong and hard to see:
//
//   - a handler attached with setAttribute is stringified, and a browser compiles that text as
//     the body of the handler, so a declaration is made and never called. The page looks complete
//     and no button on it works.
//   - a project cannot be created before a project exists, which is the one moment the create
//     form is needed most. The panel used to say "create one under Project" and then render
//     nothing, because the name field was read-only and the form was never reached.
//
// Run from the repository root:  node tools/check-admin-page.mjs

import { readFileSync } from "node:fs";
import { JSDOM, VirtualConsole } from "jsdom";

const problems = [];
const notes = [];

const source = readFileSync("Web.Monitoring/Admin/AdminPage.cs", "utf8");
const start = source.indexOf("<script>");
const end = source.indexOf("</script>");

if (start < 0 || end < 0) {
    console.error("::error title=admin page::AdminPage.cs has no <script> block");
    process.exit(1);
}

const template = source
    .slice(start + "<script>".length, end)
    .split("</html>")[0];

function page(overrides) {
    const values = {
        __CSRF__: "",
        __SIGNED_IN__: "false",
        __ENABLED__: "true",
        __USERNAME__: "",
        __DBPATH__: "/srv/app/App_Data/monitoring-config.db",
        __USINGDB__: "true",
        ...overrides,
    };

    const script = Object.entries(values).reduce(
        (text, [placeholder, value]) => text.replaceAll(placeholder, value),
        template);

    const leftovers = script.match(/__[A-Z]+__/g);
    if (leftovers) {
        problems.push(`the page still contains unreplaced placeholders: ${[...new Set(leftovers)].join(", ")}`);
    }

    return script;
}

// Several rounds of the event loop, so an await chain inside the page has finished before the
// assertions run.
const settle = () => new Promise(resolve => setTimeout(resolve, 0));

async function settleAsync(rounds = 6) {
    for (let i = 0; i < rounds; i += 1) await settle();
}

function render(script, prepare) {
    const console_ = new VirtualConsole();
    console_.on("jsdomError", error => {
        // The page reloads after signing in and jsdom does not implement navigation. That is the
        // browser's job to prove; here it is noise that hides real errors.
        if (!/Not implemented: navigation/.test(error.message)) {
            problems.push(`the page threw while running: ${error.message}`);
        }
    });

    return new JSDOM(
        `<!doctype html><html><body><div id="app"></div><script>${script}</script></body></html>`,
        {
            runScripts: "dangerously",
            url: "http://localhost:5214/admin",
            virtualConsole: console_,

            // The page fetches its state as soon as it loads, so the stub has to exist before the
            // document's scripts run rather than after the DOM has been built.
            beforeParse: window => { if (prepare) prepare(window); },
        });
}

const button = (document, text) =>
    [...document.querySelectorAll("button")].find(b => b.textContent.trim().toLowerCase() === text.toLowerCase());

const click = async (element, event) => {
    if (typeof element.onclick !== "function") return false;
    element.onclick(event ?? { preventDefault() {}, target: {} });
    await settleAsync();
    return true;
};

// ---------------------------------------------------------------- signed out

{
    const calls = [];

    const dom = render(page({}), window => {
        window.fetch = (url, options) => {
            calls.push({ url: String(url), method: options?.method ?? "GET" });
            return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({}) });
        };
    });

    await settleAsync();

    const document = dom.window.document;
    const app = document.getElementById("app");

    if (!app || app.children.length === 0) {
        problems.push(
            "the page rendered nothing: #app is empty. The script did not run - almost always a " +
            "syntax error, and a browser reports it only in the console.");
    }

    const username = document.querySelector('input[autocomplete="username"]');
    const password = document.querySelector('input[autocomplete="current-password"]');

    if (!username) problems.push("there is no username field, so nobody can sign in");
    if (!password) problems.push("there is no password field, so nobody can sign in");

    const signIn = button(document, "Sign in");

    if (!signIn) {
        problems.push("there is no Sign in button");
    } else if (typeof signIn.onclick !== "function") {
        problems.push("the Sign in button has no handler attached");
    } else {
        username.value = "admin";
        password.value = "a-password";
        await click(signIn, new dom.window.MouseEvent("click", { bubbles: true }));

        if (!calls.some(call => call.url.includes("/admin/api/login"))) {
            problems.push(
                "clicking Sign in did not call the login endpoint. The handler is attached as an " +
                "attribute rather than a property, so the browser treats it as a declaration and " +
                "never runs it.");
        }
    }
}

// ---------------------------------------------------------------- signed in, no projects

{
    const created = [];
    const calls = [];

    const dom = render(page({ __SIGNED_IN__: "true", __USERNAME__: "admin", __CSRF__: "token" }), window => {
        window.fetch = (url, options) => {
        const method = options?.method ?? "GET";
        calls.push({ url: String(url), method, body: options?.body });

        if (method === "POST" && String(url).includes("/admin/api/projects")) {
            let body = {};
            try { body = JSON.parse(options.body); } catch { /* not json */ }

            if (body.name && !created.some(p => p.name === body.name)) {
                created.push({
                    name: body.name,
                    enabled: body.enabled,
                    sortOrder: body.sortOrder,
                    connectionString: body.connectionString,
                    database: "Monitoring",
                    metricProbe: {},
                    healthTargets: [],
                    retention: {},
                    storage: {},
                    capacity: {},
                    compaction: {},
                });
            }
        }

        const payload = String(url).includes("/admin/api/state")
            ? {
                status: "ok",
                projects: created,
                probes: [],
                audit: [],
                runningProbes: 0,
                runningProjects: [],
                host: {},
                configDatabase: { path: "/srv/app/App_Data/monitoring-config.db", available: true, usingConfigDatabase: true },
                adminEnabled: true,
            }
            : { status: "ok" };

            return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve(payload) });
        };
    });

    await settleAsync();

    const document = dom.window.document;

    const newProject = button(document, "New project");

    if (!newProject) {
        problems.push(
            "there is no New project button, so a project cannot be created from the panel at all " +
            "- the empty state tells the operator to create one and then offers no way to.");
    } else {
        await click(newProject, new dom.window.MouseEvent("click", { bubbles: true }));

        const name = document.querySelector('input[placeholder="my-project"]');
        const connection = document.querySelector('input[placeholder^="Server="]');

        if (!name) {
            problems.push("New project does not open a form with a name field");
        } else if (name.hasAttribute("readonly")) {
            problems.push("the name field of the create form is read-only, so it cannot be filled in");
        }

        if (!connection) {
            problems.push("New project does not open a form with a connection string field");
        }

        if (name && connection) {
            name.value = "billing";
            connection.value = "Server=localhost,1433;Database=MonitoringBilling;TrustServerCertificate=True";

            const create = button(document, "Create project");

            if (!create) {
                problems.push("the create form has no Create project button");
            } else {
                await click(create, new dom.window.MouseEvent("click", { bubbles: true }));

                const posted = calls.find(call =>
                    call.method === "POST" && call.url.includes("/admin/api/projects"));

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
    }

    // A project that exists should be selectable, which is the other half of the same flow.
    const select = document.querySelector("select");

    if (created.length > 0 && !select) {
        notes.push("the project was created but the selector did not appear");
    }
}

// ---------------------------------------------------------------- signed in, with a project
//
// The panel is eight sections deep and every one of them is built by hand, so a section that
// throws leaves the operator staring at a half-drawn page with no error. This walks all of them
// and then drives the two forms that read their fields by property name rather than by position -
// the ones that silently post the wrong number when the layout changes.

{
    const calls = [];
    const configured = {
        name: "billing",
        enabled: true,
        sortOrder: 0,
        database: "MonitoringBilling",
        connectionString: "Server=localhost,1433;Database=MonitoringBilling;TrustServerCertificate=True",
        metricProbe: { enabled: true, url: "http://localhost:5105/metrics", intervalSeconds: 60, initialDelaySeconds: 5, hasToken: false },
        healthTargets: [
            { target: "api", url: "http://localhost:5105/health", intervalSeconds: 60, initialDelaySeconds: 0, enabled: true },
            { target: "ui", url: "http://localhost:5212/health", intervalSeconds: 120, initialDelaySeconds: 10, enabled: true }
        ],
        retention: {
            enabled: true,
            minimumRawMinutes: 30,
            tightenUnderPressure: true,
            rules: [{ name: "instant", pattern: "*_in_flight", rawRetentionMinutes: 60, levels: [{ bucketMinutes: 60, retentionDays: 2 }] }]
        },
        storage: { spanMinutes: 5, maxSpanMinutes: 1440, maxRowsPerTransaction: 5000 },
        capacity: { enabled: true, budgetTargetPercent: 75, trimPercent: 85, healthOnlyPercent: 93, emergencyPercent: 97, pollMinutes: 5 },
        compaction: { enabled: true, runAtHoursUtc: [2, 8, 14, 20] },
        storageState: {
            writeFaults: 0,
            metricWritesPaused: false,
            capacity: { usedMb: 812, maxMb: 2048, usedPercentOfMax: 39.6, level: "normal" },
            lastCompaction: { status: "completed", trigger: "schedule" }
        }
    };

    const dom = render(page({ __SIGNED_IN__: "true", __USERNAME__: "admin", __CSRF__: "token" }), window => {
        window.fetch = (url, options) => {
            const method = options?.method ?? "GET";
            calls.push({ url: String(url), method, body: options?.body });

            const payload = String(url).includes("/admin/api/state")
                ? {
                    status: "ok",
                    projects: [configured],
                    probes: [],
                    audit: [{ atUtc: "2026-12-03T04:20:00Z", actor: "admin", action: "login", detail: "session until 2026-12-03 16:20" }],
                    runningProbes: 4,
                    runningProjects: ["billing"],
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
    const app = document.getElementById("app");

    // Every project option must not claim to be selected: setting the attribute to the string
    // "null" marks all of them, and the browser then shows the first one whatever was picked.
    const options = [...document.querySelectorAll("select option")];

    if (options.length > 1 && options.filter(option => option.hasAttribute("selected")).length !== 1) {
        problems.push(
            `${options.filter(option => option.hasAttribute("selected")).length} of ${options.length} project options are marked selected, `
            + "so the switcher shows the wrong project");
    }

    const navItems = [...document.querySelectorAll(".nav-item")].filter(item => item.textContent.trim() !== "New project");
    const expected = ["Overview", "Probes", "Retention", "Capacity", "Writing", "Compaction", "Host", "Activity"];

    for (const label of expected) {
        const item = navItems.find(candidate => candidate.textContent.trim() === label);

        if (!item) {
            problems.push(`there is no ${label} section in the navigation`);
            continue;
        }

        const before = problems.length;
        await click(item, new dom.window.MouseEvent("click", { bubbles: true }));

        if (problems.length > before) continue;

        const rendered = document.querySelectorAll(".card, table.data, .banner");

        if (rendered.length === 0) {
            problems.push(`the ${label} section rendered nothing`);
        }

        // The capacity meter is the one number an operator looks at first; a section that renders
        // its settings without it has lost the point of existing.
        if (label === "Capacity" && !document.querySelector(".meter > i")) {
            problems.push("the Capacity section has no meter, so how full the database is cannot be seen at a glance");
        }

        if (label === "Activity" && !document.querySelector("table.data")) {
            problems.push("the Activity section has no table, so nothing that has been changed can be seen");
        }
    }

    // Host: every field is read by the property it is tagged with, so the posted body has to carry
    // all of them under the names the endpoint expects.
    await click(navItems.find(item => item.textContent.trim() === "Host"), new dom.window.MouseEvent("click", { bubbles: true }));

    const timeout = document.querySelector('input[data-property="httpTimeoutSeconds"]');

    if (!timeout) {
        problems.push("the Host section has no field tagged httpTimeoutSeconds");
    } else {
        timeout.value = "22";
        calls.length = 0;

        const save = button(document, "Save");
        await click(save, new dom.window.MouseEvent("click", { bubbles: true }));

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

    // Password: the endpoint this used to break. The panel has to send both fields under the
    // names the request record binds to.
    const current = document.querySelector('input[data-property="currentPassword"]');
    const next = document.querySelector('input[data-property="newPassword"]');

    if (!current || !next) {
        problems.push("the Host section has no password fields tagged currentPassword and newPassword");
    } else {
        current.value = "the-old-one";
        next.value = "a-new-long-one";
        calls.length = 0;

        await click(button(document, "Change password"), new dom.window.MouseEvent("click", { bubbles: true }));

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

// ---------------------------------------------------------------- report

if (problems.length > 0) {
    for (const problem of problems) console.error(`::error title=admin page::${problem}`);
    for (const note of notes) console.error(`::warning title=admin page::${note}`);
    console.error(`\n${problems.length} problem(s) with the admin page`);
    process.exit(1);
}

for (const note of notes) console.log(`note: ${note}`);
console.log("the admin page renders, its Sign in button reaches the login endpoint, and a project can be created");