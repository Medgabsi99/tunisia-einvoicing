import { defineConfig } from '@playwright/test';

const baseURL = process.env['E2E_BASE_URL'] || 'http://127.0.0.1:4200';
const channel = process.env['PLAYWRIGHT_CHANNEL'] || undefined;

export default defineConfig({
  testDir: './tests',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 90_000,
  expect: {
    timeout: 15_000,
  },
  reporter: [['list']],
  use: {
    baseURL,
    acceptDownloads: true,
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
    ...(channel ? { channel } : {}),
  },
});
