import { defineConfig } from '@playwright/test';

const baseURL = process.env['SCREENSHOT_BASE_URL'] || process.env['E2E_BASE_URL'] || 'http://127.0.0.1:4200';
const channel = process.env['PLAYWRIGHT_CHANNEL'] || undefined;

export default defineConfig({
  testDir: '.',
  testMatch: ['capture.ts'],
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 120_000,
  expect: {
    timeout: 20_000,
  },
  reporter: [['list']],
  outputDir: '../test-results/screenshots',
  use: {
    baseURL,
    viewport: { width: 1440, height: 900 },
    deviceScaleFactor: 1,
    trace: 'off',
    screenshot: 'off',
    ...(channel ? { channel } : {}),
  },
});
