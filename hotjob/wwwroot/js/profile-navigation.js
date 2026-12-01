export function init() {
    const nav = document.querySelector(".profile-nav");
    const links = [...nav.querySelectorAll("a[href*='#']")];
    const sections = links.map(link => document.getElementById(link.hash.slice(1)));
    let frame = 0;

    function update() {
        frame = 0;
        const offset = 100;
        let index = 0;
        sections.forEach((section, i) => {
            if (section.getBoundingClientRect().top <= offset + 1) index = i;
        });
        const maxScroll = document.documentElement.scrollHeight - window.innerHeight;
        if (maxScroll > 0 && window.scrollY >= maxScroll - 2) index = sections.length - 1;
        links.forEach((link, i) => {
            link.classList.toggle("active", i === index);
            if (i === index) link.setAttribute("aria-current", "location");
            else link.removeAttribute("aria-current");
        });
    }

    function schedule() {
        if (!frame) frame = requestAnimationFrame(update);
    }

    function navigate(event) {
        const link = event.target.closest("a[href*='#']");
        if (!link || link.pathname !== location.pathname) return;
        const section = document.getElementById(link.hash.slice(1));
        if (!sections.includes(section)) return;
        event.preventDefault();
        history.pushState(null, "", link.href);
        section.scrollIntoView({ behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "instant" : "smooth", block: "start" });
        schedule();
    }

    const intersectionObserver = new IntersectionObserver(schedule);
    const resizeObserver = new ResizeObserver(schedule);
    sections.forEach(section => {
        intersectionObserver.observe(section);
        resizeObserver.observe(section);
    });
    document.addEventListener("click", navigate);
    window.addEventListener("scroll", schedule, { passive: true });
    window.addEventListener("resize", schedule);
    window.addEventListener("hashchange", schedule);
    const initial = document.getElementById(location.hash.slice(1));
    if (initial && sections.includes(initial)) initial.scrollIntoView({ behavior: "instant", block: "start" });
    schedule();

    return {
        dispose() {
            intersectionObserver.disconnect();
            resizeObserver.disconnect();
            document.removeEventListener("click", navigate);
            window.removeEventListener("scroll", schedule);
            window.removeEventListener("resize", schedule);
            window.removeEventListener("hashchange", schedule);
            if (frame) cancelAnimationFrame(frame);
        }
    };
}
