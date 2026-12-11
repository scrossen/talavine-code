// SwarmCode interop helpers.
window.swarmcode = window.swarmcode || {};

(function (sc) {
    sc.previewPoint = function (image, clientX, clientY) {
        if (!image || !image.isConnected) return [];
        const bounds = image.getBoundingClientRect();
        if (bounds.width <= 0 || bounds.height <= 0) return [];
        return [(clientX - bounds.left) / bounds.width, (clientY - bounds.top) / bounds.height];
    };

    // The resolved theme is always on the root: the shared chat cards switch their fixed
    // accent colors on data-theme, so "system" follows the OS preference live.
    var systemDark = window.matchMedia ? window.matchMedia("(prefers-color-scheme: dark)") : null;
    var followSystem = false;
    function applySystemTheme() {
        if (!followSystem) return;
        document.documentElement.setAttribute("data-theme", systemDark && systemDark.matches ? "dark" : "light");
    }
    if (systemDark) {
        if (systemDark.addEventListener) systemDark.addEventListener("change", applySystemTheme);
        else if (systemDark.addListener) systemDark.addListener(applySystemTheme);
    }

    sc.setTheme = function (theme) {
        var root = document.documentElement;
        followSystem = !(theme === "light" || theme === "dark");
        if (followSystem) applySystemTheme();
        else root.setAttribute("data-theme", theme);
    };

    sc.zoom = function (value) {
        var v = Number(value);
        if (!isFinite(v) || v <= 0) v = 1;
        document.documentElement.style.setProperty("--sc-zoom", String(v));
    };

    var shortcutHandler = null;
    sc.registerShortcuts = function (dotnetRef) {
        sc.unregisterShortcuts();
        shortcutHandler = function (e) {
            if (e.target?.closest?.("[data-preview-input], [data-task-terminal-input]")) return;
            if (!(e.ctrlKey || e.metaKey) || e.altKey || e.shiftKey) return;
            var action = null;
            if (e.key === "n" || e.key === "N") action = "new-session";
            else if (e.key === ",") action = "settings";
            if (!action) return;
            e.preventDefault();
            dotnetRef.invokeMethodAsync("OnShortcut", action);
        };
        document.addEventListener("keydown", shortcutHandler);
    };
    sc.unregisterShortcuts = function () {
        if (shortcutHandler) document.removeEventListener("keydown", shortcutHandler);
        shortcutHandler = null;
    };

    // Self-improvement idle clock: any key, pointer or wheel input counts as the person using SwarmCode.
    // Reported at most once every 3 seconds so streaming output and typing do not flood .NET.
    var activityHandler = null;
    var activityEvents = ["keydown", "pointerdown", "wheel", "touchstart"];
    sc.registerActivity = function (dotnetRef) {
        sc.unregisterActivity();
        var last = 0;
        activityHandler = function () {
            var now = Date.now();
            if (now - last < 3000) return;
            last = now;
            try { dotnetRef.invokeMethodAsync("OnUserActivity"); } catch (e) { /* page is going away */ }
        };
        activityEvents.forEach(function (name) { document.addEventListener(name, activityHandler, { passive: true, capture: true }); });
    };
    sc.unregisterActivity = function () {
        if (activityHandler) activityEvents.forEach(function (name) { document.removeEventListener(name, activityHandler, { capture: true }); });
        activityHandler = null;
    };

    sc.copyText = async function (text) {
        var value = text == null ? "" : String(text);
        try {
            if (navigator.clipboard && typeof navigator.clipboard.writeText === "function") {
                await navigator.clipboard.writeText(value);
                return true;
            }
        } catch { /* fall through to textarea copy */ }
        try {
            var ta = document.createElement("textarea");
            ta.value = value;
            ta.setAttribute("readonly", "");
            ta.style.position = "fixed";
            ta.style.opacity = "0";
            document.body.appendChild(ta);
            ta.select();
            var ok = document.execCommand("copy");
            ta.remove();
            return !!ok;
        } catch {
            return false;
        }
    };

    sc.downloadTextFile = function (fileName, content, mimeType) {
        try {
            var blob = new Blob([content == null ? "" : String(content)], { type: mimeType || "application/json;charset=utf-8" });
            var url = URL.createObjectURL(blob);
            var link = document.createElement("a");
            link.href = url;
            link.download = fileName || "crystal.json";
            link.style.display = "none";
            document.body.appendChild(link);
            link.click();
            link.remove();
            setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
            return true;
        } catch {
            return false;
        }
    };
})(window.swarmcode);

