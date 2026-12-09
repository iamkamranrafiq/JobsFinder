/** Mirrors AuthUserDto (Application/Auth/AuthDtos.cs). */
export interface AuthUser {
  id: string;
  tenantId: string;
  email: string;
}

/** Mirrors AuthResultDto: what register and login return (F1.1-AC1). */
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

/** Where the session is kept between page loads. */
export const SESSION_STORAGE_KEY = 'jobsfinder.session';
