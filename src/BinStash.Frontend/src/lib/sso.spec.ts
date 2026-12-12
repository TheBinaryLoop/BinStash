import { describe, expect, it } from 'vitest'

import { safeReturnUrl, ssoErrorMessage, ssoLoginUrl } from './sso'

describe('safeReturnUrl', () => {
  it('keeps same-origin paths', () => {
    expect(safeReturnUrl('/t/abc/repositories?x=1')).toBe('/t/abc/repositories?x=1')
  })

  it.each(['//evil.example', '/\\evil.example', 'https://evil.example', 'evil', '', 42, null])(
    'rejects %s',
    (value) => {
      expect(safeReturnUrl(value)).toBeNull()
    },
  )
})

describe('ssoLoginUrl', () => {
  it('points at the provider login endpoint and carries a safe return url', () => {
    expect(ssoLoginUrl('keycloak', '/workspaces')).toBe(
      '/api/auth/sso/keycloak/login?returnUrl=%2Fworkspaces',
    )
  })

  it('drops an unsafe return url', () => {
    expect(ssoLoginUrl('keycloak', '//evil.example')).toBe('/api/auth/sso/keycloak/login')
  })
})

describe('ssoErrorMessage', () => {
  it('maps known codes', () => {
    expect(ssoErrorMessage('email_not_verified')).toMatch(/verified/)
  })

  it('never renders an unknown code verbatim', () => {
    expect(ssoErrorMessage('<script>alert(1)</script>')).toBe(ssoErrorMessage('failed'))
  })

  it('returns null without a code', () => {
    expect(ssoErrorMessage(undefined)).toBeNull()
  })
})
