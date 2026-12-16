import { HttpClient, HttpHeaders } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { map, Observable } from 'rxjs';
import {
  EntityWithEtag,
  TenantProfileResponse,
  UpsertTenantProfileHttpRequest,
} from '../../api/api.models';

@Injectable({ providedIn: 'root' })
export class TenantApiService {
  private readonly http = inject(HttpClient);

  getProfile(): Observable<EntityWithEtag<TenantProfileResponse>> {
    return this.http
      .get<TenantProfileResponse>('/api/v1/tenant/profile', {
        observe: 'response',
      })
      .pipe(
        map((resp) => ({
          data: resp.body as TenantProfileResponse,
          etag: resp.headers.get('ETag'),
        })),
      );
  }

  upsertProfile(
    payload: UpsertTenantProfileHttpRequest,
    ifMatchEtag: string | null,
  ): Observable<EntityWithEtag<TenantProfileResponse>> {
    let headers = new HttpHeaders();
    const trimmedEtag = ifMatchEtag?.trim();
    if (trimmedEtag) {
      headers = headers.set('If-Match', trimmedEtag);
    }

    return this.http
      .put<TenantProfileResponse>('/api/v1/tenant/profile', payload, {
        headers,
        observe: 'response',
      })
      .pipe(
        map((resp) => ({
          data: resp.body as TenantProfileResponse,
          etag: resp.headers.get('ETag'),
        })),
      );
  }
}
