import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { pathToFileURL } from "node:url";
import { test } from "node:test";

const executablePath = process.env.SWARMCODE_TERMINAL_BROWSER;
const driver = process.env.SWARMCODE_PLAYWRIGHT_MODULE;
const root = new URL("../SwarmCode.App/wwwroot/", import.meta.url);
const assets = new Map([
    ["/css/talavine-code-design.css", "text/css"],
    ["/css/app.css", "text/css"],
    ["/css/session.css", "text/css"],
    ["/vendor/xterm/xterm.css", "text/css"],
    ["/vendor/xterm/xterm.js", "text/javascript"],
    ["/vendor/xterm/addon-fit.js", "text/javascript"],
    ["/vendor/xterm/addon-search.js", "text/javascript"],
    ["/js/swarmcode.js", "text/javascript"],
    ["/js/task-terminal.js", "text/javascript"]
]);
const fixture = `<!doctype html>
<html data-theme="light">
<head>${[...assets.keys()].filter(path => path.endsWith(".css")).map(path => `<link rel="stylesheet" href="${path}">`).join("")}
<script src="/js/swarmcode.js"></script></head>
<body>
  <main class="sess-page">
    <aside style="width:236px;flex:none">Tasks</aside>
    <article class="sess-main">
      <header class="sess-header"><h1>Example task</h1></header>
      <section class="sess-command">
        <div class="sess-shells"><button class="sess-btn">Run command</button><button class="sess-btn">Terminal</button></div>
        <section class="sess-shell-panel sess-terminal">
          <div class="sess-terminal__toolbar">
            <button class="sess-btn">New terminal</button>
            <div class="sess-terminal__sessions"><button class="sess-chip sess-shell-chip">Command Prompt</button></div>
            <button class="sess-btn sess-terminal__action" id="stop">Stop</button>
          </div>
          <div class="sess-terminal__details"><span class="sess-terminal__location">Launch folder <code>C:\\example\\task</code></span><span>Running</span></div>
          <div class="sess-terminal__screen" data-task-terminal-input></div>
          <div class="sess-terminal__find"><input type="search" class="sc-input" placeholder="Find in terminal"><button class="sess-btn">Previous</button><button class="sess-btn">Next</button></div>
        </section>
      </section>
      <section class="sess-body"><div class="sess-transcript">Task transcript</div></section>
      <section class="sess-footer">
        <details class="sess-route-status"><summary>Fallback</summary></details>
        <div><textarea aria-label="Draft">Unsent draft</textarea></div>
        <button class="sess-btn" id="model">Model choices</button><button class="sess-btn" id="send">Send</button>
      </section>
    </article>
  </main>
</body>
</html>`;

async function withTerminal(run) {
    assert.ok(executablePath && driver, "Set SWARMCODE_TERMINAL_BROWSER and SWARMCODE_PLAYWRIGHT_MODULE to installed test binaries.");
    const { chromium } = await import(pathToFileURL(driver));
    const browser = await chromium.launch({ executablePath, headless: true });
    try {
        const context = await browser.newContext({ viewport: { width: 1320, height: 860 }, permissions: ["clipboard-read", "clipboard-write"] });
        const requested = [];
        const errors = [];
        const page = await context.newPage();
        page.on("pageerror", error => errors.push(error.message));
        await page.route("**/*", async route => {
            const url = new URL(route.request().url());
            if (url.origin === "https://terminal.test" && url.pathname === "/")
                return route.fulfill({ contentType: "text/html; charset=utf-8", body: fixture });
            const type = url.origin === "https://terminal.test" && assets.get(url.pathname);
            if (!type) {
                requested.push(url.href);
                return route.abort();
            }
            const body = await readFile(new URL(url.pathname.slice(1), root));
            return route.fulfill({ contentType: type, body });
        });
        await page.goto("https://terminal.test/");
        await page.evaluate(async () => {
            const { create } = await import("/js/task-terminal.js");
            window.host = document.querySelector("[data-task-terminal-input]");
            window.calls = [];
            window.opens = [];
            window.open = (...args) => window.opens.push(args);
            window.ops = {
                invokeMethodAsync(name, key, ...args) {
                    window.calls.push([name, key, ...args.map(arg => arg instanceof Uint8Array ? [...arg] : arg)]);
                    return window.hold && name === "WriteTerminal"
                        ? new Promise(resolve => { window.release = resolve; })
                        : Promise.resolve(true);
                }
            };
            window.create = create;
            window.terminal = create(window.host, window.ops, "first-view", 26100);
            window.swarmcode.registerShortcuts(window.ops);
        });
        await run(page);
        assert.deepEqual(requested, [], "renderer attempted a network request outside its local asset fixture");
        assert.deepEqual(errors, [], "uncaught browser errors");
    } finally {
        await browser.close();
    }
}

const writes = page => page.evaluate(() => window.calls.filter(call => call[0] === "WriteTerminal"));
const awaitWrites = (page, count) => page.waitForFunction(n => window.calls.filter(call => call[0] === "WriteTerminal").length >= n, count);

