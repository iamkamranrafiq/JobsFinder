import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { MatCardModule } from '@angular/material/card';
import { RouterLink } from '@angular/router';

import { Credentials } from '../../../../core/auth/auth.model';
import { AuthStore } from '../../../../core/auth/auth.store';
import { TotpCodeForm } from '../../../../shared/totp-code-form/totp-code-form';
import { CredentialsForm } from '../../components/credentials-form/credentials-form';

@Component({
  selector: 'app-login',
  imports: [MatCardModule, RouterLink, CredentialsForm, TotpCodeForm],
  templateUrl: './login.html',
  styleUrl: '../auth-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Login {
  /** Query parameter set by the auth guard. */
  readonly returnUrl = input<string>();

  protected readonly store = inject(AuthStore);

  constructor() {
    this.store.clearError();
    // A challenge left from an earlier visit is not resumed: the sign-in starts with the password.
    this.store.cancelMfa();
  }

  protected onSubmit(credentials: Credentials): void {
    this.store.login({ ...credentials, returnUrl: this.returnUrl() });
  }

  /** F1.1-AC6: the code step of an MFA sign-in. */
  protected onCode(code: string): void {
    this.store.verifyMfa({ code, returnUrl: this.returnUrl() });
  }
}
