export function init() {
    const nav = document.querySelector(".profile-nav");
    if (!nav) {
        return { dispose() { } };
    }

    const links = [...nav.querySelectorAll("a[href*='#']")];
    if (!links.length) {
        return { dispose() { } };
    }

    // Build link -> target map from each nav link's hash.
    const entries = [];
    links.forEach((link) => {
        let hash = link.hash || "";
        try {
            hash = new URL(link.href, location.href).hash || hash;
        } catch {
            // Fall back to the raw hash above.
        }
        if (!hash || hash === "#") return;
        let id = hash.slice(1);
        try {
            id = decodeURIComponent(id);
        } catch {
            // Keep the raw id when it is not validly encoded.
        }
        const target = id ? document.getElementById(id) : null;
        if (target) entries.push({ link, hash, id, target });
    });

    if (!entries.length) {
        return { dispose() { } };
    }

    // Scrollspy sections are actual .profile-box targets. A target nested
    // inside a different section target (e.g. the #avatar-url input inside
    // #personal-info) is navigable by hash, but is not a scrollspy section.
    const sectionEntries = entries.filter((entry) => {
        if (!entry.target.classList?.contains("profile-box")) return false;
        return !entries.some((other) => other !== entry
            && other.target.classList?.contains("profile-box")
            && other.target !== entry.target
            && other.target.contains(entry.target));
    });

    let frame = 0;
    let disposed = false;

    function prefersReducedMotion() {
        return typeof window.matchMedia === "function"
            && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
    }

    function scrollMarginTop(entry) {
        if (!entry?.target) return 0;
        const value = parseFloat(window.getComputedStyle(entry.target).scrollMarginTop);
        return Number.isFinite(value) ? value : 0;
    }

    function entryForHash(hash) {
        if (!hash || hash === "#") return null;
        let id = hash.slice(1);
        try {
            id = decodeURIComponent(id);
        } catch {
            // Keep the raw id above.
        }
        return entries.find((entry) => entry.id === id || entry.hash === `#${id}`) || null;
    }

    function linkPathname(entry) {
        try {
            return new URL(entry.link.href, location.href).pathname;
        } catch {
            return location.pathname;
        }
    }

    function setActive(activeEntry) {
        entries.forEach((entry) => {
            const isActive = !!activeEntry && entry.link === activeEntry.link;
            entry.link.classList.toggle("active", isActive);
            if (isActive) entry.link.setAttribute("aria-current", "location");
            else entry.link.removeAttribute("aria-current");
        });
    }

    function hashEntryInView(entry) {
        if (!entry) return false;
        const rect = entry.target.getBoundingClientRect();
        return rect.top >= -rect.height && rect.top <= window.innerHeight * 0.55;
    }

    function scrollToEntry(entry, behavior) {
        if (!entry?.target) return;
        const resolved = behavior || (prefersReducedMotion() ? "instant" : "smooth");
        try {
            entry.target.scrollIntoView({ behavior: resolved, block: "start" });
        } catch {
            entry.target.scrollIntoView();
        }
    }

    function update() {
        frame = 0;
        if (disposed) return;
        if (!sectionEntries.length) {
            setActive(entryForHash(location.hash));
            return;
        }

        // Explicit hash authority: while the hashed target is in view, it
        // wins over the scrollspy result.
        const hashEntry = entryForHash(location.hash);
        if (hashEntry && hashEntryInView(hashEntry)) {
            setActive(hashEntry);
            return;
        }

        // At the bottom, activate the last actual section (never a nested
        // target such as the #avatar-url input).
        const maxScroll = document.documentElement.scrollHeight - window.innerHeight;
        if (maxScroll > 0 && window.scrollY >= maxScroll - 2) {
            setActive(sectionEntries[sectionEntries.length - 1]);
            return;
        }

        const tolerance = 8;
        let active = sectionEntries[0];
        sectionEntries.forEach((entry) => {
            const top = entry.target.getBoundingClientRect().top;
            if (top <= scrollMarginTop(entry) + tolerance) active = entry;
        });
        setActive(active);
    }

    function schedule() {
        if (disposed || frame) return;
        frame = requestAnimationFrame(update);
    }

    function reassertHash() {
        if (disposed) return;
        const entry = entryForHash(location.hash);
        if (!entry) {
            schedule();
            return;
        }
        if (linkPathname(entry) !== location.pathname) {
            schedule();
            return;
        }
        // Async content and web fonts can move the target after init;
        // re-scroll only when it has drifted from its scroll margin.
        const rect = entry.target.getBoundingClientRect();
        if (Math.abs(rect.top - scrollMarginTop(entry)) > 2) {
            scrollToEntry(entry, "instant");
        }
        setActive(entry);
    }

    function navigate(event) {
        const link = event.target.closest?.("a[href*='#']");
        if (!link) return;
        const entry = entries.find((candidate) => candidate.link === link);
        if (!entry) return;
        if (linkPathname(entry) !== location.pathname) return;
        event.preventDefault();
        try {
            history.pushState(null, "", link.href);
        } catch {
            // History is unavailable (e.g. sandboxed frame); still scroll.
        }
        setActive(entry);
        scrollToEntry(entry);
        schedule();
    }

    function onHashChange() {
        const entry = entryForHash(location.hash);
        if (!entry) {
            // No hash (e.g. back to /profile): clear the stale hash link,
            // then let the scrollspy update decide from the new position.
            setActive(null);
            schedule();
            return;
        }
        if (linkPathname(entry) !== location.pathname) {
            schedule();
            return;
        }
        setActive(entry);
        scrollToEntry(entry, "instant");
        schedule();
    }

    function onPopState() {
        onHashChange();
    }

    const intersectionObserver = typeof IntersectionObserver === "function"
        ? new IntersectionObserver(schedule)
        : null;
    const resizeObserver = typeof ResizeObserver === "function"
        ? new ResizeObserver(schedule)
        : null;
    sectionEntries.forEach((entry) => {
        intersectionObserver?.observe(entry.target);
        resizeObserver?.observe(entry.target);
    });

    document.addEventListener("click", navigate);
    window.addEventListener("scroll", schedule, { passive: true });
    window.addEventListener("resize", schedule);
    window.addEventListener("hashchange", onHashChange);
    window.addEventListener("popstate", onPopState);

    // SPA deep link: the browser anchor scroll ran before these targets
    // existed, so claim the hash explicitly, then re-assert it after
    // layout settles (animation frames and web fonts).
    const initialEntry = entryForHash(location.hash);
    if (initialEntry && linkPathname(initialEntry) === location.pathname) {
        setActive(initialEntry);
        scrollToEntry(initialEntry, "instant");
        requestAnimationFrame(() => requestAnimationFrame(reassertHash));
        if (document.fonts?.ready) {
            document.fonts.ready.then(reassertHash).catch(() => { });
        }
    } else {
        schedule();
    }

    return {
        dispose() {
            disposed = true;
            intersectionObserver?.disconnect();
            resizeObserver?.disconnect();
            document.removeEventListener("click", navigate);
            window.removeEventListener("scroll", schedule);
            window.removeEventListener("resize", schedule);
            window.removeEventListener("hashchange", onHashChange);
            window.removeEventListener("popstate", onPopState);
            if (frame) cancelAnimationFrame(frame);
            frame = 0;
        }
    };
}
