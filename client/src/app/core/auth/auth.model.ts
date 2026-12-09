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
