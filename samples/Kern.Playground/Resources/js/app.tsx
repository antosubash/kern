import "../css/app.css";
import { createInertiaApp, type ResolvedComponent } from "@inertiajs/react";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";

const pages = import.meta.glob<{ default: ResolvedComponent }>("./pages/**/*.tsx", {
  eager: true,
});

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
