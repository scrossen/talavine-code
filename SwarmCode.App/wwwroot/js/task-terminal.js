import { Terminal } from "../vendor/xterm/xterm.js";
import { FitAddon } from "../vendor/xterm/addon-fit.js";
import { SearchAddon } from "../vendor/xterm/addon-search.js";

const maxInput = 16 * 1024;
const maxPendingBytes = 64 * 1024;
const maxPendingActions = 64;
const encoder = new TextEncoder();
const queuedDiscarded = 1;
const deliveryUncertain = 2;

export function create(host, bridge, key, windowsBuild) {
    const viewport = document.createElement("div");
    viewport.className = "sess-terminal__viewport";
    const notice = document.createElement("div");
    notice.className = "sess-terminal__notice";
    notice.setAttribute("role", "status");
    host.append(viewport, notice);

    const fit = new FitAddon();
    const search = new SearchAddon();
    const terminal = new Terminal({
        allowProposedApi: false,
        altClickMovesCursor: false,
        disableStdin: true,
        linkHandler: { activate() {} },
        logLevel: "off",
        minimumContrastRatio: 4.5,
        screenReaderMode: true,
        scrollback: 2000,
        windowsPty: { backend: "conpty", buildNumber: windowsBuild }
    });
    terminal.loadAddon(fit);
    terminal.loadAddon(search);
    terminal.parser.registerOscHandler(8, () => true);
    terminal.parser.registerOscHandler(52, () => true);
    terminal.open(viewport);
    terminal.textarea.setAttribute("aria-label", "Terminal input. Ctrl+Tab moves to Find. Shift+Tab moves back.");

    let disposed = false;
    let enabled = false;
    let suppressReplies = false;
    let acknowledge = null;
    let sending = false;
    let releaseSend = null;
    let inputEpoch = 0;
    let pendingBytes = 0;
    let inFlightBytes = 0;
    let detachReceipt = 0;
    let lastSize;
    let fitAfterDrain = false;
    let resizeFrame = 0;
    let noticeTimer = 0;
    const actions = [];

    const current = observed => !disposed && host.isConnected && observed === key;

    function showNotice(message) {
        notice.textContent = message;
        clearTimeout(noticeTimer);
        noticeTimer = setTimeout(() => { notice.textContent = ""; }, 4000);
    }

    function enqueue(action) {
        if (!current(key) || !enabled) return false;
        const tail = actions.at(-1);
        if (action.method === "ResizeTerminal" && tail?.method === action.method) {
            actions[actions.length - 1] = action;
            return true;
        }
        if (actions.length >= maxPendingActions || pendingBytes + inFlightBytes + action.bytes > maxPendingBytes) {
            if (action.bytes > 0) showNotice("Terminal input is busy. Try again after it catches up.");
            else fitAfterDrain = true;
            return false;
        }
        actions.push(action);
        pendingBytes += action.bytes;
        void send();
        return true;
    }

    function sendToOwner(action) {
        return new Promise(resolve => {
            releaseSend = () => resolve(false);
            bridge.invokeMethodAsync(action.method, key, ...action.args).then(resolve, () => resolve(false));
        });
    }

    async function send() {
        if (sending) return;
        sending = true;
        try {
            while (current(key) && enabled && actions.length > 0) {
                const action = actions.shift();
                const epoch = inputEpoch;
                pendingBytes -= action.bytes;
                inFlightBytes = action.bytes;
                let accepted;
                try { accepted = await sendToOwner(action); }
                catch { accepted = false; }
                releaseSend = null;
                if (!accepted && action.bytes > 0) detachReceipt |= deliveryUncertain;
                inFlightBytes = 0;
                if (!current(key) || !enabled) break;
                if (inputEpoch !== epoch) continue;
                if (!accepted) {
                    if (actions.some(queued => queued.bytes > 0)) detachReceipt |= queuedDiscarded;
                    actions.length = 0;
                    pendingBytes = 0;
                    lastSize = null;
                    fitAfterDrain = false;
                    showNotice("The terminal could not accept input. Check its status before retyping.");
                }
            }
        } finally {
            inFlightBytes = 0;
            sending = false;
            if (fitAfterDrain) {
                fitAfterDrain = false;
                scheduleFit();
            }
        }
    }

    function acceptBytes(bytes) {
        if (!enabled || suppressReplies || bytes.length === 0) return;
        if (bytes.length > maxInput) {
            showNotice("Paste up to 16 KB at a time.");
            return;
        }
        enqueue({ method: "WriteTerminal", args: [bytes], bytes: bytes.length });
    }

    terminal.onData(value => {
        if (enabled && !suppressReplies) acceptBytes(encoder.encode(value));
    });
    terminal.onBinary(value => {
        if (enabled && !suppressReplies) acceptBytes(Uint8Array.from(value, character => character.charCodeAt(0)));
    });
    terminal.attachCustomKeyEventHandler(event => {
        if (event.key === "Tab" && event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey) {
            event.preventDefault();
            if (event.type === "keydown") host.parentElement.querySelector(".sess-terminal__find input")?.focus();
            return false;
        }
        if (event.key === "Tab" && event.shiftKey) return false;
        if (event.ctrlKey && !event.altKey && !event.metaKey && event.key.toLowerCase() === "v") return false;
        return true;
    });
    // Keep paste user-initiated and plain text. xterm applies the shell's bracketed-paste mode.
    function paste(event) {
        event.preventDefault();
        event.stopImmediatePropagation();
        if (!event.isTrusted || !current(key) || !enabled) return;
        const value = event.clipboardData?.getData("text/plain") ?? "";
        if (value.length > maxInput || encoder.encode(value).length > maxInput) {
            showNotice("Paste up to 16 KB at a time.");
            return;
        }
        if (value.length > 0) terminal.paste(value);
    }
    host.addEventListener("paste", paste, true);

    function updateAppearance() {
        const styles = getComputedStyle(host);
        const token = name => styles.getPropertyValue(name).trim();
        terminal.options.theme = {
            background: token("--sc-sunken"),
            foreground: token("--sc-text"),
            cursor: token("--sc-text"),
            selectionBackground: token("--sc-accent-soft")
        };
        terminal.options.fontFamily = token("--sc-font-mono");
        terminal.options.fontSize = Math.max(10, Math.round(parseFloat(styles.fontSize)));
        scheduleFit();
    }

    function scheduleFit() {
        if (resizeFrame || disposed) return;
        resizeFrame = requestAnimationFrame(() => {
            resizeFrame = 0;
            if (!current(key) || viewport.clientWidth <= 0 || viewport.clientHeight <= 0) return;
            const size = fit.proposeDimensions();
            if (!size) return;
            const cols = Math.max(2, Math.min(500, size.cols));
            const rows = Math.max(2, Math.min(300, size.rows));
            if (terminal.cols !== cols || terminal.rows !== rows) terminal.resize(cols, rows);
            if (!enabled || (lastSize?.cols === cols && lastSize.rows === rows)) return;
            const previous = lastSize;
            lastSize = { cols, rows };
            if (!enqueue({ method: "ResizeTerminal", args: [cols, rows], bytes: 0 })) lastSize = previous;
        });
    }
    const sizeObserver = new ResizeObserver(scheduleFit);
    sizeObserver.observe(viewport);
    const themeObserver = new MutationObserver(updateAppearance);
    themeObserver.observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme", "style"] });
    updateAppearance();

    return {
        setInput(observed, allow, focus) {
            if (!current(observed)) return false;
            enabled = allow;
            terminal.options.disableStdin = !allow;
            if (allow) {
                scheduleFit();
                if (focus && (document.activeElement === document.body ||
                    host.closest(".sess-terminal")?.contains(document.activeElement))) terminal.focus();
            } else {
                inputEpoch++;
                if (actions.some(action => action.bytes > 0)) {
                    detachReceipt |= queuedDiscarded;
                    showNotice("Queued input was discarded. Check the terminal before retyping.");
                }
                actions.length = 0;
                pendingBytes = 0;
                lastSize = null;
                fitAfterDrain = false;
            }
            return true;
        },
        write(observed, bytes, replay, reset) {
            if (!current(observed) || acknowledge) return false;
            if (reset) terminal.reset();
            if (bytes.length === 0) return true;
            // xterm's Uint8Array decoder carries split UTF-8 and VT sequences. Its
            // callback bounds each in-flight page and advances the host cursor.
            suppressReplies = replay;
            return new Promise(resolve => {
                acknowledge = resolve;
                terminal.write(bytes, () => {
                    if (acknowledge !== resolve) return;
                    acknowledge = null;
                    suppressReplies = false;
                    resolve(current(observed));
                });
            });
        },
        find(observed, text, backwards) {
            if (!current(observed)) return false;
            if (!text) {
                terminal.clearSelection();
                return false;
            }
            return backwards ? search.findPrevious(text) : search.findNext(text);
        },
        dispose() {
            if (disposed) return 0;
            if (actions.some(action => action.bytes > 0)) detachReceipt |= queuedDiscarded;
            if (inFlightBytes > 0) detachReceipt |= deliveryUncertain;
            disposed = true;
            actions.length = 0;
            releaseSend?.();
            acknowledge?.(false);
            acknowledge = null;
            sizeObserver.disconnect();
            themeObserver.disconnect();
            if (resizeFrame) cancelAnimationFrame(resizeFrame);
            clearTimeout(noticeTimer);
            host.removeEventListener("paste", paste, true);
            terminal.dispose();
            viewport.remove();
            notice.remove();
            return detachReceipt;
        }
    };
}
