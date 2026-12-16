import crypto from 'node:crypto';
import fs from 'node:fs';
import { expect, Page, test } from '@playwright/test';

const SEED_PASSWORD = process.env['E2E_SEED_PASSWORD'] || process.env['DEV_SEED_PASSWORD'] || '';

function requireSeedPassword(): string {
  if (!SEED_PASSWORD) {
    throw new Error(
      'E2E_SEED_PASSWORD (or DEV_SEED_PASSWORD matching docker/.env DEV_SEED_PASSWORD) must be set before running Playwright tests.',
    );
  }
  return SEED_PASSWORD;
}

async function loginThroughUi(page: Page, email: string, password: string): Promise<void> {
  await expect(page.getByText('MOCK TTN environment – not the real El Fatoora / TTN')).toBeVisible();
  await page.locator('#login-email').fill(email);
  await page.locator('#login-password').fill(password);
  await page.locator('button[type="submit"]').click();
}

test.describe('Tunisia E-Invoicing End-to-End (Compose / Proxy Stack)', () => {
  test.beforeAll(async ({ request }) => {
    const password = requireSeedPassword();
    const loginRes = await request.post('/api/v1/auth/login', {
      data: {
        email: 'admin@tunisia-einvoicing.local',
        password,
      },
    });
    expect(loginRes.ok()).toBeTruthy();
    const loginBody = (await loginRes.json()) as { accessToken?: string };
    expect(loginBody.accessToken).toBeTruthy();

    const today = new Date().toISOString().slice(0, 10);
    const createRes = await request.post('/api/v1/invoices', {
      headers: {
        Authorization: `Bearer ${loginBody.accessToken!}`,
        'Idempotency-Key': `e2e-seed-${crypto.randomUUID()}`,
      },
      data: {
        issueDate: today,
        customer: {
          name: 'Playwright Seeded Client SARL',
          address: '10 Avenue de la Liberté, Tunis',
          matriculeFiscal: '7654321/B/B/M/000',
        },
        lines: [
          {
            description: 'Seeded E2E Service Line',
            quantity: 1,
            unitPriceExclTax: 150,
            vatRate: 0.19,
          },
        ],
      },
    });
    expect(createRes.status()).toBe(201);
  });

  test('Admin: login, create draft, issue, sign, submit, wait for Registered, download PDF & receipt, view audit & verify chain', async ({
    page,
  }) => {
    const password = requireSeedPassword();
    await page.goto('/login');
    await loginThroughUi(page, 'admin@tunisia-einvoicing.local', password);

    await expect(page).toHaveURL(/\/invoices$/);
    await page.getByTestId('create-draft-link').click();
    await expect(page).toHaveURL(/\/invoices\/new$/);

    await page.locator('#customerName').fill('Client Playwright E2E');
    await page.locator('#customerAddress').fill('15 Avenue Habib Bourguiba, Tunis');
    await page.locator('#customerMf').fill('7654321/B/B/M/000');
    await page.locator('#desc-0').fill('Prestation conseil E2E');
    await page.locator('#qty-0').fill('2');
    await page.locator('#price-0').fill('250');

    await page.getByTestId('save-draft-btn').click();
    await expect(page).toHaveURL(/\/invoices\/[0-9a-f-]{36}$/i);

    // Issue
    await page.getByTestId('issue-btn').click();
    await page.getByTestId('confirm-proceed-btn').click();
    await expect(page.getByText(/FAC-\d{4}-\d{6}/)).toBeVisible();

    // Sign
    await page.getByTestId('sign-btn').click();
    await page.getByTestId('confirm-proceed-btn').click();
    await expect(page.getByTestId('submit-btn')).toBeVisible();

    // Submit and wait for worker registration poll
    await page.getByTestId('submit-btn').click();
    await page.getByTestId('confirm-proceed-btn').click();
    await expect(page.getByTestId('registration-ref')).toHaveText(/MOCK-[0-9A-F]{16}/, {
      timeout: 45_000,
    });

    // Download PDF and inspect %PDF- header
    const [pdfDownload] = await Promise.all([
      page.waitForEvent('download'),
      page.getByTestId('download-pdf-btn').click(),
    ]);
    expect(pdfDownload.suggestedFilename()).toMatch(/^FAC-\d{4}-\d{6}\.pdf$/);
    const downloadedPath = await pdfDownload.path();
    expect(downloadedPath).toBeTruthy();
    const pdfBytes = fs.readFileSync(downloadedPath!);
    expect(pdfBytes.subarray(0, 5).toString('ascii')).toBe('%PDF-');

    // Download receipt and verify MOCK headers banner
    const [receiptDownload] = await Promise.all([
      page.waitForEvent('download'),
      page.getByTestId('download-receipt-btn').click(),
    ]);
    expect(receiptDownload.suggestedFilename()).toMatch(/\.json$/);
    await expect(page.getByTestId('download-notice')).toContainText('mock-v0');
    await expect(page.getByTestId('download-notice')).toContainText('MOCK receipt, not a TTN countersignature');

    // Navigate to Audit log & verify hash chain
    await page.getByTestId('nav-audit-link').click();
    await expect(page).toHaveURL(/\/audit$/);
    await expect(page.getByText('InvoiceRegistered').first()).toBeVisible();

    await page.getByTestId('verify-chain-btn').click();
    await expect(page.getByTestId('verify-result-card')).toBeVisible();
    await expect(page.getByTestId('verify-result-card')).toContainText(/Chain valid|Chaîne valide/);
    await expect(page.getByTestId('audit-head-hash')).not.toBeEmpty();
  });

  test('Auditor: read-only invoice access with no write buttons, audit verify allowed', async ({
    page,
  }) => {
    const password = requireSeedPassword();
    await page.goto('/login');
    await loginThroughUi(page, 'auditor@tunisia-einvoicing.local', password);

    await expect(page).toHaveURL(/\/invoices$/);
    await expect(page.getByTestId('create-draft-link')).toHaveCount(0);

    const openLinks = page.locator('tbody a.btn');
    await expect(openLinks.first()).toBeVisible();
    const linkCount = await openLinks.count();
    expect(linkCount).toBeGreaterThan(0);

    await openLinks.first().click();
    await expect(page).toHaveURL(/\/invoices\/[0-9a-f-]{36}$/i);
    await expect(page.getByTestId('auditor-readonly-note')).toBeVisible();
    await expect(page.getByTestId('edit-draft-btn')).toHaveCount(0);
    await expect(page.getByTestId('issue-btn')).toHaveCount(0);
    await expect(page.getByTestId('sign-btn')).toHaveCount(0);
    await expect(page.getByTestId('submit-btn')).toHaveCount(0);

    await page.getByTestId('nav-audit-link').click();
    await expect(page).toHaveURL(/\/audit$/);
    await page.getByTestId('verify-chain-btn').click();
    await expect(page.getByTestId('verify-result-card')).toContainText(/Chain valid|Chaîne valide/);
  });

  test('Accountant: can see Create Draft but navigating to /audit redirects cleanly to /forbidden', async ({
    page,
  }) => {
    const password = requireSeedPassword();
    // Navigating unauthenticated to /audit preserves ?returnUrl=%2Faudit and tests roleGuard post-login
    await page.goto('/audit');
    await expect(page).toHaveURL(/\/login\?returnUrl=%2Faudit/);

    await loginThroughUi(page, 'accountant@tunisia-einvoicing.local', password);
    await expect(page).toHaveURL(/\/forbidden$/);
    await expect(page.getByText(/403/)).toBeVisible();
    await expect(page.getByTestId('nav-audit-link')).toHaveCount(0);

    await page.locator('a[href="/invoices"]').first().click();
    await expect(page).toHaveURL(/\/invoices$/);
    await expect(page.getByTestId('create-draft-link')).toBeVisible();
  });
});
