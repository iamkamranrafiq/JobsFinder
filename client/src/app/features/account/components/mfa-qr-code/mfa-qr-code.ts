import { ChangeDetectionStrategy, Component, effect, input, signal } from '@angular/core';
import { toDataURL } from 'qrcode';

/**
 * The otpauth:// URI as a QR code for an authenticator app (F1.1-AC6). Drawn in the browser: the URI holds the
 * secret key, so it is never sent to a QR service.
 */
@Component({
  selector: 'app-mfa-qr-code',
  template: `
    @if (image(); as src) {
      <img
        [src]="src"
        width="192"
        height="192"
        alt="QR code to add JobsFinder to your authenticator app"
        data-testid="mfa-qr-code"
      />
    }
  `,
  styleUrl: './mfa-qr-code.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MfaQrCode {
  readonly uri = input.required<string>();

  protected readonly image = signal<string | null>(null);

  constructor() {
    effect(() => {
      const uri = this.uri();
      this.image.set(null);
      toDataURL(uri, { margin: 2, width: 192, errorCorrectionLevel: 'M' }).then(
        (url) => {
          if (this.uri() === uri) {
            this.image.set(url);
          }
        },
        // The key is also shown as text, so a failed drawing only costs the convenience of scanning.
        () => this.image.set(null),
      );
    });
  }
}
