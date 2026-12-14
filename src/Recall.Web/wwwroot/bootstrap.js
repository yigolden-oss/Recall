// Runs before the framework or any UI. The URL is never used as an API credential.
(() => {
    const url = new URL(location.href);
    let launch = url.searchParams.get("token");
    if (url.search) history.replaceState(history.state, "", url.pathname + url.hash);

    const read = key => {
        try { return localStorage.getItem(key); }
        catch { return null; }
    };
    const save = (key, value) => {
        try {
            if (value === null) localStorage.removeItem(key);
            else localStorage.setItem(key, value);
            return true;
        } catch { return false; }
    };

    const dark = matchMedia("(prefers-color-scheme: dark)");
    let preference = "System";
    const theme = () => {
        document.documentElement.dataset.theme = preference === "System" ? (dark.matches ? "Dark" : "Light") : preference;
    };
    dark.addEventListener("change", theme);
    theme();

    let workspace, channel, listener, trigger;
    const closeMenus = (except, focus) => {
        for (const menu of document.querySelectorAll("details.popup[open]")) {
            if (menu === except) continue;
            menu.open = false;
            if (focus) menu.querySelector("summary").focus();
        }
    };
    document.addEventListener("click", event => {
        const target = event.target;
        if (target instanceof Element) {
            const dismiss = target.closest("[data-dismiss]");
            closeMenus(target.closest("a") || dismiss ? null : target.closest("details.popup"), !!dismiss);
        }
    }, true);
    document.addEventListener("keydown", event => {
        if (event.key === "Escape") closeMenus(null, true);
    });
    document.addEventListener("focusin", event => closeMenus(event.target.closest("details.popup"), false));
    document.addEventListener("toggle", event => {
        if (event.target.matches("details.popup[open]")) event.target.querySelector("input")?.focus();
    }, true);

    const positions = new Map();
    document.addEventListener("scroll", event => {
        const key = event.target.dataset?.scroll;
        if (key) positions.set(key, event.target.scrollTop);
    }, true);
    const forget = () => listener?.invokeMethodAsync("Forget");
    window.recall = {
        takeLaunch: () => { const token = launch; launch = null; return token; },
        bind(id, dotnet) {
            workspace = "recall." + id + ".";
            listener = dotnet;
            if (typeof BroadcastChannel !== "undefined") {
                channel?.close();
                channel = new BroadcastChannel(workspace + "access");
                channel.onmessage = forget;
            }
            window.onstorage = event => {
                if (event.key === workspace + "token" && !event.newValue) forget();
            };
        },
        read: key => read(workspace + key),
        save: (key, value) => save(workspace + key, value),
        forget() { save(workspace + "token", null); channel?.postMessage("forget"); },
        theme(mode) { preference = mode; theme(); },
        copy: async text => {
            try { await navigator.clipboard.writeText(text); return true; }
            catch { return false; }
        },
        rememberFocus() {
            const current = document.activeElement;
            trigger = current.closest("details.popup")?.querySelector("summary") ?? current;
            closeMenus(null, false);
        },
        focus(selector) {
            requestAnimationFrame(() => {
                const el = selector ? document.querySelector(selector) : trigger;
                (el?.isConnected ? el : document.querySelector("h1"))?.focus({ preventScroll: true });
            });
        },
        focusPage(leavingDocument) {
            requestAnimationFrame(() => {
                const back = document.querySelector(".reader-open .back-link");
                if (back?.getClientRects().length) return back.focus({ preventScroll: true });
                const selection = document.querySelector(".record[aria-current]");
                if (selection && (leavingDocument || document.activeElement === selection)) {
                    return selection.focus({ preventScroll: true });
                }
                document.querySelector("main h1")?.focus({ preventScroll: true });
            });
        },
        resetScroll(key) {
            if (!key) return positions.clear();
            positions.delete(key);
            const el = document.querySelector('[data-scroll="' + key + '"]');
            if (el) el.scrollTop = 0;
        },
        revealSelection() {
            document.querySelector(".record[aria-current]")?.scrollIntoView({ block: "nearest" });
        },
        restore(key) {
            const el = document.querySelector('[data-scroll="' + key + '"]');
            if (el) el.scrollTop = positions.get(key) ?? 0;
        }
    };
})();
