import { flushPromises, mount } from '@vue/test-utils'
import { computed, nextTick, ref } from 'vue'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import SsoSettingsPanel from './SsoSettingsPanel.vue'

/**
 * GraphQL is mocked at the composable boundary; these tests cover what the panel promises an
 * admin: a pending restart is visible, the risky "trust email" switch is called out, values
 * pinned by the environment are not editable, and a stored secret is never resubmitted in clear.
 */

const provider = (over: Record<string, unknown> = {}) => ({
  key: 'keycloak',
  enabled: true,
  displayName: 'Keycloak',
  authority: 'https://idp.example/realms/corp',
  clientId: 'binstash',
  clientSecret: '****',
  scopes: 'openid profile email',
  requireHttpsMetadata: true,
  getClaimsFromUserInfoEndpoint: true,
  emailClaim: 'email',
  emailVerifiedClaim: 'email_verified',
  givenNameClaim: 'given_name',
  familyNameClaim: 'family_name',
  nameClaim: 'name',
  trustEmailWithoutVerifiedClaim: false,
  autoProvision: true,
  defaultTenantId: null,
  allowedEmailDomains: null,
  active: true,
  pendingRestart: false,
  callbackUrl: 'https://binstash.example/api/auth/sso/keycloak/callback',
  overriddenFields: [] as string[],
  ...over,
})

const config = ref<Record<string, unknown>>({})
const mutate = vi.fn()

vi.mock('@/composables/useGraphql', () => ({
  useQuery: () => ({
    // Reactive, so a test can deliver the query result after mount like Apollo does.
    result: computed(() => (config.value.providers ? { ssoConfig: config.value } : undefined)),
    loading: ref(false),
    error: ref(undefined),
    refetch: vi.fn(),
    fetchMore: vi.fn(),
  }),
  useMutation: () => ({ mutate, loading: ref(false), error: ref(undefined) }),
}))

vi.mock('vue-sonner', () => ({ toast: { success: vi.fn(), error: vi.fn() } }))

function render(providers = [provider()], pendingRestart = false) {
  config.value = {
    disablePasswordLoginForNonAdmins: false,
    pendingRestart,
    overriddenKeys: [],
    providers,
  }
  return mount(SsoSettingsPanel)
}

describe('SsoSettingsPanel', () => {
  beforeEach(() => {
    mutate.mockReset()
    mutate.mockResolvedValue({})
  })

  it('shows the redirect URI to register at the IdP', () => {
    const wrapper = render()
    expect(wrapper.find('[data-testid="sso-callback"]').text()).toBe(
      'https://binstash.example/api/auth/sso/keycloak/callback',
    )
  })

  it('announces a pending restart', () => {
    expect(render([provider()], true).find('[data-testid="sso-restart-banner"]').exists()).toBe(true)
    expect(render([provider()], false).find('[data-testid="sso-restart-banner"]').exists()).toBe(false)
  })

  it('warns when trusting email without email_verified', () => {
    expect(render([provider()]).find('[data-testid="sso-trust-warning"]').exists()).toBe(false)
    expect(
      render([provider({ trustEmailWithoutVerifiedClaim: true })])
        .find('[data-testid="sso-trust-warning"]')
        .exists(),
    ).toBe(true)
  })

  it('makes environment-pinned fields read-only and leaves them out of the save', async () => {
    const wrapper = render([provider({ overriddenFields: ['ClientSecret', 'Authority'] })])

    expect(wrapper.find('#sso-authority').attributes('disabled')).toBeDefined()
    expect(wrapper.find('#sso-secret').attributes('disabled')).toBeDefined()
    expect(wrapper.find('#sso-client').attributes('disabled')).toBeUndefined()

    await wrapper.find('form').trigger('submit')
    await flushPromises()

    const input = mutate.mock.calls[0]![0].input
    expect(input.key).toBe('keycloak')
    expect(input).not.toHaveProperty('authority')
    expect(input).not.toHaveProperty('clientSecret')
    expect(input.clientId).toBe('binstash')
  })

  it('round-trips the secret mask instead of a real value', async () => {
    const wrapper = render()
    await wrapper.find('form').trigger('submit')
    await flushPromises()

    expect(mutate.mock.calls[0]![0].input.clientSecret).toBe('****')
  })

  it('selects the first provider once the query result arrives after mount', async () => {
    config.value = {}
    const wrapper = mount(SsoSettingsPanel)
    expect((wrapper.find('#sso-key').element as HTMLInputElement).value).toBe('')

    config.value = { disablePasswordLoginForNonAdmins: false, pendingRestart: false, overriddenKeys: [], providers: [provider()] }
    await nextTick()

    const key = wrapper.find('#sso-key')
    expect((key.element as HTMLInputElement).value).toBe('keycloak')
    expect(key.attributes('disabled')).toBeDefined()
  })

  it('starts with an empty, editable key when no provider exists', () => {
    const wrapper = render([])
    const key = wrapper.find('#sso-key')
    expect((key.element as HTMLInputElement).value).toBe('')
    expect(key.attributes('disabled')).toBeUndefined()
  })
})
