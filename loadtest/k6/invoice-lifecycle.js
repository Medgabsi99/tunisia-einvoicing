import http from 'k6/http';
import { check, group, sleep } from 'k6';
import exec from 'k6/execution';
import { Counter, Rate, Trend } from 'k6/metrics';

const BASE_URL = (__ENV.BASE_URL || 'http://127.0.0.1:8080').replace(/\/+$/, '');
const DURATION = __ENV.LOADTEST_DURATION || '60s';
const READ_RATE = parseInt(__ENV.READ_RATE || '6', 10);
const WRITE_RATE = parseInt(__ENV.WRITE_RATE || '2', 10);
const REPLAY_RATE = parseInt(__ENV.REPLAY_RATE || '1', 10);

const CREDENTIALS = {
  admin: __ENV.LOADTEST_ADMIN_EMAIL || 'admin@tunisia-einvoicing.local',
  accountant: __ENV.LOADTEST_ACCOUNTANT_EMAIL || 'accountant@tunisia-einvoicing.local',
  auditor: __ENV.LOADTEST_AUDITOR_EMAIL || 'auditor@tunisia-einvoicing.local',
};

const server5xx = new Counter('server_5xx');
const unexpectedHttpErrors = new Rate('unexpected_http_errors');
const readMixDuration = new Trend('read_mix_duration', true);
const writeFlowDuration = new Trend('write_flow_duration', true);
const idempotentReplayDuration = new Trend('idempotent_replay_duration', true);

// Constant-arrival-rate (open model) avoids coordinated omission under DB row-lock contention
// on per-tenant gapless invoice numbering (invoicing.number_sequences) and audit chain heads.
export const options = {
  scenarios: {
    read_mix: {
      executor: 'constant-arrival-rate',
      rate: READ_RATE,
      timeUnit: '1s',
      duration: DURATION,
      preAllocatedVUs: 8,
      maxVUs: 32,
      exec: 'readMixScenario',
    },
    write_flow: {
      executor: 'constant-arrival-rate',
      rate: WRITE_RATE,
      timeUnit: '1s',
      duration: DURATION,
      preAllocatedVUs: 8,
      maxVUs: 32,
      exec: 'writeFlowScenario',
    },
    idempotent_replay: {
      executor: 'constant-arrival-rate',
      rate: REPLAY_RATE,
      timeUnit: '1s',
      duration: DURATION,
      preAllocatedVUs: 2,
      maxVUs: 8,
      exec: 'idempotentReplayScenario',
    },
  },
  thresholds: {
    server_5xx: ['count==0'],
    http_req_failed: ['rate<0.01'],
    unexpected_http_errors: ['rate<0.01'],
    read_mix_duration: ['p(95)<1500'],
    write_flow_duration: ['p(95)<4000'],
    idempotent_replay_duration: ['p(95)<1500'],
  },
};

// VU-local token cache seeded from setup(); avoids re-logging in per VU unless near JWT expiry.
let vuTokens = null;

function loginRole(email, password) {
  const res = http.post(
    `${BASE_URL}/api/v1/auth/login`,
    JSON.stringify({ email, password }),
    {
      headers: { 'Content-Type': 'application/json' },
      tags: { endpoint: 'auth_login' },
    },
  );

  if (res.status >= 500 || res.status === 0) {
    server5xx.add(1);
  }

  if (res.status !== 200) {
    throw new Error(`Login failed for seeded user role with HTTP ${res.status}`);
  }

  const parsed = res.json();
  return {
    email,
    accessToken: parsed.accessToken,
    expiresIn: typeof parsed.expiresIn === 'number' ? parsed.expiresIn : 900,
    obtainedAtMs: Date.now(),
  };
}

function getAuthToken(setupTokens, role) {
  if (!vuTokens) {
    vuTokens = {
      admin: Object.assign({}, setupTokens.admin),
      accountant: Object.assign({}, setupTokens.accountant),
      auditor: Object.assign({}, setupTokens.auditor),
    };
  }

  const current = vuTokens[role];
  const refreshAfterMs = Math.max(30_000, (current.expiresIn - 90) * 1000);
  if (Date.now() - current.obtainedAtMs >= refreshAfterMs) {
    const password = __ENV.DEV_SEED_PASSWORD || '';
    if (password) {
      vuTokens[role] = loginRole(current.email, password);
    }
  }

  return vuTokens[role].accessToken;
}

