// Browser-side auth helper: fetch calls originate from the browser so the
// HttpOnly refresh cookie (Set-Cookie on login) is stored and sent back.
// Server-side HttpClient can never deliver Set-Cookie to the browser.
window.hotjobAuth = {
  async request(path, options) {
    const response = await fetch(path, {
      credentials: "same-origin",
      ...options,
      headers: { "Content-Type": "application/json", ...(options?.headers ?? {}) },
    });
    let errors = [];
    let data = null;
    const text = await response.text();
    if (text) {
      try {
        const parsed = JSON.parse(text);
        if (Array.isArray(parsed)) errors = parsed;
        else data = parsed;
      } catch {
        errors = [text];
      }
    }
    return { ok: response.ok, status: response.status, data, errors };
  },
  login(email, password) {
    return this.request("/api/auth/login", {
      method: "POST",
      body: JSON.stringify({ email, password }),
    });
  },
  // Probe the always-200 optional-session endpoint instead of /api/auth/me:
  // a genuinely anonymous visitor must not produce an expected-401 console
  // error on every page (defect D6). The response is normalized to the same
  // { ok, status, data, errors } shape /me produced — including a synthesized
  // 401 for anonymous — so every existing caller keeps working unchanged.
  // /api/auth/me itself is untouched and keeps its 401 contract.
  // JS-readable storage holds no token here; the HttpOnly refresh cookie is
  // still the only session credential and is validated server-side per probe.
  async me() {
    const result = await this.request("/api/auth/session", { method: "GET" });
    if (!result.ok) {
      return result;
    }
    if (result.data?.authenticated && result.data.session) {
      return { ok: true, status: 200, data: result.data.session, errors: [] };
    }
    return { ok: false, status: 401, data: null, errors: [] };
  },
  logout() {
    return this.request("/api/auth/logout", { method: "POST" });
  },
  // Reset/verification credentials arrive in the URL fragment (never sent to
  // the server). Read them once, then scrub them from the address bar.
  readFragmentParams() {
    const raw = location.hash.startsWith("#") ? location.hash.slice(1) : location.hash;
    if (raw) {
      history.replaceState(null, "", location.pathname + location.search);
    }
    return Object.fromEntries(new URLSearchParams(raw));
  },
};
