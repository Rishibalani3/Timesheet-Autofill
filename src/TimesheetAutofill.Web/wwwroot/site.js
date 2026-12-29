// Keeps each change as it is made, without reloading the page, and lets tasks be dragged onto a
// day. The app works without this file: every button is an ordinary form button.
(() => {
    document.documentElement.classList.add("live");
    const typed = "#draft td input, #draft td textarea, #draft td select";
    const app = () => document.getElementById("app");
    const all = (selector, root = document) => [...root.querySelectorAll(selector)];
    let queue = Promise.resolve();

    // ---------------- keeping changes ----------------

    async function send(form, action) {
        const body = new FormData(form);
        body.set("action", action);
        // Not form.action: the buttons are named "action", and would answer to it.
        const response = await fetch(form.getAttribute("action"), { method: "POST", body });
        if (!response.ok || new URL(response.url).pathname !== location.pathname) throw new Error("not kept");
        show(new DOMParser().parseFromString(await response.text(), "text/html").getElementById("app"), body, action);
    }

    function show(page, sent, action) {
        const active = document.activeElement;
        const place = active?.name ? { name: active.name, value: active.tagName === "BUTTON" ? active.value : null } : null;
        const open = new Set(all("details[open]").map(d => d.id));
        if (action.startsWith("add:")) open.delete("add-" + action.split(":")[2]);
        const search = document.getElementById("find")?.value;
        const scroll = document.querySelector("aside")?.scrollTop;

        // What was typed while the answer was on its way must not be lost.
        const unsent = all(typed).filter(i => i.value !== sent.get(i.name));

        app().replaceWith(page);

        const boxes = all(typed);
        for (const old of unsent) { const now = boxes.find(i => i.name === old.name); if (now) now.value = old.value; }
        for (const d of all("details")) d.open = open.has(d.id);
        if (search) { document.getElementById("find").value = search; find(); }
        if (scroll) document.querySelector("aside").scrollTop = scroll;

        openReview();
        if (!document.querySelector("dialog[open]")) {
            const back = place && all("[name]").find(e => e.name === place.name && (place.value === null || e.value === place.value));
            const task = action.startsWith("add:") && document.querySelector(`#add-${action.split(":")[2]} summary`);
            // The hours of a regular task are nearly always typed, so the box is ready for that.
            const hours = action.startsWith("add:") && action.split(":")[2] < 0 && document.querySelector(`[name="hours:${action.slice(4)}"]`);
            const reviewed = action === "close" && document.querySelector('[value="review"]');
            (hours || reviewed || back || task || null)?.focus({ preventScroll: true });
            if (hours) hours.select();
        }
        document.querySelector(".error")?.scrollIntoView({ block: "center" });
    }

    const keep = action => {
        queue = queue.then(async () => {
            const form = document.getElementById("draft");
            if (!form) return;
            const saving = action.startsWith("save:");
            if (saving) all("dialog button").forEach(b => { b.disabled = true; if (b.value === action) b.textContent = "Saving…"; });
            try { await send(form, action); }
            catch { location.reload(); }
        });
    };

    function openReview() {
        const review = document.getElementById("review");
        if (!review) return;
        review.close();
        review.showModal();
    }

    // ---------------- dragging ----------------
    // Pointer events and not the browser's own dragging, which does not work by touch.

    let held = null;

    const dayAt = e => document.elementFromPoint(e.clientX, e.clientY)?.closest("[data-day]")?.dataset.day;
    const mark = day => all("[data-day]").forEach(c => c.classList.toggle("over", c.dataset.day === day));

    function letGo() {
        document.getElementById("ghost")?.remove();
        mark(null);
        held = null;
    }

    document.addEventListener("pointerdown", e => {
        const card = e.target.closest(".card");
        if (!card || e.button || held || e.target.closest("summary, button")) return;
        // By touch only the grip drags, so that the list can still be scrolled.
        if (e.pointerType === "touch" && !e.target.closest(".grip")) return;
        held = { card, x: e.clientX, y: e.clientY, pointer: e.pointerId };
    });

    document.addEventListener("pointermove", e => {
        if (e.pointerId !== held?.pointer) return;
        let ghost = document.getElementById("ghost");
        if (!ghost) {
            if (Math.hypot(e.clientX - held.x, e.clientY - held.y) < 6) return;
            ghost = document.body.appendChild(document.createElement("div"));
            ghost.id = "ghost";
            ghost.textContent = held.card.querySelector(".task").textContent.replace(/\s+/g, " ").trim();
        }
        ghost.style.left = e.clientX + 12 + "px";
        ghost.style.top = e.clientY + 8 + "px";
        mark(dayAt(e));
    });

    document.addEventListener("pointerup", e => {
        if (e.pointerId !== held?.pointer) return;
        const day = document.getElementById("ghost") && dayAt(e);
        const task = held.card.dataset.task;
        letGo();
        if (day) keep(`add:${day}:${task}`);
    });

    document.addEventListener("pointercancel", e => { if (e.pointerId === held?.pointer) letGo(); });
    document.addEventListener("keydown", e => { if (e.key === "Escape" && held) letGo(); });
    document.addEventListener("keydown", e => { if (e.key === "Enter" && e.target.name === "new-name") { e.preventDefault(); keep("keep"); } });
    document.addEventListener("dragstart", e => { if (e.target.closest?.(".card")) e.preventDefault(); });

    // ---------------- everything else ----------------

    function find() {
        const wanted = document.getElementById("find").value.trim().toLowerCase();
        const cards = all(".card");
        for (const card of cards)
            card.hidden = !all(":scope > .task, :scope > .task + small", card).some(e => e.textContent.replace(/\s+/g, " ").toLowerCase().includes(wanted));
        document.getElementById("none").hidden = cards.length === 0 || cards.some(c => !c.hidden);
    }

    document.addEventListener("input", e => { if (e.target.id === "find") find(); });
    document.addEventListener("change", e => { if (e.target.matches(typed)) keep("update"); });
    document.addEventListener("cancel", e => { if (e.target.id === "review") { e.preventDefault(); keep("close"); } }, true);

    document.addEventListener("click", async e => {
        if (e.target.id !== "copy") return;
        try {
            await navigator.clipboard.writeText(document.getElementById("copy-text").value);
            e.target.textContent = "Copied";
        } catch { e.target.textContent = "Could not copy"; }
    });

    document.addEventListener("submit", e => {
        if (e.target.id === "draft") {
            e.preventDefault();
            keep(e.submitter?.value ?? "update");
        } else if (e.target.matches("[data-slow]")) {
            if (e.submitter?.dataset.ready) return;
            // Disabled a moment later, so that the button's own value is still sent.
            setTimeout(() => {
                document.documentElement.classList.add("busy");
                all("button").forEach(b => { b.disabled = true; });
            });
        }
    });

    // A page brought back by the Back button would otherwise keep its disabled buttons.
    addEventListener("pageshow", e => { if (e.persisted) location.reload(); });
    openReview();
})();
