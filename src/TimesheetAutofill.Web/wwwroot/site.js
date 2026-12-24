// Keeps each change as it is made, without reloading the page. The app works without this file:
// every button is an ordinary form button.
(() => {
    document.documentElement.classList.add("live");
    let queue = Promise.resolve();

    const inputNamed = name => [...document.querySelectorAll("#draft input[type=number]")].find(i => i.name === name);

    async function send(form, action) {
        const body = new FormData(form);
        body.set("action", action);
        // Not form.action: the buttons are named "action", and would answer to it.
        const response = await fetch(form.getAttribute("action"), { method: "POST", body });
        if (!response.ok || new URL(response.url).pathname !== location.pathname) throw new Error("not kept");
        show(new DOMParser().parseFromString(await response.text(), "text/html"), body);
    }

    function show(page, sent) {
        const main = document.getElementById("main");
        const active = document.activeElement;
        const typing = active?.type === "number" ? { name: active.name, value: active.value } : null;
        const open = new Set([...main.querySelectorAll("details[open]")].map(d => d.id));

        // What was typed while the answer was on its way must not be lost.
        const unsent = [...main.querySelectorAll("#draft input[type=number]")].filter(i => i.value !== sent.get(i.name));

        main.replaceWith(page.getElementById("main"));

        for (const old of unsent) { const now = inputNamed(old.name); if (now) now.value = old.value; }
        for (const d of document.querySelectorAll("main details")) d.open = open.has(d.id);
        if (typing) inputNamed(typing.name)?.focus({ preventScroll: true });
        document.querySelector("main .error")?.scrollIntoView({ block: "center" });
    }

    const keep = action => {
        queue = queue.then(async () => {
            const form = document.getElementById("draft");
            if (!form) return;
            try { await send(form, action); }
            catch { location.reload(); }
        });
    };

    document.addEventListener("change", e => {
        if (e.target.matches("#draft input[type=number]") && e.target.reportValidity()) keep("update");
    });

    document.addEventListener("submit", e => {
        if (e.target.id === "draft") {
            e.preventDefault();
            keep(e.submitter?.value ?? "update");
        } else if (e.target.matches("[data-slow]")) {
            // Disabled a moment later, so that the button's own value is still sent.
            const button = e.target.querySelector("button");
            setTimeout(() => { button.disabled = true; button.textContent = "Reading, this can take a minute"; });
        }
    });

    // A page brought back by the Back button would otherwise keep its disabled button.
    addEventListener("pageshow", e => { if (e.persisted) location.reload(); });
})();