(function (sc) {
    // Blazor's propagation boundary does not cancel a native <dialog>'s Escape
    // action. Consume only an open provider menu's Escape before that default;
    // let the delegated Blazor handler close the menu and restore its focus.
    document.addEventListener('keydown', event => {
        if (event.key !== 'Escape') return;
        const picker = event.target instanceof Element ? event.target.closest('.provider-picker') : null;
        if (picker?.querySelector('.provider-picker__toggle[aria-expanded="true"]')) event.preventDefault();
    }, true);

    sc.openDialog = element => { if (element && !element.open) element.showModal(); };
    sc.closeDialog = element => element?.close();
    sc.closeDetails = element => { if (element) element.open = false; };
    // Overflow menus are <details>: a click elsewhere or Escape folds them, like a native menu.
    document.addEventListener("click", event => {
        document.querySelectorAll("details.sess-menu[open]").forEach(menu => { if (!menu.contains(event.target)) menu.open = false; });
    });
    document.addEventListener("keydown", event => {
        if (event.key === "Escape") document.querySelectorAll("details.sess-menu[open]").forEach(menu => { menu.open = false; });
    });
    sc.pickFiles = id => document.getElementById(id)?.click();
    sc.attachFiles = function (element, inputId, reference) {
        sc.detachFiles(element);
        const surface = element.closest('.sess-main') || element;
        const input = document.getElementById(inputId);
        const active = () => !input.disabled && element.isConnected;
        const add = files => {
            if (!active() || !files.length) return;
            const transfer = new DataTransfer();
            for (const file of files) transfer.items.add(file);
            input.files = transfer.files;
            input.dispatchEvent(new Event('change', { bubbles: true }));
        };
        const isFiles = event => Array.from(event.dataTransfer?.types || []).includes('Files');
        const over = event => {
            if (!isFiles(event)) return;
            event.preventDefault();
            event.dataTransfer.dropEffect = active() ? 'copy' : 'none';
            element.classList.add('sess-attachment-intake--drag');
        };
        const leave = event => { if (!surface.contains(event.relatedTarget)) element.classList.remove('sess-attachment-intake--drag'); };
        const refocusComposer = () => {
            requestAnimationFrame(() => {
                const composer = element.querySelector('.chat-composer__input');
                if (composer && !composer.disabled && (!document.activeElement || document.activeElement === document.body || document.activeElement === input)) {
                    composer.focus();
                }
            });
        };
        const drop = event => {
            if (!isFiles(event)) return;
            event.preventDefault();
            element.classList.remove('sess-attachment-intake--drag');
            add(Array.from(event.dataTransfer.files));
            refocusComposer();
        };
        const paste = event => {
            if (!element.contains(event.target) || !event.target.matches('.chat-composer__input')) return;
            const files = Array.from(event.clipboardData?.files || []);
            if (files.length) { event.preventDefault(); add(files); refocusComposer(); }
            else if (!event.clipboardData?.getData('text/plain')) {
                reference.invokeMethodAsync('PasteLocalFilesAsync').catch(() => {}).finally(refocusComposer);
            }
        };
        const preventNavigation = event => { if (isFiles(event)) event.preventDefault(); };
        surface.addEventListener('dragover', over);
        surface.addEventListener('dragleave', leave);
        surface.addEventListener('drop', drop);
        surface.addEventListener('paste', paste);
        document.addEventListener('drop', preventNavigation);
        element._detachAttachments = () => {
            surface.removeEventListener('dragover', over);
            surface.removeEventListener('dragleave', leave);
            surface.removeEventListener('drop', drop);
            surface.removeEventListener('paste', paste);
            document.removeEventListener('drop', preventNavigation);
        };
    };
    // The element is gone when the page reloaded before the component was disposed.
    sc.detachFiles = element => { if (!element) return; element._detachAttachments?.(); delete element._detachAttachments; };
})(window.swarmcode);

