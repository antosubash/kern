import tailwindcss from "@tailwindcss/vite";
import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";

export default defineConfig({
  base: "/build/",
  plugins: [react(), tailwindcss()],
  build: {
    outDir: "wwwroot/build",
    manifest: true,
    emptyOutDir: true,
    rollupOptions: {
      input: "Resources/js/app.tsx",
    },
  },
});
