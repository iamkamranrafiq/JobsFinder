import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { MatCardModule } from '@angular/material/card';
import { MatProgressBarModule } from '@angular/material/progress-bar';

import { TotpCodeForm } from '../../../../shared/totp-code-form/totp-code-form';
import { MfaQrCode } from '../../components/mfa-qr-code/mfa-qr-code';
import { formatSharedKey } from '../../data/mfa.model';
import { MfaStore } from '../../state/mfa.store';

/** Two-factor authentication settings (F1.1-AC6): set up, turn on with a code, turn off with a code. */
@Component({
  selector: 'app-security',
  imports: [MatButtonModule, MatCardModule, MatProgressBarModule, MfaQrCode, TotpCodeForm],
  templateUrl: './security.html',
  styleUrl: './security.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Security {
  protected readonly store = inject(MfaStore);
  protected readonly formatSharedKey = formatSharedKey;

  constructor() {
    this.store.load();
  }
}