test("offline xterm acknowledges bytes, renders split UTF-8/VT, suppresses replay replies and accepts human Ctrl+C and paste", async () => {
    await withTerminal(async page => {
        const acknowledged = await page.evaluate(async () => {
            const bytes = new TextEncoder().encode("first café 🙂\r\n\x1b[?2004h\x1b[6n");
            const split = bytes.indexOf(0xc3) + 1;
            const stale = await window.terminal.write("old-view", bytes, true, false);
            const one = window.terminal.write("first-view", bytes.slice(0, split), true, false);
            const overlap = await window.terminal.write("first-view", bytes, true, false);
            const first = await one;
            const second = await window.terminal.write("first-view", bytes.slice(split), true, false);
            return [stale, overlap, first, second];
        });
        assert.deepEqual(acknowledged, [false, false, true, true]);
        await page.waitForFunction(() => document.querySelector(".xterm-rows")?.textContent.includes("first café 🙂"));
        assert.deepEqual(await writes(page), []);

        await page.evaluate(async () => {
            window.terminal.setInput("first-view", true, true);
            await navigator.clipboard.writeText("paste é");
            await window.terminal.write("first-view", new TextEncoder().encode("\x1b[6n"), true, false);
            const protocols = "\x1b]52;c;ZGFuZ2Vy\x07\x1b]8;;https://outside.invalid/\x07link\x1b]8;;\x07\x1b[6n";
            await window.terminal.write("first-view", new TextEncoder().encode(protocols), false, false);
        });
        await awaitWrites(page, 1);
        assert.equal((await writes(page)).length, 1);
        assert.match(Buffer.from((await writes(page))[0][2]).toString(), /^\x1b\[\d+;\d+R$/);
        await page.locator(".xterm-rows").getByText("link", { exact: true }).first().click({ modifiers: ["Control"], force: true });
        assert.equal(await page.evaluate(() => window.opens.length), 0);
        assert.equal(await page.evaluate(() => navigator.clipboard.readText()), "paste é");
        await page.locator(".xterm-helper-textarea").focus();
        await page.keyboard.press("Control+c");
        await page.keyboard.press("Control+n");
        await page.keyboard.press("Control+v");
        await awaitWrites(page, 4);
        const data = (await writes(page)).slice(1).map(call => Buffer.from(call[2]).toString());
        assert.deepEqual(data, ["\x03", "\x0e", "\x1b[200~paste é\x1b[201~"]);
        assert.equal(await page.evaluate(() => window.calls.some(call => call[0] === "OnShortcut")), false);

        assert.equal(await page.evaluate(() => window.terminal.find("first-view", "café", false)), true);
        assert.equal(await page.evaluate(() => window.terminal.find("first-view", "absent", true)), false);
    });
});

test("resize fits real DOM at both sizes and invalidates queued input when display detaches", async () => {
    await withTerminal(async page => {
        await page.evaluate(() => window.terminal.setInput("first-view", true, true));
        await page.waitForFunction(() => window.calls.some(call => call[0] === "ResizeTerminal"));
        const sizes = [];
        for (const theme of ["light", "dark"]) {
            for (const viewport of [{ width: 1320, height: 860 }, { width: 850, height: 660 }]) {
                await page.evaluate(theme => { document.documentElement.dataset.theme = theme; }, theme);
                await page.setViewportSize(viewport);
                const geometry = await page.evaluate(() => ({
                    screen: document.querySelector(".sess-terminal__screen").getBoundingClientRect().width,
                    controls: [".sess-route-status summary", "[aria-label=Draft]", "#model", "#send"].map(selector => {
                        const element = document.querySelector(selector);
                        const box = element.getBoundingClientRect();
                        return box.height > 0 && box.bottom <= innerHeight && box.right <= innerWidth;
                    })
                }));
                assert.ok(geometry.screen > 300);
                assert.ok(geometry.controls.every(Boolean), `${theme} ${viewport.width}x${viewport.height} clips composer controls`);
                sizes.push(geometry.screen);
            }
        }
        assert.ok(sizes[0] > sizes[1]);
        await page.waitForFunction(() => new Set(window.calls.filter(call => call[0] === "ResizeTerminal").map(call => call[2])).size >= 2);
        await page.locator(".xterm-helper-textarea").focus();
        await page.keyboard.press("Shift+Tab");
        assert.equal(await page.evaluate(() => document.activeElement.id), "stop");
        await page.locator(".xterm-helper-textarea").focus();
        await page.keyboard.press("Control+Tab");
        assert.equal(await page.evaluate(() => document.activeElement.placeholder), "Find in terminal");
        await page.locator(".xterm-helper-textarea").focus();
        await page.evaluate(() => { window.hold = true; });
        await page.keyboard.type("ab");
        await awaitWrites(page, 1);
        assert.deepEqual(await writes(page), [["WriteTerminal", "first-view", [97]]]);

        await page.evaluate(() => {
            window.terminal.setInput("first-view", false, false);
            window.hold = false;
            window.terminal.setInput("first-view", true, false);
        });
        assert.match(await page.locator(".sess-terminal__notice").textContent(), /Queued input was discarded/);
        await page.keyboard.type("z");
        assert.equal((await writes(page)).length, 1);
        await page.evaluate(() => window.release(false));
        await awaitWrites(page, 2);
        assert.deepEqual(await writes(page), [["WriteTerminal", "first-view", [97]], ["WriteTerminal", "first-view", [122]]]);

        await page.evaluate(() => { window.hold = true; });
        await page.keyboard.type("de");
        await awaitWrites(page, 3);
        await page.evaluate(() => {
            window.disposeReceipt = window.terminal.dispose();
            window.lateRelease = window.release;
            window.hold = false;
            document.querySelector("#model").focus();
            window.terminal = window.create(window.host, window.ops, "next-view", 26100);
            window.terminal.setInput("next-view", true, false);
        });
        assert.equal(await page.evaluate(() => document.activeElement.id), "model");
        await page.locator(".xterm-helper-textarea").focus();
        await page.keyboard.type("c");
        await awaitWrites(page, 4);
        assert.equal(await page.evaluate(() => window.disposeReceipt), 3);
        await page.evaluate(() => window.lateRelease(true));
        assert.deepEqual(await writes(page), [
            ["WriteTerminal", "first-view", [97]],
            ["WriteTerminal", "first-view", [122]],
            ["WriteTerminal", "first-view", [100]],
            ["WriteTerminal", "next-view", [99]]
        ]);
    });
});
