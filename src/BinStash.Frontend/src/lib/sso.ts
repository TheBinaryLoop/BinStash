/**
 * Single sign-on helpers for the login page. The OpenID Connect flow itself runs entirely on the
 * server; the SPA only navigates to its start URL and reads the error code it may come back with.
 */

import { apiJson } from '@/lib/http'

export interface SsoProvider {
  key: string
  displayName: string
}

export interface SsoProviders {
  providers: SsoProvider[]
  /** True when password sign-in only works for instance admins (break-glass). */
  passwordLoginDisabledForNonAdmins: boolean
}

export async function fetchSsoProviders(): Promise<SsoProviders> {
  try {
    return await apiJson<SsoProviders>('/api/auth/sso/providers')
  } catch {
    // SSO is optional; a failure here must never take the password form down with it.
    return { providers: [], passwordLoginDisabledForNonAdmins: false }
  }
}

/**
 * Same-origin path only. Anything that a browser would treat as another origin
 * (`//host`, `/\host`, an absolute URL) falls back to the default.
 */
export function safeReturnUrl(value: unknown): string | null {
  if (typeof value !== 'string' || value.length === 0) return null
  if (!value.startsWith('/')) return null
  if (value.startsWith('//') || value.startsWith('/\\')) return null
  if (value.includes('://')) return null
  return value
}

/** Full-page navigation target that starts the server-side login for a provider. */
export function ssoLoginUrl(providerKey: string, returnUrl?: string | null): string {
  const base = `/api/auth/sso/${encodeURIComponent(providerKey)}/login`
  const safe = safeReturnUrl(returnUrl)
  return safe ? `${base}?returnUrl=${encodeURIComponent(safe)}` : base
}

/**
 * The server redirects back with a fixed error code, never IdP-supplied text, so this
 * map is the only thing ever rendered.
 */
const ssoErrorMessages: Record<string, string> = {
  access_denied: 'Sign-in was cancelled at the identity provider.',
  expired: 'The single sign-on attempt expired. Please try again.',
  unknown_provider: 'That sign-in provider is not available.',
  missing_email: 'Your identity provider did not share an email address, so no account could be matched.',
  email_not_verified:
    'Your identity provider did not confirm that your email address is verified, so it cannot be used to sign in here.',
  email_domain_not_allowed: 'Accounts from your email domain are not allowed on this instance.',
  provisioning_disabled: 'There is no BinStash account for you yet. Ask an administrator to create one.',
  unconfirmed_local_account:
    'An unconfirmed account with your email address already exists. Confirm it from your inbox first, or ask an administrator.',
  privileged_account:
    'Your account cannot be linked to single sign-on automatically. Sign in with your password, or ask an administrator.',
  account_disabled: 'Your account is disabled.',
  locked_out: 'Your account is temporarily locked. Try again later.',
  not_allowed: 'Your account is not allowed to sign in.',
  failed: 'Single sign-on failed. Please try again.',
}

export function ssoErrorMessage(code: unknown): string | null {
  if (typeof code !== 'string' || code.length === 0) return null
  return ssoErrorMessages[code] ?? ssoErrorMessages.failed!
}
