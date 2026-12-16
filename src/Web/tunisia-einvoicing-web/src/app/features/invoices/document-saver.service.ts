import { DOCUMENT } from '@angular/common';
import { inject, Injectable } from '@angular/core';

export const OBJECT_URL_REVOKE_DELAY_MS = 30_000;

@Injectable({ providedIn: 'root' })
export class DocumentSaverService {
  private readonly document = inject(DOCUMENT);

  saveBlob(blob: Blob, rawFilename: string): string {
    const safeName = sanitizeFilename(rawFilename, 'document.bin');
    const objectUrl = URL.createObjectURL(blob);

    try {
      const anchor = this.document.createElement('a');
      anchor.href = objectUrl;
      anchor.download = safeName;
      anchor.rel = 'noopener';
      anchor.style.display = 'none';
      this.document.body.appendChild(anchor);
      anchor.click();
      this.document.body.removeChild(anchor);
    } finally {
      globalThis.setTimeout(() => {
        URL.revokeObjectURL(objectUrl);
      }, OBJECT_URL_REVOKE_DELAY_MS);
    }

    return safeName;
  }
}

export function extractSafeDownloadFilename(
  contentDisposition: string | null,
  fallbackBase: string,
  extension: 'pdf' | 'xml' | 'json',
): string {
  const fromHeader = parseContentDispositionFilename(contentDisposition);
  const safeFallback = sanitizeFilename(`${fallbackBase || 'invoice'}.${extension}`, `invoice.${extension}`);
  if (!fromHeader) {
    return safeFallback;
  }

  return sanitizeFilename(fromHeader, safeFallback);
}

function parseContentDispositionFilename(header: string | null): string | null {
  if (!header) {
    return null;
  }

  const extMatch = /filename\*\s*=\s*(?:UTF-8''|)([^;\r\n]+)/i.exec(header);
  if (extMatch?.[1]) {
    try {
      return decodeURIComponent(extMatch[1].trim().replace(/^["']|["']$/g, ''));
    } catch {
      return extMatch[1].trim().replace(/^["']|["']$/g, '');
    }
  }

  const basicMatch = /filename\s*=\s*"?([^";\r\n]+)"?/i.exec(header);
  return basicMatch?.[1]?.trim() ?? null;
}

export function sanitizeFilename(raw: string, fallback: string): string {
  const leaf = raw.split(/[\\/]/).pop()?.trim() ?? '';
  const cleaned = leaf.replace(/[^A-Za-z0-9._-]/g, '_').replace(/\.{2,}/g, '_');
  if (!cleaned || cleaned === '.' || cleaned === '..' || cleaned.startsWith('.')) {
    return fallback;
  }
  return cleaned.slice(0, 120);
}
