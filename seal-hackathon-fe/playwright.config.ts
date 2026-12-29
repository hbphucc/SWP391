import { defineConfig, devices } from "@playwright/test";

export default defineConfig({
  testDir: "./e2e",
  globalSetup: "./e2e/setup.ts",
  // One competition from start to end, including up to a minute for registration to close.
  timeout: 5 * 60_000,
  expect: { timeout: 10_000 },
  forbidOnly: !!process.env.CI,
  reporter: [["list"], ["html", { open: "never" }]],
  use: {
    ...devices["Desktop Chrome"],
    baseURL: "http://localhost:3150",
    actionTimeout: 10_000,
    navigationTimeout: 15_000,
    trace: "retain-on-failure",
  },
  webServer: {
    command: "npm run build && npm start -- --port 3150",
    url: "http://localhost:3150",
    timeout: 3 * 60_000,
    reuseExistingServer: false,
    env: { NEXT_PUBLIC_API_BASE_URL: "http://localhost:5150/api", NEXT_PUBLIC_GOOGLE_CLIENT_ID: "" },
  },
});
