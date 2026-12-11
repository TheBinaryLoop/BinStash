import { mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import ResetUserPasswordDialog from './ResetUserPasswordDialog.vue'

/**
 * Resetting someone else's password ends their existing sessions, so the dialog has to say so before
 * the admin commits, send the target's id rather than anything ambient, and show a generated
 * password exactly once.
 */

const mutate = vi.fn()
const toastError = vi.fn()
const toastSuccess = vi.fn()

vi.mock('@/composables/useGraphql', () => ({
  useMutation: () => ({ mutate, loading: ref(false), error: ref(undefined) }),
}))

vi.mock('vue-sonner', () => ({
  toast: {
    success: (...args: unknown[]) => toastSuccess(...args),
    error: (...args: unknown[]) => toastError(...args),
  },
}))

const passthrough = (tag = 'div') =>
  defineComponent({ setup: (_p, { slots }) => () => h(tag, slots.default?.()) })

const SwitchStub = defineComponent({
  props: { modelValue: Boolean, disabled: Boolean },
  emits: ['update:modelValue'],
  setup(props, { emit }) {
    return () =>
      h('button', {
        type: 'button',
        'data-testid': 'generate-switch',
        onClick: () => emit('update:modelValue', !props.modelValue),
      })
  },
})

const stubs = {
  Dialog: passthrough(),
  DialogContent: passthrough(),
  DialogHeader: passthrough(),
  DialogTitle: passthrough(),
  DialogDescription: passthrough(),
  DialogFooter: passthrough(),
  Switch: SwitchStub,
}

function mountDialog() {
  return mount(ResetUserPasswordDialog, {
    props: { open: true, userId: 'user-7', email: 'pilot@example.test' },
    global: { stubs },
  })
}

describe('ResetUserPasswordDialog', () => {
  beforeEach(() => {
    mutate.mockReset()
    toastError.mockReset()
    toastSuccess.mockReset()
  })

  it('warns that existing sessions end before anything is sent', () => {
    const wrapper = mountDialog()

    expect(wrapper.text()).toContain('can no longer be')
    expect(wrapper.text()).toContain('renewed')
    expect(mutate).not.toHaveBeenCalled()
  })

  it('generates by default and reveals the password for the target account', async () => {
    mutate.mockResolvedValue({
      resetUserPassword: { user: { id: 'user-7' }, generatedPassword: 'Gen-Pass-456!' },
    })
    const wrapper = mountDialog()

    await wrapper.get('form').trigger('submit')

    expect(mutate).toHaveBeenCalledWith({ input: { userId: 'user-7', newPassword: null } })
    expect(wrapper.get('[data-testid="one-time-password"]').text()).toBe('Gen-Pass-456!')
    expect(wrapper.emitted('update:open')).toBeUndefined()
  })

  it('sends a typed password and closes', async () => {
    mutate.mockResolvedValue({ resetUserPassword: { user: { id: 'user-7' }, generatedPassword: null } })
    const wrapper = mountDialog()

    await wrapper.get('[data-testid="generate-switch"]').trigger('click')
    await wrapper.get('#reset-password').setValue('Chosen-Passw0rd!')
    await wrapper.get('form').trigger('submit')

    expect(mutate).toHaveBeenCalledWith({
      input: { userId: 'user-7', newPassword: 'Chosen-Passw0rd!' },
    })
    expect(wrapper.emitted('update:open')).toEqual([[false]])
  })

  it('does not submit with generation off and no password typed', async () => {
    const wrapper = mountDialog()

    await wrapper.get('[data-testid="generate-switch"]').trigger('click')
    await wrapper.get('form').trigger('submit')

    expect(mutate).not.toHaveBeenCalled()
  })

  it('surfaces a refusal and stays open', async () => {
    mutate.mockRejectedValue({ errors: [{ message: 'Passwords must be at least 6 characters.' }] })
    const wrapper = mountDialog()

    await wrapper.get('form').trigger('submit')

    expect(toastError).toHaveBeenCalledWith('Passwords must be at least 6 characters.')
    expect(wrapper.emitted('update:open')).toBeUndefined()
  })
})
