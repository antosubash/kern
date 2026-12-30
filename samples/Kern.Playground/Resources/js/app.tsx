import "../css/app.css";
import { createInertiaApp, type ResolvedComponent } from "@inertiajs/react";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";

const pages = import.meta.glob<{ default: ResolvedComponent }>("./pages/**/*.tsx", {
  eager: true,
});

// Kern.Inertia currently emits the initial page JSON on div[data-page] (asserted by InertiaProtocolTests).
// @inertiajs/react v3 reads script[data-page][type="application/json"], so bridge it before booting.
function ensureInitialPageScript(id: string): void {
  if (document.querySelector(`script[data-page="${id}"][type="application/json"]`)) {
    return;
  }
  const raw = document.getElementById(id)?.getAttribute("data-page");
  if (!raw) {
    return;
  }
  const script = document.createElement("script");
  script.type = "application/json";
  script.setAttribute("data-page", id);
  script.textContent = raw;
  document.body.prepend(script);
}

ensureInitialPageScript("app");

void createInertiaApp({
  resolve(name) {
    const module = pages[`./pages/${name}.tsx`];
    if (!module) {
      throw new Error(`Inertia page component not found: ${name}`);
    }
    return module.default;
  },
  setup({ el, App, props }) {
    createRoot(el).render(
      <StrictMode>
        <App {...props} />
      </StrictMode>,
    );
  },
});
