import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Observable, of, throwError } from 'rxjs';

import { MfaApi } from '../data/mfa.api';
import { MfaSetup, MfaStatus, formatSharedKey } from '../data/mfa.model';
import { MFA_DISABLED_MESSAGE, MFA_ENABLED_MESSAGE, MfaStore } from './mfa.store';

const SETUP: MfaSetup = {
  sharedKey: 'JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP',
  authenticatorUri: 'otpauth://totp/JobsFinder:ada%40example.com?secret=JBSWY3DPEHPK3PXP',
};

type Fake = Partial<{
  status: () => Observable<MfaStatus>;
  setup: () => Observable<MfaSetup>;
  enable: (code: string) => Observable<MfaStatus>;
  disable: (code: string) => Observable<MfaStatus>;
}>;

function setup(api: Fake = {}) {
  TestBed.configureTestingModule({
    providers: [
      MfaStore,
      {
        provide: MfaApi,
        useValue: {
          status: api.status ?? (() => of({ enabled: false })),
          setup: api.setup ?? (() => of(SETUP)),
          enable: api.enable ?? (() => of({ enabled: true })),
          disable: api.disable ?? (() => of({ enabled: false })),
        },
      },
    ],
  });
  return TestBed.inject(MfaStore);
}

const codeRejected = () =>
  throwError(
    () =>
      new HttpErrorResponse({
        status: 400,
        error: {
          title: 'One or more validation errors occurred.',
          errors: { Code: ['The verification code is incorrect.'] },
        },
      }),
  );

describe('MfaStore (F1.1-AC6)', () => {
  it('F1.1-AC6 loads whether MFA is on', () => {
    const store = setup({ status: () => of({ enabled: true }) });

    expect(store.loaded()).toBe(false);
    store.load();

    expect(store.loaded()).toBe(true);
    expect(store.enabled()).toBe(true);
  });

  it('F1.1-AC6 setup shows the new key, and a right code turns MFA on and forgets the key', () => {
    const codes: string[] = [];
    const store = setup({
      enable: (code) => {
        codes.push(code);
        return of({ enabled: true });
      },
    });
    store.load();

    store.startSetup();
    expect(store.setup()).toEqual(SETUP);

    store.enable('123456');

    expect(codes).toEqual(['123456']);
    expect(store.enabled()).toBe(true);
    expect(store.setup()).toBeNull();
    expect(store.message()).toBe(MFA_ENABLED_MESSAGE);
    expect(store.busy()).toBe(false);
  });

  it('F1.1-AC6 a wrong code when turning on shows the field reason and keeps the setup', () => {
    const store = setup({ enable: codeRejected });
    store.load();
    store.startSetup();

    store.enable('000000');

    expect(store.error()).toBe('The verification code is incorrect.');
    expect(store.enabled()).toBe(false);
    expect(store.setup()).toEqual(SETUP);
  });

  it('F1.1-AC6 turning off needs a code; a right one turns MFA off', () => {
    const store = setup({ status: () => of({ enabled: true }) });
    store.load();

    store.startDisable();
    expect(store.disabling()).toBe(true);
    store.disable('654321');

    expect(store.enabled()).toBe(false);
    expect(store.disabling()).toBe(false);
    expect(store.message()).toBe(MFA_DISABLED_MESSAGE);
  });

  it('F1.1-AC6 a wrong code when turning off keeps MFA on', () => {
    const store = setup({ status: () => of({ enabled: true }), disable: codeRejected });
    store.load();
    store.startDisable();

    store.disable('000000');

    expect(store.enabled()).toBe(true);
    expect(store.disabling()).toBe(true);
    expect(store.error()).toBe('The verification code is incorrect.');
  });

  it('F1.1-AC6 cancel leaves the setup without turning anything on', () => {
    const store = setup();
    store.load();
    store.startSetup();

    store.cancel();

    expect(store.setup()).toBeNull();
    expect(store.enabled()).toBe(false);
  });

  it('formats the key in groups of four', () => {
    expect(formatSharedKey('ABCDEFGHIJ')).toBe('ABCD EFGH IJ');
  });
});
