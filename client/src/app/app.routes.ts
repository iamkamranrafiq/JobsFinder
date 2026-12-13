import { Routes } from '@angular/router';

import { authGuard } from './core/auth/auth.guard';

// F1.1-BR5: every feature requires sign-in. The public landing page and DryRun demo are F5.5; the current
// /dry-run page runs on the user's own CV, so it is protected too.
export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'jobs' },
  {
    path: 'login',
    loadChildren: () => import('./features/auth/auth.routes').then((m) => m.LOGIN_ROUTES),
  },
  {
    path: 'register',
    loadChildren: () => import('./features/auth/auth.routes').then((m) => m.REGISTER_ROUTES),
  },
  {
    path: 'jobs',
    canActivate: [authGuard],
    loadChildren: () => import('./features/jobs/jobs.routes').then((m) => m.JOBS_ROUTES),
  },
  {
    path: 'cv',
    canActivate: [authGuard],
    loadChildren: () => import('./features/cv/cv.routes').then((m) => m.CV_ROUTES),
  },
  {
    path: 'dry-run',
    canActivate: [authGuard],
    loadChildren: () => import('./features/cycles/cycles.routes').then((m) => m.CYCLES_ROUTES),
  },
  {
    path: 'account',
    canActivate: [authGuard],
    loadChildren: () => import('./features/account/account.routes').then((m) => m.ACCOUNT_ROUTES),
  },
  { path: '**', redirectTo: 'jobs' },
];
