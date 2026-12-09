import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const projectRoot = path.resolve(__dirname, '..');
const openApiPath = path.join(projectRoot, 'openapi', 'v1.json');
const outputPath = path.join(projectRoot, 'src', 'app', 'api', 'openapi.generated.ts');

/**
 * Resolves a local OpenAPI component schema `$ref` and verifies that its target exists.
 * @param {string} ref
 * @param {Record<string, unknown>} schemas
 * @param {string} pathContext
 */
export function resolveRefName(ref, schemas, pathContext = 'root') {
  if (typeof ref !== 'string') {
    throw new Error(`Unsupported OpenAPI $ref at ${pathContext}: expected string.`);
  }

  const match = /^#\/components\/schemas\/([A-Za-z0-9_.-]+)$/.exec(ref);
  if (!match) {
    throw new Error(
      `Unsupported OpenAPI $ref at ${pathContext}: "${ref}" (only local #/components/schemas/<Name> references are supported).`,
    );
  }

  const schemaName = match[1];
  if (!schemas || !Object.prototype.hasOwnProperty.call(schemas, schemaName)) {
    throw new Error(
      `Unresolved OpenAPI $ref at ${pathContext}: referenced schema "${schemaName}" not found in components.schemas.`,
    );
  }

  return sanitizeTypeName(schemaName);
}

export function sanitizeTypeName(name) {
  return name.replace(/[^A-Za-z0-9_]/g, '_');
}

function formatPropertyKey(key) {
  return /^[A-Za-z_$][A-Za-z0-9_$]*$/.test(key) ? key : JSON.stringify(key);
}

export function schemaToTs(schema, schemas = {}, indentLevel = 1, pathContext = 'root') {
  if (!schema || typeof schema !== 'object' || Array.isArray(schema)) {
    throw new Error(`Unsupported OpenAPI schema at ${pathContext}: expected non-null schema object.`);
  }

  for (const unsupportedKeyword of ['allOf', 'oneOf', 'anyOf', 'not', 'patternProperties']) {
    if (Object.prototype.hasOwnProperty.call(schema, unsupportedKeyword)) {
      throw new Error(
        `Unsupported OpenAPI construct "${unsupportedKeyword}" at ${pathContext}: only direct object/primitive/array/enum/$ref schemas are supported.`,
      );
    }
  }

  if (Object.prototype.hasOwnProperty.call(schema, '$ref')) {
    return resolveRefName(schema.$ref, schemas, pathContext);
  }

  if (Object.prototype.hasOwnProperty.call(schema, 'enum')) {
    if (!Array.isArray(schema.enum) || schema.enum.length === 0) {
      throw new Error(`Unsupported OpenAPI enum at ${pathContext}: expected a non-empty array.`);
    }
    for (const val of schema.enum) {
      if (val !== null && !['string', 'number', 'boolean'].includes(typeof val)) {
        throw new Error(`Unsupported OpenAPI enum literal at ${pathContext}: ${JSON.stringify(val)}.`);
      }
    }
    return schema.enum.map((v) => JSON.stringify(v)).join(' | ');
  }

  const types = Array.isArray(schema.type)
    ? schema.type
    : schema.type !== undefined
      ? [schema.type]
      : [];

  if (types.length > 1) {
    const mapped = types.map((t) => schemaToTs({ ...schema, type: t }, schemas, indentLevel, pathContext));
    return [...new Set(mapped)].join(' | ');
  }

  const singleType = types[0];

  if (singleType === 'null') {
    return 'null';
  }
  if (singleType === 'string') {
    return 'string';
  }
  if (singleType === 'integer' || singleType === 'number') {
    return 'number';
  }
  if (singleType === 'boolean') {
    return 'boolean';
  }
  if (singleType === 'array') {
    if (!schema.items || typeof schema.items !== 'object') {
      throw new Error(`Unsupported OpenAPI array schema at ${pathContext}: "items" schema object is required.`);
    }
    const itemType = schemaToTs(schema.items, schemas, indentLevel, `${pathContext}.items`);
    const wrapped = itemType.includes(' | ') || itemType.includes('\n') ? `(${itemType})` : itemType;
    return `readonly ${wrapped}[]`;
  }

  if (singleType === 'object' || (singleType === undefined && schema.properties)) {
    const props = schema.properties ?? {};
    if (typeof props !== 'object' || Array.isArray(props)) {
      throw new Error(`Unsupported OpenAPI "properties" shape at ${pathContext}: expected object map.`);
    }

    const propKeys = Object.keys(props);
    const hasAddPropsObject =
      schema.additionalProperties !== undefined &&
      schema.additionalProperties !== null &&
      typeof schema.additionalProperties === 'object' &&
      !Array.isArray(schema.additionalProperties);

    if (propKeys.length === 0) {
      if (hasAddPropsObject) {
        return `Record<string, ${schemaToTs(schema.additionalProperties, schemas, indentLevel, `${pathContext}.additionalProperties`)}>`;
      }
      if (schema.additionalProperties === false) {
        return 'Record<string, never>';
      }
      throw new Error(
        `Unsupported OpenAPI empty object schema at ${pathContext}: provide "properties" or typed "additionalProperties".`,
      );
    }

    const requiredSet = new Set(Array.isArray(schema.required) ? schema.required : []);
    const indent = '  '.repeat(indentLevel);
    const closeIndent = '  '.repeat(indentLevel - 1);
    const lines = propKeys.map((propKey) => {
      const propSchema = props[propKey];
      const optionalMarker = requiredSet.has(propKey) ? '' : '?';
      return `${indent}readonly ${formatPropertyKey(propKey)}${optionalMarker}: ${schemaToTs(propSchema, schemas, indentLevel + 1, `${pathContext}.properties.${propKey}`)};`;
    });

    if (hasAddPropsObject) {
      lines.push(
        `${indent}readonly [key: string]: ${schemaToTs(schema.additionalProperties, schemas, indentLevel + 1, `${pathContext}.additionalProperties`)};`,
      );
    } else if (schema.additionalProperties !== undefined && schema.additionalProperties !== false) {
      throw new Error(
        `Unsupported OpenAPI "additionalProperties" value (${JSON.stringify(schema.additionalProperties)}) at ${pathContext}: use false or a schema object.`,
      );
    }

    return `{\n${lines.join('\n')}\n${closeIndent}}`;
  }

  throw new Error(
    `Unsupported OpenAPI schema shape at ${pathContext}: ${JSON.stringify(schema)}.`,
  );
}

