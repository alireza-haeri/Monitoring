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

// ---------------------------------------------------------------- report

if (problems.length > 0) {
    for (const problem of problems) console.error(`::error title=admin page::${problem}`);
    for (const note of notes) console.error(`::warning title=admin page::${note}`);
    console.error(`\n${problems.length} problem(s) with the admin page`);
    process.exit(1);
}

for (const note of notes) console.log(`note: ${note}`);
console.log("the admin page renders, its Sign in button reaches the login endpoint, and a project can be created");