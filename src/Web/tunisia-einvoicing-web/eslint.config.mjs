// @ts-check
import eslint from '@eslint/js';
import { defineConfig } from 'eslint/config';
import tseslint from 'typescript-eslint';
import angular from 'angular-eslint';

export default defineConfig(
  {
    ignores: ['.angular/**', 'coverage/**', 'dist/**', 'node_modules/**', 'src/app/api/openapi.generated.ts'],
  },
  {
    files: ['src/**/*.ts'],
    extends: [
      eslint.configs.recommended,
      tseslint.configs.recommended,
      tseslint.configs.stylistic,
      angular.configs.tsRecommended,
    ],
    processor: angular.processInlineTemplates,
    rules: {
      '@angular-eslint/directive-selector': [
        'error',
        {
          type: 'attribute',
          prefix: 'app',
          style: 'camelCase',
        },
      ],
      '@angular-eslint/component-selector': [
        'error',
        {
          type: 'element',
          prefix: 'app',
          style: 'kebab-case',
        },
      ],
      'no-eval': 'error',
      'no-implied-eval': 'error',
      'no-new-func': 'error',
      'no-restricted-properties': [
        'error',
        {
          property: 'innerHTML',
          message: 'Direct innerHTML assignment is forbidden by security policy; use Angular template binding.',
        },
        {
          property: 'outerHTML',
          message: 'Direct outerHTML assignment is forbidden by security policy.',
        },
        {
          property: 'bypassSecurityTrustHtml',
          message: 'DomSanitizer bypassSecurityTrust* APIs are forbidden in this application.',
        },
        {
          property: 'bypassSecurityTrustScript',
          message: 'DomSanitizer bypassSecurityTrust* APIs are forbidden in this application.',
        },
        {
          property: 'bypassSecurityTrustStyle',
          message: 'DomSanitizer bypassSecurityTrust* APIs are forbidden in this application.',
        },
        {
          property: 'bypassSecurityTrustUrl',
          message: 'DomSanitizer bypassSecurityTrust* APIs are forbidden in this application.',
        },
        {
          property: 'bypassSecurityTrustResourceUrl',
          message: 'DomSanitizer bypassSecurityTrust* APIs are forbidden in this application.',
        },
      ],
    },
  },
  {
    files: ['src/**/*.html'],
    extends: [
      angular.configs.templateRecommended,
      angular.configs.templateAccessibility,
    ],
    rules: {},
  },
);
