/** Mirrors AuthUserDto (Application/Auth/AuthDtos.cs). */
export interface AuthUser {
  id: string;
  tenantId: string;
  email: string;
}

/**
 * Mirrors AuthResultDto: what register, login and refresh return (F1.1-AC1, F1.1-AC4). The refresh token is never
 * in the body: the API keeps it in an httpOnly cookie that scripts cannot read.
 */
export interface AuthResult {
  accessToken: string;
  /** ISO 8601; the access token is refused after this (15 min, D16). */
  expiresAt: string;
  user: AuthUser;
}

/**
 * Mirrors MfaChallengeDto: POST /api/auth/login answers 202 with this when the account has MFA on (F1.1-AC6).
 * The token goes back to POST /api/auth/mfa/verify with a TOTP code; no session exists until then.
 */
export interface MfaChallenge {
  mfaToken: string;
  /** ISO 8601; after this the user has to enter the password again. */
  expiresAt: string;
}

/** What POST /api/auth/login returns: a session (200), or a challenge for the TOTP code (202, F1.1-AC6). */
export type LoginResponse = AuthResult | MfaChallenge;

export function isMfaChallenge(response: LoginResponse): response is MfaChallenge {
  return 'mfaToken' in response && typeof response.mfaToken === 'string';
}

/** A TOTP code has 6 digits (AuthLimits.TotpDigits). */
export const TOTP_CODE_LENGTH = 6;

/** Body of POST /api/auth/register and /api/auth/login. */
export interface Credentials {
  email: string;
  password: string;
}

/** Mirrors AuthLimits.PasswordMinLength (F1.1-BR1). The API stays authoritative. */
export const PASSWORD_MIN_LENGTH = 10;

/**
 * Where the session is kept between page loads: the 15-min access token and the user. An expired session is
 * kept as the hint that a refresh may restore it.
 */
export const SESSION_STORAGE_KEY = 'jobsfinder.session';

/** Required on POST /api/auth/refresh (anti-CSRF for the refresh cookie; RefreshTokenCookie.cs). */
export const CLIENT_HEADER = { name: 'X-JobsFinder-Client', value: 'web' } as const;
