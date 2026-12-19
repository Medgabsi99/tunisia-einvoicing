import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { APIRequestContext, expect, Page, test } from '@playwright/test';

const OUTPUT_DIR = path.resolve(__dirname, '../../../../docs/images');
const SEED_PASSWORD = process.env['DEV_SEED_PASSWORD'] || process.env['E2E_SEED_PASSWORD'] || '';

interface InvoiceDraftPayload {
  issueDate: string;
  customer: {
    name: string;
    address: string;
    matriculeFiscal: string;
  };
  lines: Array<{
    description: string;
    quantity: number;
    unitPriceExclTax: number;
    vatRate: number;
  }>;
}

interface SubmissionStatusBody {
  state: string;
  registrationReference?: string | null;
}

function requireSeedPassword(): string {
  if (!SEED_PASSWORD) {
    throw new Error(
      'DEV_SEED_PASSWORD (or E2E_SEED_PASSWORD) must be set in the environment before running npm run screenshots.',
    );
  }
  return SEED_PASSWORD;
}

function stableIdempotencyKey(label: string): string {
  // Deterministic per-label key allows safe re-runs within the 24h idempotency window
  // while staying strictly within ^[A-Za-z0-9_-]{16,64}$.
  const hash = crypto.createHash('sha256').update(`readme-screenshot-${label}`).digest('hex').slice(0, 16);
  return `shot-${label}-${hash}`.slice(0, 64);
}

async function apiLogin(request: APIRequestContext, email: string, password: string): Promise<string> {
  const res = await request.post('/api/v1/auth/login', {
    data: { email, password },
  });
  expect(res.ok(), `API login failed for ${email}: HTTP ${res.status()}`).toBeTruthy();
  const body = (await res.json()) as { accessToken?: string };
  expect(body.accessToken, `Missing accessToken for ${email}`).toBeTruthy();
  return body.accessToken!;
}

async function ensureDraft(
  request: APIRequestContext,
  token: string,
  label: string,
  payload: InvoiceDraftPayload,
): Promise<{ id: string; status: string }> {
  const res = await request.post('/api/v1/invoices', {
    headers: {
      Authorization: `Bearer ${token}`,
      'Idempotency-Key': stableIdempotencyKey(label),
    },
    data: payload,
  });
  expect(res.status(), `Draft create failed for ${label}: HTTP ${res.status()}`).toBe(201);
  return (await res.json()) as { id: string; status: string };
}

async function issueIfDraft(
  request: APIRequestContext,
  token: string,
  invoiceId: string,
  currentStatus: string,
): Promise<string> {
  if (currentStatus !== 'Draft') {
    return currentStatus;
  }
  const res = await request.post(`/api/v1/invoices/${invoiceId}/issue`, {
    headers: { Authorization: `Bearer ${token}` },
  });
  expect(res.ok(), `Issue failed for ${invoiceId}: HTTP ${res.status()}`).toBeTruthy();
  const body = (await res.json()) as { status: string };
  return body.status;
}

async function signIfIssued(
  request: APIRequestContext,
  token: string,
  invoiceId: string,
  currentStatus: string,
): Promise<string> {
  if (currentStatus !== 'Issued') {
    return currentStatus;
  }
  const res = await request.post(`/api/v1/invoices/${invoiceId}/sign`, {
    headers: { Authorization: `Bearer ${token}` },
  });
  expect(res.ok(), `Sign failed for ${invoiceId}: HTTP ${res.status()}`).toBeTruthy();
  const body = (await res.json()) as { status: string };
  return body.status;
}

async function submitAndWaitRegistered(
  request: APIRequestContext,
  token: string,
  invoiceId: string,
  currentStatus: string,
): Promise<void> {
  if (currentStatus === 'Signed') {
    const submitRes = await request.post(`/api/v1/invoices/${invoiceId}/submit`, {
      headers: { Authorization: `Bearer ${token}` },
    });
    expect(submitRes.status(), `Submit failed for ${invoiceId}: HTTP ${submitRes.status()}`).toBe(202);
  }

  const deadline = Date.now() + 60_000;
  while (Date.now() < deadline) {
    const statusRes = await request.get(`/api/v1/invoices/${invoiceId}/submission`, {
      headers: { Authorization: `Bearer ${token}` },
    });
    if (statusRes.ok()) {
      const body = (await statusRes.json()) as SubmissionStatusBody;
      if (body.state === 'Succeeded') {
        expect(body.registrationReference).toMatch(/^MOCK-[0-9A-F]{16}$/);
        return;
      }
      if (body.state === 'Rejected' || body.state === 'DeadLettered') {
        throw new Error(`Submission for ${invoiceId} ended in unexpected state: ${body.state}`);
      }
    }
    await new Promise((resolve) => setTimeout(resolve, 1_000));
  }

  throw new Error(`Timed out waiting for submission ${invoiceId} to reach Succeeded.`);
}