function recordOutcome(res, expectedStatus, allowedStatuses) {
  if (res.status >= 500 || res.status === 0) {
    server5xx.add(1);
  }

  const allowed = allowedStatuses || [expectedStatus];
  const isExpected = allowed.indexOf(res.status) !== -1;
  unexpectedHttpErrors.add(!isExpected);
  return isExpected;
}

function buildDraftPayload(issueDate, tag) {
  return JSON.stringify({
    issueDate,
    customer: {
      name: `LoadTest Client ${tag}`,
      address: '10 Avenue Habib Bourguiba, Tunis',
      matriculeFiscal: '7654321/B/B/M/000',
    },
    lines: [
      {
        description: `Services TIC ${tag}`,
        quantity: 2.0,
        unitPriceExclTax: 125.0,
        vatRate: 0.19,
      },
    ],
  });
}

export function setup() {
  const password = __ENV.DEV_SEED_PASSWORD || '';
  if (!password) {
    throw new Error('DEV_SEED_PASSWORD environment variable must be set for loadtest setup().');
  }

  const tokens = {
    admin: loginRole(CREDENTIALS.admin, password),
    accountant: loginRole(CREDENTIALS.accountant, password),
    auditor: loginRole(CREDENTIALS.auditor, password),
  };

  const todayIso = new Date().toISOString().slice(0, 10);
  const runId = `${Date.now()}-${Math.floor(Math.random() * 100000)}`;

  // Ensure at least one invoice exists for read_mix iteration 0.
  let seedInvoiceId = null;
  const listRes = http.get(`${BASE_URL}/api/v1/invoices?page=1&pageSize=10`, {
    headers: { Authorization: `Bearer ${tokens.auditor.accessToken}` },
  });
  if (listRes.status === 200) {
    const body = listRes.json();
    if (body && Array.isArray(body.items) && body.items.length > 0) {
      seedInvoiceId = body.items[0].id;
    }
  }

  // Create and enqueue a baseline invoice so readMix always hits real detail records.
  if (!seedInvoiceId) {
    const seedCreate = http.post(
      `${BASE_URL}/api/v1/invoices`,
      buildDraftPayload(todayIso, `seed-${runId}`),
      {
        headers: {
          Authorization: `Bearer ${tokens.accountant.accessToken}`,
          'Content-Type': 'application/json',
          'Idempotency-Key': `loadtest-seed-${runId}`,
        },
      },
    );
    if (seedCreate.status !== 201) {
      throw new Error(`Setup seed draft creation failed with HTTP ${seedCreate.status}`);
    }
    seedInvoiceId = seedCreate.json().id;
  }

  // Seed a committed Idempotency-Key before concurrent VUs replay it.
  const replayKey = `loadtest-replay-${runId}`;
  const replayPayload = buildDraftPayload(todayIso, `replay-${runId}`);
  const replaySeed = http.post(`${BASE_URL}/api/v1/invoices`, replayPayload, {
    headers: {
      Authorization: `Bearer ${tokens.accountant.accessToken}`,
      'Content-Type': 'application/json',
      'Idempotency-Key': replayKey,
    },
  });
  if (replaySeed.status !== 201) {
    throw new Error(`Setup idempotency replay seed failed with HTTP ${replaySeed.status}`);
  }

  return {
    tokens,
    todayIso,
    runId,
    seedInvoiceId,
    replayKey,
    replayPayload,
  };
}

