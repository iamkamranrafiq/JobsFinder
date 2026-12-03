import { Routes } from '@angular/router';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'jobs' },
  { path: 'jobs', loadChildren: () => import('./features/jobs/jobs.routes').then((m) => m.JOBS_ROUTES) },
  { path: 'cv', loadChildren: () => import('./features/cv/cv.routes').then((m) => m.CV_ROUTES) },
  {
    path: 'dry-run',
    loadChildren: () => import('./features/cycles/cycles.routes').then((m) => m.CYCLES_ROUTES),
  },
  { path: '**', redirectTo: 'jobs' },
];