async function switchToEnglish(page: Page): Promise<void> {
  const enBtn = page.getByRole('button', { name: 'EN', exact: true });
  await expect(enBtn).toBeVisible();
  await enBtn.click();
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
}

async function loginThroughUiInEnglish(page: Page, email: string, password: string): Promise<void> {
  await page.goto('/login');
  await switchToEnglish(page);
  await expect(page.getByText('MOCK TTN environment – not the real El Fatoora / TTN')).toBeVisible();
  await page.locator('#login-email').fill(email);
  await page.locator('#login-password').fill(password);
  await page.locator('button[type="submit"]').click();
}

test('capture README screenshots (English UI, fictional dev seed data)', async ({ browser, request }) => {
  const password = requireSeedPassword();
  fs.mkdirSync(OUTPUT_DIR, { recursive: true });

  // 1. Self-seed fictional dataset via API (idempotent per label)
  const accountantToken = await apiLogin(request, 'accountant@tunisia-einvoicing.local', password);
  const today = new Date().toISOString().slice(0, 10);

  const draftInv = await ensureDraft(request, accountantToken, 'draft-01', {
    issueDate: today,
    customer: {
      name: 'Client Demo SARL',
      address: '12 Rue du Lac Biwa, Tunis',
      matriculeFiscal: '7654321/B/B/M/000',
    },
    lines: [
      { description: 'Technical Scoping Workshop', quantity: 2, unitPriceExclTax: 180, vatRate: 0.19 },
    ],
  });
  expect(draftInv.status).toBe('Draft');

  const issuedInv = await ensureDraft(request, accountantToken, 'issued-01', {
    issueDate: today,
    customer: {
      name: 'Atelier Carthage SUARL',
      address: '8 Avenue de la Liberte, Ariana',
      matriculeFiscal: '2345678/C/A/M/000',
    },
    lines: [
      { description: 'API Integration Advisory', quantity: 3, unitPriceExclTax: 220, vatRate: 0.19 },
      { description: 'Documentation Review', quantity: 1, unitPriceExclTax: 140, vatRate: 0.07 },
    ],
  });
  await issueIfDraft(request, accountantToken, issuedInv.id, issuedInv.status);

  const signedInv = await ensureDraft(request, accountantToken, 'signed-01', {
    issueDate: today,
    customer: {
      name: 'Societe Horizon Demo SA',
      address: '45 Avenue Habib Bourguiba, Sousse',
      matriculeFiscal: '3456789/D/B/M/000',
    },
    lines: [
      { description: 'Architecture Review Session', quantity: 4, unitPriceExclTax: 250, vatRate: 0.19 },
    ],
  });
  const signedStatus = await issueIfDraft(request, accountantToken, signedInv.id, signedInv.status);
  await signIfIssued(request, accountantToken, signedInv.id, signedStatus);

  const reg1 = await ensureDraft(request, accountantToken, 'registered-01', {
    issueDate: today,
    customer: {
      name: 'Maghreb Services Demo SARL',
      address: '20 Rue de Marseille, Tunis',
      matriculeFiscal: '4567890/E/A/M/000',
    },
    lines: [
      { description: 'Quarterly Support Package', quantity: 1, unitPriceExclTax: 950, vatRate: 0.19 },
      { description: 'Onboarding Session', quantity: 2, unitPriceExclTax: 175, vatRate: 0.13 },
    ],
  });
  let reg1Status = await issueIfDraft(request, accountantToken, reg1.id, reg1.status);
  reg1Status = await signIfIssued(request, accountantToken, reg1.id, reg1Status);
  await submitAndWaitRegistered(request, accountantToken, reg1.id, reg1Status);

  const reg2 = await ensureDraft(request, accountantToken, 'registered-02', {
    issueDate: today,
    customer: {
      name: 'Medina Logistics Demo SARL',
      address: '5 Zone Industrielle, Sfax',
      matriculeFiscal: '5678901/F/B/M/000',
    },
    lines: [
      { description: 'Platform Hosting (Demo)', quantity: 3, unitPriceExclTax: 300, vatRate: 0.19 },
      { description: 'Security Assessment', quantity: 1, unitPriceExclTax: 600, vatRate: 0.19 },
    ],
  });
  let reg2Status = await issueIfDraft(request, accountantToken, reg2.id, reg2.status);
  reg2Status = await signIfIssued(request, accountantToken, reg2.id, reg2Status);
  await submitAndWaitRegistered(request, accountantToken, reg2.id, reg2Status);

  // 2. Screenshot 01 — Login page (EMPTY fields, no credentials typed)
  const loginContext = await browser.newContext({ viewport: { width: 1440, height: 900 }, deviceScaleFactor: 1 });
  const loginPage = await loginContext.newPage();
  await loginPage.goto('/login');
  await switchToEnglish(loginPage);
  await expect(loginPage.getByText('MOCK TTN environment – not the real El Fatoora / TTN')).toBeVisible();
  await expect(loginPage.locator('#login-email')).toHaveValue('');
  await expect(loginPage.locator('#login-password')).toHaveValue('');
  await loginPage.screenshot({ path: path.join(OUTPUT_DIR, '01-login.png'), fullPage: false });
  await loginContext.close();

  // 3. Screenshot 02 — Invoice list & Screenshot 05 — Create draft form (Admin)
  const adminContext = await browser.newContext({ viewport: { width: 1440, height: 900 }, deviceScaleFactor: 1 });
  const adminPage = await adminContext.newPage();
  await loginThroughUiInEnglish(adminPage, 'admin@tunisia-einvoicing.local', password);
  await expect(adminPage).toHaveURL(/\/invoices$/);
  await expect(adminPage.locator('tbody tr').first()).toBeVisible();
  await expect(adminPage.getByText('MOCK TTN environment – not the real El Fatoora / TTN')).toBeVisible();
  const listOverflow = await adminPage.locator('.table-wrapper').evaluate((el) => ({
    scrollWidth: el.scrollWidth,
    clientWidth: el.clientWidth,
  }));
  expect(
    listOverflow.scrollWidth,
    `Invoice table horizontally clipped at 1440x900: scrollWidth=${listOverflow.scrollWidth}, clientWidth=${listOverflow.clientWidth}`,
  ).toBeLessThanOrEqual(listOverflow.clientWidth);
  await adminPage.screenshot({ path: path.join(OUTPUT_DIR, '02-invoice-list.png'), fullPage: false });

  // 4. Screenshot 03 — Registered invoice detail with submission status & MOCK registration reference
  // Navigate via SPA routerLink (not page.goto) so the in-memory JWT signal stays active.
  await adminPage.locator(`a[href="/invoices/${reg2.id}"]`).first().click();
  await expect(adminPage).toHaveURL(new RegExp(`/invoices/${reg2.id}$`, 'i'));
  await expect(adminPage.getByTestId('registration-ref')).toHaveText(/MOCK-[0-9A-F]{16}/);
  await expect(adminPage.getByTestId('actions-card')).toHaveCount(0);
  await adminPage.getByTestId('submission-refresh-btn').click();
  await expect(adminPage.getByTestId('submission-state')).toHaveText('Succeeded (MOCK)');
  await expect(adminPage.getByText('MOCK TTN environment – not the real El Fatoora / TTN')).toBeVisible();
  await adminPage.screenshot({ path: path.join(OUTPUT_DIR, '03-invoice-detail.png'), fullPage: true });

  // 5. Screenshot 05 — Create draft invoice form (fictional unsaved sample inputs)
  await adminPage.locator('a[href="/invoices"]').first().click();
  await expect(adminPage).toHaveURL(/\/invoices$/);
  await adminPage.getByTestId('create-draft-link').click();
  await expect(adminPage).toHaveURL(/\/invoices\/new$/);
  await expect(adminPage.locator('#customerName')).toBeVisible();
  await expect(adminPage.getByText('MOCK TTN environment – not the real El Fatoora / TTN')).toBeVisible();
  await adminPage.locator('#customerName').fill('Client Example Demo SARL');
  await adminPage.locator('#customerAddress').fill('10 Avenue de Paris, Tunis');
  await adminPage.locator('#customerMf').fill('7654321/B/B/M/000');
  await adminPage.locator('#desc-0').fill('Cloud Migration Workshop');
  await adminPage.locator('#qty-0').fill('2');
  await adminPage.locator('#price-0').fill('350');
  await adminPage.locator('#price-0').blur();
  await adminPage.screenshot({ path: path.join(OUTPUT_DIR, '05-create-invoice.png'), fullPage: true });
  await adminContext.close();

  // 6. Screenshot 04 — Audit log & hash-chain verification (Auditor)
  const auditorContext = await browser.newContext({ viewport: { width: 1440, height: 900 }, deviceScaleFactor: 1 });
  const auditorPage = await auditorContext.newPage();
  await loginThroughUiInEnglish(auditorPage, 'auditor@tunisia-einvoicing.local', password);
  await expect(auditorPage).toHaveURL(/\/invoices$/);
  await auditorPage.getByTestId('nav-audit-link').click();
  await expect(auditorPage).toHaveURL(/\/audit$/);
  await expect(auditorPage.getByText('InvoiceRegistered').first()).toBeVisible();
  await auditorPage.getByTestId('verify-chain-btn').click();
  await expect(auditorPage.getByTestId('verify-result-card')).toContainText('Chain valid');
  await expect(auditorPage.getByTestId('audit-head-hash')).not.toBeEmpty();
  await expect(auditorPage.getByText('MOCK TTN environment – not the real El Fatoora / TTN')).toBeVisible();
  await auditorPage.screenshot({ path: path.join(OUTPUT_DIR, '04-audit-verify.png'), fullPage: false });
  await auditorContext.close();
});
