/** Mirrors MfaStatusDto (Application/Auth/MfaDtos.cs). */
export interface MfaStatus {
  enabled: boolean;
}

/**
 * Mirrors MfaSetupDto: a new authenticator key while MFA is still off (F1.1-AC6). `sharedKey` is base32 for typing
 * into an app; `authenticatorUri` is the otpauth:// URI the QR code encodes. Both are secrets: never log or store them.
 */
export interface MfaSetup {
  sharedKey: string;
  authenticatorUri: string;
}

/** The key in groups of four, as authenticator apps show it. */
export function formatSharedKey(key: string): string {
  return (key.match(/.{1,4}/g) ?? []).join(' ');
}
