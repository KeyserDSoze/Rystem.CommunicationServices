import { defineConfig, devices } from "@playwright/test";
export default defineConfig({
  testDir: "./tests", reporter: [["list"], ["html", { open: "never" }]],
  use: { baseURL: "http://127.0.0.1:4173", trace: "off", screenshot: "off", video: "off" },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"] } }],
  webServer: { command: "python3 tests/serve-dist.py 4173",
    url: "http://127.0.0.1:4173", reuseExistingServer: false },
});
