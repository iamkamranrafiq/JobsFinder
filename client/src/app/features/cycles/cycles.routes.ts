import { Routes } from '@angular/router';

import { SourcingStore } from '../sourcing/state/sourcing.store';
import { DryRun } from './pages/dry-run/dry-run';
import { CycleStore } from './state/cycle.store';

export const CYCLES_ROUTES: Routes = [
  {
    path: '',
    providers: [CycleStore, SourcingStore],
    children: [{ path: '', component: DryRun, title: 'DryRun · JobsFinder' }],
  },
];
