import { Routes } from '@angular/router';
import { authGuard, guestGuard } from './core/auth/auth.guard';
import { roleGuard } from './core/auth/role.guard';
import { AppShellComponent } from './layout/shell/app-shell.component';

export const routes: Routes = [
  {
    path: 'login',
    canActivate: [guestGuard],
    loadComponent: () =>
      import('./features/login/login.component').then((m) => m.LoginComponent),
  },
  {
    path: '',
    component: AppShellComponent,
    canActivate: [authGuard],
    children: [
      {
        path: '',
        pathMatch: 'full',
        redirectTo: 'invoices',
      },
      {
        path: 'invoices',
        canActivate: [roleGuard(['Admin', 'Accountant', 'Auditor'])],
        loadComponent: () =>
          import('./features/invoices/invoice-list.component').then(
            (m) => m.InvoiceListComponent,
          ),
      },
      {
        path: 'invoices/new',
        canActivate: [roleGuard(['Admin', 'Accountant'])],
        loadComponent: () =>
          import('./features/invoices/invoice-form.component').then(
            (m) => m.InvoiceFormComponent,
          ),
      },
      {
        path: 'invoices/:id/edit',
        canActivate: [roleGuard(['Admin', 'Accountant'])],
        loadComponent: () =>
          import('./features/invoices/invoice-form.component').then(
            (m) => m.InvoiceFormComponent,
          ),
      },
      {
        path: 'invoices/:id',
        canActivate: [roleGuard(['Admin', 'Accountant', 'Auditor'])],
        loadComponent: () =>
          import('./features/invoices/invoice-detail.component').then(
            (m) => m.InvoiceDetailComponent,
          ),
      },
      {
        path: 'audit',
        canActivate: [roleGuard(['Admin', 'Auditor'])],
        loadComponent: () =>
          import('./features/audit/audit-log.component').then(
            (m) => m.AuditLogComponent,
          ),
      },
      {
        path: 'tenant-profile',
        canActivate: [roleGuard(['Admin', 'Accountant', 'Auditor'])],
        loadComponent: () =>
          import('./features/tenant/tenant-profile.component').then(
            (m) => m.TenantProfileComponent,
          ),
      },
      {
        path: 'forbidden',
        loadComponent: () =>
          import('./features/forbidden/forbidden.component').then(
            (m) => m.ForbiddenComponent,
          ),
      },
    ],
  },
  {
    path: '**',
    loadComponent: () =>
      import('./features/not-found/not-found.component').then(
        (m) => m.NotFoundComponent,
      ),
  },
];
