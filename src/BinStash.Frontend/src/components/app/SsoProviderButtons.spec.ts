import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'

import SsoProviderButtons from './SsoProviderButtons.vue'

describe('SsoProviderButtons', () => {
  it('renders nothing without providers', () => {
    const wrapper = mount(SsoProviderButtons, { props: { providers: [] } })
    expect(wrapper.find('[data-testid="sso-providers"]').exists()).toBe(false)
  })

  it('renders one link per provider that starts the server-side login', () => {
    const wrapper = mount(SsoProviderButtons, {
      props: {
        providers: [
          { key: 'keycloak', displayName: 'Keycloak' },
          { key: 'entra', displayName: 'Microsoft' },
        ],
        returnUrl: '/t/abc',
      },
    })

    const links = wrapper.findAll('a')
    expect(links).toHaveLength(2)
    expect(links[0]!.text()).toContain('Sign in with Keycloak')
    expect(links[0]!.attributes('href')).toBe('/api/auth/sso/keycloak/login?returnUrl=%2Ft%2Fabc')
    expect(links[1]!.attributes('href')).toBe('/api/auth/sso/entra/login?returnUrl=%2Ft%2Fabc')
  })

  it('does not forward an off-site return url', () => {
    const wrapper = mount(SsoProviderButtons, {
      props: { providers: [{ key: 'keycloak', displayName: 'Keycloak' }], returnUrl: '//evil.example' },
    })
    expect(wrapper.find('a').attributes('href')).toBe('/api/auth/sso/keycloak/login')
  })
})
