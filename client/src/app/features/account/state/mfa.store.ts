import { computed, inject } from '@angular/core';
import { tapResponse } from '@ngrx/operators';
import { patchState, signalStore, withComputed, withMethods, withState } from '@ngrx/signals';
import { rxMethod } from '@ngrx/signals/rxjs-interop';
import { Observable, exhaustMap, pipe, tap } from 'rxjs';

import { toAuthErrorMessage } from '../../../core/auth/auth.store';
import { MfaApi } from '../data/mfa.api';
import { MfaSetup, MfaStatus } from '../data/mfa.model';

interface MfaState {
  /** Null until the status has loaded. */
  enabled: boolean | null;
  /** The key being set up; cleared once MFA is on or the setup is cancelled. */
  setup: MfaSetup | null;
  /** True while the "turn off" code form is open. */
  disabling: boolean;
  busy: boolean;
  error: string | null;
  message: string | null;
}

const initialState: MfaState = {
  enabled: null,
  setup: null,
  disabling: false,
  busy: false,
  error: null,
  message: null,
};

export const MFA_ENABLED_MESSAGE =
  'Two-factor authentication is on. Signing in will now ask for a code.';
export const MFA_DISABLED_MESSAGE = 'Two-factor authentication is off.';

/** The signed-in user's two-factor settings (F1.1-AC6). Feature store: provided in account.routes.ts. */
export const MfaStore = signalStore(
  withState(initialState),
  withComputed(({ enabled }) => ({
    loaded: computed(() => enabled() !== null),
  })),
  withMethods((store, api = inject(MfaApi)) => {
    /** One request at a time: a double click must not send a code twice. */
    const call = <I, R>(
      request: (input: I) => Observable<R>,
      next: (result: R) => Partial<MfaState>,
    ) =>
      rxMethod<I>(
        pipe(
          tap(() => patchState(store, { busy: true, error: null, message: null })),
          exhaustMap((input) =>
            request(input).pipe(
              tapResponse({
                next: (result) => patchState(store, next(result)),
                error: (err) => patchState(store, { error: toAuthErrorMessage(err) }),
                finalize: () => patchState(store, { busy: false }),
              }),
            ),
          ),
        ),
      );

    return {
      load: call<void, MfaStatus>(
        () => api.status(),
        (status) => ({ enabled: status.enabled }),
      ),
      startSetup: call<void, MfaSetup>(
        () => api.setup(),
        (setup) => ({ setup }),
      ),
      enable: call<string, MfaStatus>(
        (code) => api.enable(code),
        (status) => ({
          enabled: status.enabled,
          setup: null,
          message: MFA_ENABLED_MESSAGE,
        }),
      ),
      disable: call<string, MfaStatus>(
        (code) => api.disable(code),
        (status) => ({
          enabled: status.enabled,
          disabling: false,
          message: MFA_DISABLED_MESSAGE,
        }),
      ),
      startDisable(): void {
        patchState(store, { disabling: true, error: null, message: null });
      },
      /** Leaves the setup or the "turn off" form without changing anything. */
      cancel(): void {
        patchState(store, { setup: null, disabling: false, error: null });
      },
    };
  }),
);
