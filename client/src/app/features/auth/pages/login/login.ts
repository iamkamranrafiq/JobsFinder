import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { MatCardModule } from '@angular/material/card';
import { RouterLink } from '@angular/router';

import { Credentials } from '../../../../core/auth/auth.model';
import { AuthStore } from '../../../../core/auth/auth.store';
import { CredentialsForm } from '../../components/credentials-form/credentials-form';

@Component({
  selector: 'app-login',
  imports: [MatCardModule, RouterLink, CredentialsForm],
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
  }

  protected onSubmit(credentials: Credentials): void {
    this.store.login({ ...credentials, returnUrl: this.returnUrl() });
  }
}