export function generateTypesFromSpec(spec) {
  if (!spec || typeof spec !== 'object') {
    throw new Error('Invalid OpenAPI document: expected top-level object.');
  }

  const schemas = spec?.components?.schemas ?? {};
  const schemaNames = Object.keys(schemas).sort();
  const blocks = schemaNames.map((name) => {
    const tsName = sanitizeTypeName(name);
    const schema = schemas[name];
    const context = `components.schemas.${name}`;
    if ((schema?.type === 'object' || schema?.properties) && !Array.isArray(schema?.type)) {
      const body = schemaToTs(schema, schemas, 1, context);
      if (body.startsWith('{')) {
        return `export interface ${tsName} ${body}`;
      }
      return `export type ${tsName} = ${body};`;
    }
    return `export type ${tsName} = ${schemaToTs(schema, schemas, 1, context)};`;
  });

  // Also emit path/method registry metadata from spec.paths for compile-time route verification.
  const paths = spec?.paths ?? {};
  const pathNames = Object.keys(paths).sort();
  const routeLines = [];
  for (const p of pathNames) {
    const methods = Object.keys(paths[p] ?? {})
      .filter((m) => ['get', 'post', 'put', 'patch', 'delete'].includes(m.toLowerCase()))
      .sort()
      .map((m) => JSON.stringify(m.toUpperCase()))
      .join(' | ');
    if (methods) {
      routeLines.push(`  readonly ${JSON.stringify(p)}: ${methods};`);
    }
  }

  return [
    '/**',
    ' * AUTO-GENERATED FILE — DO NOT EDIT MANUALLY.',
    ' * Generated from openapi/v1.json by scripts/generate-api-types.mjs.',
    ' * Run "npm run api:types" after refreshing openapi/v1.json; verified by "npm run api:types:check".',
    ' */',
    '',
    ...blocks,
    '',
    'export interface OpenApiPaths {',
    ...routeLines,
    '}',
    '',
  ].join('\n');
}

function runCli() {
  const checkMode = process.argv.includes('--check');
  const rawSpec = fs.readFileSync(openApiPath, 'utf8');
  const spec = JSON.parse(rawSpec);
  const generated = generateTypesFromSpec(spec);

  if (checkMode) {
    if (!fs.existsSync(outputPath)) {
      console.error(`OpenAPI drift check failed: ${outputPath} does not exist. Run "npm run api:types".`);
      process.exit(1);
    }
    const current = fs.readFileSync(outputPath, 'utf8').replace(/\r\n/g, '\n');
    if (current !== generated.replace(/\r\n/g, '\n')) {
      console.error('OpenAPI drift detected: src/app/api/openapi.generated.ts is out of date with openapi/v1.json. Run "npm run api:types".');
      process.exit(1);
    }
    console.log('OpenAPI types match openapi/v1.json (0 drift).');
  } else {
    fs.mkdirSync(path.dirname(outputPath), { recursive: true });
    fs.writeFileSync(outputPath, generated, 'utf8');
    console.log(`Generated ${outputPath} from openapi/v1.json (${Object.keys(spec?.components?.schemas ?? {}).length} schemas).`);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  runCli();
}