// File references in the transcript: an inline code span such as `src/Foo.cs:12` inside a chat message opens in
// the person's editor (IdeBridgeHost.OpenFileReference). The host checks the path against the session's
// repository; this only spots candidates. Spans inside code blocks, and clicks that end a text selection, are ignored.
(function (sc) {
    const pattern = /^(?:[A-Za-z]:[\\/])?[^\s:*?"<>|]*[^\s:*?"<>|/\\.]\.[A-Za-z][A-Za-z0-9_+-]{0,11}(?:(?::|#)L?\d{1,7}(?:-L?\d{1,7})?(?::\d{1,5})?)?$/;
    const candidate = target => {
        const code = target instanceof Element ? target.closest('code') : null;
        if (!code || code.closest('pre') || !code.closest('.chat-msg')) return null;
        const text = (code.textContent || '').trim();
        return text.length <= 1024 && !text.includes('://') && pattern.test(text) ? { code, text } : null;
    };
    let handlers = null;
    sc.registerFileReferences = function (dotnetRef) {
        sc.unregisterFileReferences();
        const over = event => {
            const found = candidate(event.target);
            if (found && !found.code.classList.contains('sc-file-ref')) {
                found.code.classList.add('sc-file-ref');
                found.code.title = 'Open ' + found.text + ' in your editor';
            }
        };
        const click = event => {
            if (event.button !== 0) return;
            const found = candidate(event.target);
            if (!found) return;
            const selection = window.getSelection ? window.getSelection() : null;
            if (selection && !selection.isCollapsed) return;
            event.preventDefault();
            dotnetRef.invokeMethodAsync('OpenFileReference', found.text);
        };
        document.addEventListener('mouseover', over);
        document.addEventListener('click', click);
        handlers = { over, click };
    };
    sc.unregisterFileReferences = function () {
        if (!handlers) return;
        document.removeEventListener('mouseover', handlers.over);
        document.removeEventListener('click', handlers.click);
        handlers = null;
    };
})(window.swarmcode);

// PDF preview handoff. The bytes go to pdf-preview.html by postMessage, not in its URL: Chromium (WebView2)
// rejects URLs over 2 MB, so a URL fragment silently showed an empty frame for any PDF above ~1.5 MB.
// The frame takes the first copy it receives and announces when it is listening, so a copy posted before
// its script loaded is resent on that announcement. Same-window frames only: each side checks event.source.
(function (sc) {
    sc.showPdfPreview = function (frame, base64) {
        if (!frame) return;
        const post = () => frame.contentWindow && frame.contentWindow.postMessage({ type: 'swarmcode-pdf', data: base64 }, '*');
        const onReady = event => {
            if (event.source !== frame.contentWindow || !event.data || event.data.type !== 'swarmcode-pdf-ready') return;
            window.removeEventListener('message', onReady);
            post();
        };
        window.addEventListener('message', onReady);
        setTimeout(() => window.removeEventListener('message', onReady), 30000);
        post();
    };
})(window.swarmcode);

// Resizable pane splitters (sidebar on the left; artifacts, changes, and workspace rail on the right).
// Widths persist in localStorage under swarmcode.pane.<name> and apply via CSS custom properties on :root.
// Double-click or press Home on a splitter to restore the default width; ArrowLeft/ArrowRight resize by keyboard.
(function (sc) {
    const splitters = {
        sidebar: { cssVar: '--sc-sidebar-width', storageKey: 'swarmcode.pane.sidebar', side: 'left', min: 180, max: 520 },
        artifacts: { cssVar: '--sc-artifacts-width', storageKey: 'swarmcode.pane.artifacts', side: 'right', min: 280, max: 1400 },
        changes: { cssVar: '--sc-changes-width', storageKey: 'swarmcode.pane.changes', side: 'right', min: 260, max: 1200 },
        rail: { cssVar: '--sc-rail-width', storageKey: 'swarmcode.pane.rail', side: 'right', min: 170, max: 380 }
    };

    const root = () => document.documentElement;
    const readStored = key => {
        try {
            const raw = window.localStorage?.getItem(key);
            if (!raw) return null;
            const parsed = Number(raw);
            return Number.isFinite(parsed) && parsed > 0 ? parsed : null;
        } catch { return null; }
    };
    const writeStored = (key, value) => {
        try {
            if (value === null) window.localStorage?.removeItem(key);
            else window.localStorage?.setItem(key, String(Math.round(value)));
        } catch { /* storage may be unavailable */ }
    };
    const clamp = (value, min, max) => Math.max(min, Math.min(max, value));
    const targetFor = (cfg, handle) => (cfg.side === 'left' ? handle?.previousElementSibling : handle?.nextElementSibling);

    const maxFor = (key, cfg, handle) => {
        if (key === 'sidebar') {
            const viewport = window.innerWidth || 0;
            if (viewport > 0) return Math.min(cfg.max, Math.max(cfg.min + 80, Math.floor(viewport * 0.45)));
            return cfg.max;
        }
        const container = handle?.closest?.('.sess-page') || handle?.parentElement;
        const containerWidth = container?.getBoundingClientRect?.().width || 0;
        if (containerWidth > 0) {
            const target = targetFor(cfg, handle);
            const children = container.children ? Array.from(container.children) : [];
            const otherWidth = children.reduce((sum, el) => {
                if (el === target) return sum;
                const cls = el.classList;
                if (cls?.contains('sess-artifacts') || cls?.contains('sess-changes') || cls?.contains('sess-rail')) {
                    return sum + (el.getBoundingClientRect?.().width || 0);
                }
                return sum;
            }, 0);
            const reserve = key === 'rail' ? 320 : 280;
            return Math.min(cfg.max, Math.max(cfg.min, Math.floor(containerWidth - otherWidth - reserve)));
        }
        return cfg.max;
    };

    const applyWidth = (key, cfg, width, handle, persist) => {
        const max = maxFor(key, cfg, handle);
        const clamped = Math.round(clamp(width, cfg.min, max));
        root().style.setProperty(cfg.cssVar, clamped + 'px');
        if (handle) {
            handle.setAttribute('aria-valuemin', String(cfg.min));
            handle.setAttribute('aria-valuemax', String(max));
            handle.setAttribute('aria-valuenow', String(clamped));
        }
        if (persist) writeStored(cfg.storageKey, clamped);
        return clamped;
    };

    const resetWidth = (cfg, handle) => {
        root().style.removeProperty(cfg.cssVar);
        writeStored(cfg.storageKey, null);
        handle?.removeAttribute('aria-valuenow');
    };

    const restoreAll = () => {
        for (const cfg of Object.values(splitters)) {
            const saved = readStored(cfg.storageKey);
            if (saved !== null) {
                const clamped = Math.round(clamp(saved, cfg.min, cfg.max));
                root().style.setProperty(cfg.cssVar, clamped + 'px');
            }
        }
    };
    restoreAll();

    let active = null;
    const stopDrag = commit => {
        if (!active) return;
        const { handle, cfg, pointerId, lastWidth, moved } = active;
        active = null;
        handle.classList?.remove('sc-splitter--dragging');
        document.body?.classList?.remove('sc-resizing');
        try { if (handle.hasPointerCapture?.(pointerId)) handle.releasePointerCapture(pointerId); } catch { /* ignore */ }
        if (commit && moved && lastWidth !== null) writeStored(cfg.storageKey, lastWidth);
    };

    document.addEventListener('pointerdown', event => {
        if (event.button !== 0) return;
        const handle = event.target?.closest?.('[data-sc-splitter]');
        if (!handle) return;
        const key = handle.getAttribute('data-sc-splitter');
        const cfg = key ? splitters[key] : null;
        if (!cfg) return;
        const target = targetFor(cfg, handle);
        const startWidth = target?.getBoundingClientRect?.().width || 0;
        if (startWidth <= 0) return;

        event.preventDefault();
        stopDrag(false);
        handle.classList?.add('sc-splitter--dragging');
        document.body?.classList?.add('sc-resizing');
        try { handle.setPointerCapture?.(event.pointerId); } catch { /* ignore */ }
        active = { key, cfg, handle, pointerId: event.pointerId, startX: event.clientX, startWidth, lastWidth: null, moved: false };
    });

    document.addEventListener('pointermove', event => {
        if (!active || event.pointerId !== active.pointerId) return;
        const delta = event.clientX - active.startX;
        if (!active.moved && Math.abs(delta) < 1) return;
        active.moved = true;
        const desired = active.cfg.side === 'left' ? active.startWidth + delta : active.startWidth - delta;
        active.lastWidth = applyWidth(active.key, active.cfg, desired, active.handle, false);
    });

    document.addEventListener('pointerup', event => {
        if (active && event.pointerId === active.pointerId) stopDrag(true);
    });
    document.addEventListener('pointercancel', event => {
        if (active && event.pointerId === active.pointerId) stopDrag(false);
    });
    window.addEventListener('blur', () => stopDrag(true));

    document.addEventListener('dblclick', event => {
        const handle = event.target?.closest?.('[data-sc-splitter]');
        if (!handle) return;
        const key = handle.getAttribute('data-sc-splitter');
        const cfg = key ? splitters[key] : null;
        if (!cfg) return;
        event.preventDefault();
        resetWidth(cfg, handle);
    });

    document.addEventListener('keydown', event => {
        const handle = event.target?.closest?.('[data-sc-splitter]');
        if (!handle) return;
        const key = handle.getAttribute('data-sc-splitter');
        const cfg = key ? splitters[key] : null;
        if (!cfg) return;

        if (event.key === 'Home') {
            event.preventDefault();
            resetWidth(cfg, handle);
            return;
        }
        if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
        const target = targetFor(cfg, handle);
        const current = target?.getBoundingClientRect?.().width || 0;
        if (current <= 0) return;

        event.preventDefault();
        const step = event.shiftKey ? 48 : 16;
        const direction = event.key === 'ArrowRight' ? 1 : -1;
        const delta = cfg.side === 'left' ? direction * step : -direction * step;
        applyWidth(key, cfg, current + delta, handle, true);
    });

    sc.resetSplitters = () => {
        for (const cfg of Object.values(splitters)) resetWidth(cfg, null);
    };
    sc.restoreSplitters = restoreAll;
})(window.swarmcode);
