import { ChangeDetectionStrategy, Component, inject, input, output } from '@angular/core';
import { NonNullableFormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { ErrorStateMatcher } from '@angular/material/core';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatProgressBarModule } from '@angular/material/progress-bar';

import { TOTP_CODE_LENGTH } from '../../core/auth/auth.model';
import { DirtyOrTouchedErrorStateMatcher } from '../forms/dirty-or-touched-error-state-matcher';

/** Spaces and dashes that apps and users put in the middle of a code. */
export function normaliseTotpCode(value: string): string {
  return value.replace(/[\s-]/g, '');
}

const CODE_PATTERN = new RegExp(`^\\d{${TOTP_CODE_LENGTH}}$`);

/**
 * One 6-digit TOTP code field (F1.1-AC6), used for the sign-in code step and for turning MFA on or off.
 * Presentational: it only emits the normalised code.
 */
@Component({
  selector: 'app-totp-code-form',
  imports: [
    ReactiveFormsModule,
    MatButtonModule,
    MatFormFieldModule,
    MatInputModule,
    MatProgressBarModule,
  ],
  templateUrl: './totp-code-form.html',
  styleUrl: './totp-code-form.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [{ provide: ErrorStateMatcher, useClass: DirtyOrTouchedErrorStateMatcher }],
})
export class TotpCodeForm {
  readonly submitLabel = input.required<string>();
  /** Shown as a low-emphasis second button when set. */
  readonly cancelLabel = input<string | null>(null);
  readonly pendingLabel = input('Checking the code');
  readonly pending = input(false);
  readonly error = input<string | null>(null);
  readonly submitted = output<string>();
  readonly cancelled = output<void>();

  protected readonly codeLength = TOTP_CODE_LENGTH;

  protected readonly form = inject(NonNullableFormBuilder).group({
    code: [
      '',
      [
        Validators.required,
        (control: { value: string }) =>
          CODE_PATTERN.test(normaliseTotpCode(control.value ?? '')) ? null : { format: true },
      ],
    ],
  });

  protected onSubmit(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    this.submitted.emit(normaliseTotpCode(this.form.getRawValue().code));
  }

  /** Clears the field, e.g. after a code was used. */
  reset(): void {
    this.form.reset();
  }
}
