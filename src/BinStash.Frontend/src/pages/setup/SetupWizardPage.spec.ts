import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { ApiError } from '@/lib/http'
import type { SetupStatus } from '@/lib/setup'

import SetupWizardPage from './SetupWizardPage.vue'

/**
 * The server owns the wizard's position and refuses to finish without an administrator. A refused
 * finish must not leave the wizard stuck on "Ready to finish": it shows the server's reason and
 * follows the server back to the administrator form. A refused admin step shows its reason too.
 */

const push = vi.fn()
const replace = vi.fn()
vi.mock('vue-router', () => ({ useRouter: () => ({ push, replace }) }))

const markSetupComplete = vi.fn()
vi.mock('@/router/guards', () => ({ markSetupComplete: () => markSetupComplete() }))

const api = vi.hoisted(() => ({
  status: vi.fn(),
  finish: vi.fn(),
  createAdmin: vi.fn(),
  chunkStoreTypes: vi.fn(),
}))
vi.mock('@/lib/setup', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/lib/setup')>()
  return { ...original, setupApi: { ...original.setupApi, ...api } }
})

function status(currentStep: SetupStatus['currentStep'], tenancyMode = 'Multi'): SetupStatus {
  return {
    isInitialized: false,
    currentStep,
    data: {
      tenancyMode,
      chunkStores: [],
      storageClasses: [],
      storageClassDefaultMappings: [],
      tenants: [],
      instanceAdmins: [],
      tenantAdmins: [],
    },
  }
}

describe('SetupWizardPage', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('shows why finishing was refused and returns to the administrator form', async () => {
    api.status.mockResolvedValueOnce(status('Review')).mockResolvedValueOnce(status('InstanceAdmin'))
    api.finish.mockRejectedValueOnce(
      new ApiError('No instance administrator exists. Create the administrator account before finishing setup.', 400),
    )

    const wrapper = mount(SetupWizardPage)
    await flushPromises()

    const finishButton = wrapper.findAll('button').find((b) => b.text().includes('Finish setup'))
    expect(finishButton).toBeDefined()
    await finishButton!.trigger('click')
    await flushPromises()

    expect(markSetupComplete).not.toHaveBeenCalled()
    expect(push).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('No instance administrator exists')
    expect(wrapper.find('#admin-email').exists()).toBe(true)
  })

  it('shows the reason a refused administrator step gives', async () => {
    api.status.mockResolvedValue(status('InstanceAdmin'))
    api.createAdmin.mockRejectedValueOnce(new ApiError('Passwords must have at least one digit.', 400))

    const wrapper = mount(SetupWizardPage)
    await flushPromises()

    await wrapper.find('#admin-email').setValue('admin@example.test')
    await wrapper.find('#admin-password').setValue('weak')
    await wrapper.find('form').trigger('submit')
    await flushPromises()

    expect(api.createAdmin).toHaveBeenCalledWith(
      expect.objectContaining({ isInstanceAdmin: true, isTenantAdmin: false, email: 'admin@example.test' }),
    )
    expect(wrapper.text()).toContain('Passwords must have at least one digit.')
    expect(wrapper.find('#admin-email').exists()).toBe(true)
  })

  it('collects a missing workspace administrator with the same form', async () => {
    api.status.mockResolvedValue(status('TenantAdmin', 'Single'))

    const wrapper = mount(SetupWizardPage)
    await flushPromises()

    expect(wrapper.find('#admin-email').exists()).toBe(true)
  })
})
