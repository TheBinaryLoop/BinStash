import { mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import CreateUserDialog from './CreateUserDialog.vue'

/**
 * The dialog is the only way to put a person onto an instance with no working mail, and it is
 * the only place a generated password is ever visible. The rules worth pinning down: it sends
 * exactly what the admin chose (typed vs generated password), it shows a generated password
 * instead of closing, and it forgets that password when it closes.
 *
 * GraphQL is mocked at the composable boundary; the reka-ui primitives that render through a
 * portal or need real pointer events are stubbed.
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
  props: { modelValue: Boolean, disabled: Boolean, id: { type: String, default: undefined } },
  emits: ['update:modelValue'],
  setup(props, { emit }) {
    return () =>
      h('button', {
        type: 'button',
        'data-testid': `switch-${props.id}`,
        'aria-checked': String(props.modelValue),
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
  return mount(CreateUserDialog, { props: { open: true }, global: { stubs } })
}

async function fillRequired(wrapper: ReturnType<typeof mountDialog>) {
  await wrapper.get('#create-user-email').setValue(' pilot@example.test ')
  await wrapper.get('#create-user-first').setValue('Pia')
  await wrapper.get('#create-user-last').setValue('Pilot')
}

function submitButton(wrapper: ReturnType<typeof mountDialog>) {
  return wrapper.findAll('button').find((b) => b.text() === 'Create user')!
}

const createdUser = {
  id: 'user-1',
  email: 'pilot@example.test',
  firstName: 'Pia',
  middleName: null,
  lastName: 'Pilot',
  isEmailVerified: true,
  isOnboardingCompleted: true,
}

describe('CreateUserDialog', () => {
  beforeEach(() => {
    mutate.mockReset()
    toastError.mockReset()
    toastSuccess.mockReset()
  })

  it('cannot be submitted until email and both names are filled in', async () => {
    const wrapper = mountDialog()
    expect(submitButton(wrapper).attributes('disabled')).toBeDefined()

    await fillRequired(wrapper)

    expect(submitButton(wrapper).attributes('disabled')).toBeUndefined()
  })

  it('asks the server to generate a password by default and shows it instead of closing', async () => {
    mutate.mockResolvedValue({ createUser: { user: createdUser, generatedPassword: 'Gen-Pass-123!' } })
    const wrapper = mountDialog()
    await fillRequired(wrapper)

    await wrapper.get('form').trigger('submit')

    expect(mutate).toHaveBeenCalledWith({
      input: {
        email: 'pilot@example.test',
        firstName: 'Pia',
        middleName: null,
        lastName: 'Pilot',
        password: null,
      },
    })
    expect(wrapper.get('[data-testid="one-time-password"]').text()).toBe('Gen-Pass-123!')
    expect(wrapper.text()).toContain('shown only once')
    expect(wrapper.emitted('update:open')).toBeUndefined()
    expect(wrapper.emitted('created')).toEqual([['user-1']])
  })

  it('sends a typed password and closes, since there is nothing to reveal', async () => {
    mutate.mockResolvedValue({ createUser: { user: createdUser, generatedPassword: null } })
    const wrapper = mountDialog()
    await fillRequired(wrapper)

    await wrapper.get('[data-testid="switch-create-user-generate"]').trigger('click')
    // A typed password is required once generation is off.
    expect(submitButton(wrapper).attributes('disabled')).toBeDefined()
    await wrapper.get('#create-user-password').setValue('Chosen-Passw0rd!')

    await wrapper.get('form').trigger('submit')

    expect(mutate.mock.calls[0]![0].input.password).toBe('Chosen-Passw0rd!')
    expect(wrapper.find('[data-testid="one-time-password"]').exists()).toBe(false)
    expect(wrapper.emitted('update:open')).toEqual([[false]])
  })

  it('forgets a generated password when the dialog closes', async () => {
    mutate.mockResolvedValue({ createUser: { user: createdUser, generatedPassword: 'Gen-Pass-123!' } })
    const wrapper = mountDialog()
    await fillRequired(wrapper)
    await wrapper.get('form').trigger('submit')
    expect(wrapper.find('[data-testid="one-time-password"]').exists()).toBe(true)

    await wrapper.setProps({ open: false })
    await wrapper.setProps({ open: true })

    expect(wrapper.find('[data-testid="one-time-password"]').exists()).toBe(false)
    expect((wrapper.get('#create-user-email').element as HTMLInputElement).value).toBe('')
  })

  it('keeps the form open and shows the server message when creation is refused', async () => {
    mutate.mockRejectedValue({ errors: [{ message: 'An account with this email address already exists.' }] })
    const wrapper = mountDialog()
    await fillRequired(wrapper)

    await wrapper.get('form').trigger('submit')

    expect(toastError).toHaveBeenCalledWith('An account with this email address already exists.')
    expect(wrapper.emitted('update:open')).toBeUndefined()
    expect(wrapper.emitted('created')).toBeUndefined()
  })
})
