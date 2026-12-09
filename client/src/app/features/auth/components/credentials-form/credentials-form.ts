import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { NonNullableFormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { ErrorStateMatcher } from '@angular/material/core';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatProgressBarModule } from '@angular/material/progress-bar';

import { Credentials, PASSWORD_MIN_LENGTH } from '../../../../core/auth/auth.model';
import { DirtyOrTouchedErrorStateMatcher } from '../../../../shared/forms/dirty-or-touched-error-state-matcher';

/** Email + password form shared by the sign-in and register pages. Presentational: it only emits. */
@Component({
  selector: 'app-credentials-form',
  imports: [
    ReactiveFormsModule,
    MatButtonModule,
    MatFormFieldModule,
    MatInputModule,
    MatProgressBarModule,
  ],
  templateUrl: './credentials-form.html',
  styleUrl: './credentials-form.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [{ provide: ErrorStateMatcher, useClass: DirtyOrTouchedErrorStateMatcher }],
})
export class CredentialsForm {
  /** `register` also checks the password length before sending (F1.1-BR1). */
  readonly mode = input.required<'login' | 'register'>();
  readonly submitLabel = input.required<string>();
  readonly pending = input(false);
  readonly error = input<string | null>(null);
  readonly submitted = output<Credentials>();

  protected readonly minLength = PASSWORD_MIN_LENGTH;
  protected readonly passwordAutocomplete = computed(() =>
    this.mode() === 'register' ? 'new-password' : 'current-password',
  );

  protected readonly form = inject(NonNullableFormBuilder).group({
    email: ['', [Validators.required, Validators.email]],
    password: ['', [Validators.required]],
  });

  protected onSubmit(): void {
    const password = this.form.controls.password;
    password.setValidators(
      this.mode() === 'register'
        ? [Validators.required, Validators.minLength(PASSWORD_MIN_LENGTH)]
        : [Validators.required],
    );
    password.updateValueAndValidity();

    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const { email, password: value } = this.form.getRawValue();
    this.submitted.emit({ email: email.trim(), password: value });
  }
}
