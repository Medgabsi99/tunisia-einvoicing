import assert from 'node:assert/strict';
import test from 'node:test';
import { generateTypesFromSpec } from './generate-api-types.mjs';

test('generateTypesFromSpec emits TypeScript for $ref, nullable unions, integer/string unions, arrays, enum, additionalProperties, and required vs optional fields', () => {
  const fixtureSpec = {
    openapi: '3.1.0',
    paths: {
      '/api/v1/sample': {
        get: {},
        post: {},
      },
    },
    components: {
      schemas: {
        InvoiceStatus: {
          type: 'string',
          enum: ['Draft', 'Issued', 'Registered'],
        },
        MoneyMap: {
          type: 'object',
          additionalProperties: {
            type: ['number', 'string'],
          },
        },
        SamplePayload: {
          type: 'object',
          required: ['id', 'status', 'lines'],
          additionalProperties: {
            type: 'string',
          },
          properties: {
            id: { type: 'string' },
            status: { $ref: '#/components/schemas/InvoiceStatus' },
            note: { type: ['null', 'string'] },
            totalAmount: { type: ['integer', 'string'] },
            lines: {
              type: 'array',
              items: {
                $ref: '#/components/schemas/MoneyMap',
              },
            },
            tags: {
              type: 'array',
              items: { type: ['null', 'string'] },
            },
          },
        },
      },
    },
  };

  const output = generateTypesFromSpec(fixtureSpec);

  assert.match(output, /export type InvoiceStatus = "Draft" \| "Issued" \| "Registered";/);
  assert.match(output, /export type MoneyMap = Record<string, number \| string>;/);
  assert.match(output, /export interface SamplePayload \{/);
  assert.match(output, /\n {2}readonly id: string;/);
  assert.match(output, /\n {2}readonly status: InvoiceStatus;/);
  assert.match(output, /\n {2}readonly note\?: null \| string;/);
  assert.match(output, /\n {2}readonly totalAmount\?: number \| string;/);
  assert.match(output, /\n {2}readonly lines: readonly MoneyMap\[\];/);
  assert.match(output, /\n {2}readonly tags\?: readonly \(null \| string\)\[\];/);
  assert.match(output, /\n {2}readonly \[key: string\]: string;/);
  assert.match(output, /export interface OpenApiPaths \{/);
  assert.match(output, /readonly "\/api\/v1\/sample": "GET" \| "POST";/);
});

test('generateTypesFromSpec throws explicit errors for allOf, unsupported $ref forms, unresolved $ref targets, and unknown shapes', () => {
  assert.throws(
    () =>
      generateTypesFromSpec({
        components: {
          schemas: {
            Combined: {
              allOf: [{ type: 'object', properties: { a: { type: 'string' } } }],
            },
          },
        },
      }),
    /Unsupported OpenAPI construct "allOf"/,
  );

  assert.throws(
    () =>
      generateTypesFromSpec({
        components: {
          schemas: {
            ExternalRefHolder: {
              type: 'object',
              properties: {
                x: { $ref: 'other.json#/components/schemas/Other' },
              },
            },
          },
        },
      }),
    /Unsupported OpenAPI \$ref.*other\.json#\/components\/schemas\/Other/,
  );

  assert.throws(
    () =>
      generateTypesFromSpec({
        components: {
          schemas: {
            DanglingRefHolder: {
              type: 'object',
              properties: {
                x: { $ref: '#/components/schemas/DoesNotExist' },
              },
            },
          },
        },
      }),
    /Unresolved OpenAPI \$ref.*DoesNotExist/,
  );

  assert.throws(
    () =>
      generateTypesFromSpec({
        components: {
          schemas: {
            EmptySchema: {},
          },
        },
      }),
    /Unsupported OpenAPI schema shape/,
  );

  assert.throws(
    () =>
      generateTypesFromSpec({
        components: {
          schemas: {
            OpaqueObject: { type: 'object' },
          },
        },
      }),
    /Unsupported OpenAPI empty object schema/,
  );
});
