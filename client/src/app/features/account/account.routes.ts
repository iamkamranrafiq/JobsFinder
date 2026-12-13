import { Routes } from '@angular/router';

import { Security } from './pages/security/security';
import { MfaStore } from './state/mfa.store';

/** The signed-in user's account settings. The route itself is guarded in app.routes.ts. */
export const ACCOUNT_ROUTES: Routes = [
  {
    path: '',
    providers: [MfaStore],
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'security' },
      { path: 'security', component: Security, title: 'Security · JobsFinder' },
    ],
  },
];
