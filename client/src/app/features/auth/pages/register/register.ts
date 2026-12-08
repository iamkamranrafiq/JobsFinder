import { ChangeDetectionStrategy, Component, inject, input } from '@angular/core';
import { MatCardModule } from '@angular/material/card';
import { RouterLink } from '@angular/router';

import { Credentials } from '../../../../core/auth/auth.model';
import { AuthStore } from '../../../../core/auth/auth.store';
import { CredentialsForm } from '../../components/credentials-form/credentials-form';

/** F1.1-AC1: create an account; the user is signed in straight away. */
@Component({
  selector: 'app-register',
  imports: [MatCardModule, RouterLink, CredentialsForm],
  templateUrl: './register.html',
  styleUrl: '../auth-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Register {
  readonly returnUrl = input<string>();

  protected readonly store = inject(AuthStore);

  constructor() {
    this.store.clearError();
  }

  protected onSubmit(credentials: Credentials): void {
    this.store.register({ ...credentials, returnUrl: this.returnUrl() });
  }
}