export function readMixScenario(data) {
  const token = getAuthToken(data.tokens, 'auditor');
  const startMs = Date.now();

  group('read_mix', () => {
    const listRes = http.get(`${BASE_URL}/api/v1/invoices?page=1&pageSize=20`, {
      headers: { Authorization: `Bearer ${token}` },
      tags: { endpoint: 'invoices_list' },
    });
    const listOk = recordOutcome(listRes, 200);
    check(listRes, { 'GET /invoices 200': (r) => r.status === 200 });

    let targetId = data.seedInvoiceId;
    if (listOk) {
      const parsed = listRes.json();
      if (parsed && Array.isArray(parsed.items) && parsed.items.length > 0) {
        const idx = exec.scenario.iterationInTest % parsed.items.length;
        targetId = parsed.items[idx].id;
      }
    }

    const detailRes = http.get(`${BASE_URL}/api/v1/invoices/${targetId}`, {
      headers: { Authorization: `Bearer ${token}` },
      tags: { endpoint: 'invoices_detail' },
    });
    recordOutcome(detailRes, 200);
    check(detailRes, { 'GET /invoices/{id} 200': (r) => r.status === 200 });

    // Periodic intentional 404 check excluded from k6 error metrics via responseCallback.
    // Use a valid non-nil fixed GUID because the API rejects the nil GUID with 400 request.invalid_id by design.
    if (exec.scenario.iterationInTest % 10 === 0) {
      const missingRes = http.get(`${BASE_URL}/api/v1/invoices/aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee`, {
        headers: { Authorization: `Bearer ${token}` },
        tags: { endpoint: 'invoices_missing_404' },
        responseCallback: http.expectedStatuses(404),
      });
      recordOutcome(missingRes, 404);
      check(missingRes, { 'GET missing invoice expected 404': (r) => r.status === 404 });
    }
  });

  readMixDuration.add(Date.now() - startMs);
}

export function writeFlowScenario(data) {
  const token = getAuthToken(data.tokens, 'accountant');
  const iterTag = `vu${exec.vu.idInTest}-it${exec.scenario.iterationInTest}-${data.runId}`;
  const startMs = Date.now();

  group('write_flow', () => {
    const createRes = http.post(
      `${BASE_URL}/api/v1/invoices`,
      buildDraftPayload(data.todayIso, iterTag),
      {
        headers: {
          Authorization: `Bearer ${token}`,
          'Content-Type': 'application/json',
          'Idempotency-Key': `lt-${iterTag}`,
        },
        tags: { endpoint: 'invoices_create' },
      },
    );
    const createdOk = recordOutcome(createRes, 201);
    check(createRes, { 'POST /invoices 201': (r) => r.status === 201 });
    if (!createdOk) {
      return;
    }

    const invoiceId = createRes.json().id;

    const issueRes = http.post(`${BASE_URL}/api/v1/invoices/${invoiceId}/issue`, null, {
      headers: { Authorization: `Bearer ${token}` },
      tags: { endpoint: 'invoices_issue' },
    });
    const issuedOk = recordOutcome(issueRes, 200);
    check(issueRes, { 'POST /issue 200': (r) => r.status === 200 });
    if (!issuedOk) {
      return;
    }

    const signRes = http.post(`${BASE_URL}/api/v1/invoices/${invoiceId}/sign`, null, {
      headers: { Authorization: `Bearer ${token}` },
      tags: { endpoint: 'invoices_sign' },
    });
    const signedOk = recordOutcome(signRes, 200);
    check(signRes, { 'POST /sign 200': (r) => r.status === 200 });
    if (!signedOk) {
      return;
    }

    const submitRes = http.post(`${BASE_URL}/api/v1/invoices/${invoiceId}/submit`, null, {
      headers: { Authorization: `Bearer ${token}` },
      tags: { endpoint: 'invoices_submit' },
    });
    recordOutcome(submitRes, 202);
    check(submitRes, { 'POST /submit 202': (r) => r.status === 202 });
  });

  writeFlowDuration.add(Date.now() - startMs);
}

export function idempotentReplayScenario(data) {
  const token = getAuthToken(data.tokens, 'accountant');
  const startMs = Date.now();

  group('idempotent_replay', () => {
    const replayRes = http.post(`${BASE_URL}/api/v1/invoices`, data.replayPayload, {
      headers: {
        Authorization: `Bearer ${token}`,
        'Content-Type': 'application/json',
        'Idempotency-Key': data.replayKey,
      },
      tags: { endpoint: 'invoices_create_replay' },
    });
    recordOutcome(replayRes, 201);
    const replayHdr =
      replayRes.headers['Idempotent-Replayed'] ||
      replayRes.headers['idempotent-replayed'] ||
      '';
    check(replayRes, {
      'replay POST /invoices 201': (r) => r.status === 201,
      'replay header is true': () => String(replayHdr).toLowerCase() === 'true',
    });
  });

  idempotentReplayDuration.add(Date.now() - startMs);
  sleep(0.05);
}
