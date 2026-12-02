import { defineConfig } from "vite";

const proxy = {
  "/api": {
    target: process.env.API_PROXY_TARGET || "http://127.0.0.1:5262",
    changeOrigin: true,
    proxyTimeout: 120000,
  },
};

export default defineConfig({
  server: {
    host: "localhost",
    port: 5173,
    strictPort: true,
    proxy,
  },
  preview: {
    host: "localhost",
    port: 5173,
    strictPort: true,
    proxy,
  },
});
