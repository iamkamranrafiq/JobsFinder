import { Routes } from '@angular/router';

import { guestGuard } from '../../core/auth/auth.guard';
import { Login } from './pages/login/login';
import { Register } from './pages/register/register';

/** Public pages. The session state is app-wide (AuthStore in root), so no feature store is provided here. */
export const LOGIN_ROUTES: Routes = [
  { path: '', component: Login, canActivate: [guestGuard], title: 'Sign in · JobsFinder' },
];

export const REGISTER_ROUTES: Routes = [
  {
    path: '',
    component: Register,
    canActivate: [guestGuard],
    title: 'Create account · JobsFinder',
  },
];
