import { mount } from '@vue/test-utils'
import { defineComponent, h, inject, provide, ref } from 'vue'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import AddUserToTenantDialog from './AddUserToTenantDialog.vue'

/**
 * Adding an account to a workspace grants access immediately, without the account holder
 * accepting anything. The dialog must not fire without an explicit workspace and at least one
 * role, and must send exactly the roles ticked.
 *
 * The reka-ui `Select` and `Checkbox` are stubbed: both rely on pointer events and portals that
 * jsdom lacks. The stubs keep the component's own bindings observable.
 */

type TenantRow = { id: string; name: string; slug: string; createdAt: string }

const tenants = ref<TenantRow[]>([])
const mutate = vi.fn()
const toastError = vi.fn()
const toastSuccess = vi.fn()

vi.mock('@/composables/useGraphql', () => ({
  useQuery: () => ({
    result: ref({ tenants: { totalCount: tenants.value.length, nodes: tenants.value } }),
    loading: ref(false),
    error: ref(undefined),
    refetch: vi.fn(),
    fetchMore: vi.fn(),
  }),
  useMutation: () => ({ mutate, loading: ref(false), error: ref(undefined) }),
}))

vi.mock('vue-sonner', () => ({
  toast: {
    success: (...args: unknown[]) => toastSuccess(...args),
    error: (...args: unknown[]) => toastError(...args),
  },
}))

const SELECT_KEY = Symbol('select-stub')

const SelectStub = defineComponent({
  props: { modelValue: { type: String, default: undefined }, disabled: Boolean },
  emits: ['update:modelValue'],
  setup(_props, { emit, slots }) {
    provide(SELECT_KEY, (value: string) => emit('update:modelValue', value))
    return () => h('div', slots.default?.())
  },
})

const SelectItemStub = defineComponent({
  props: { value: { type: String, required: true } },
  setup(props, { slots }) {
    const select = inject<(value: string) => void>(SELECT_KEY)!
    return () =>
      h(
        'button',
        { type: 'button', 'data-tenant': props.value, onClick: () => select(props.value) },
        slots.default?.(),
      )
  },
})

const CheckboxStub = defineComponent({
  props: { modelValue: Boolean, disabled: Boolean },
  emits: ['update:modelValue'],
  setup(props, { emit, attrs }) {
    return () =>
      h('button', {
        type: 'button',
        'data-role': attrs['data-role'],
        'aria-checked': String(props.modelValue),
        onClick: () => emit('update:modelValue', !props.modelValue),
      })
  },
})

const passthrough = (tag = 'div') =>
  defineComponent({ setup: (_p, { slots }) => () => h(tag, slots.default?.()) })

const stubs = {
  Dialog: passthrough(),
  DialogContent: passthrough(),
  DialogHeader: passthrough(),
  DialogTitle: passthrough(),
  DialogDescription: passthrough(),
  DialogFooter: passthrough(),
  Select: SelectStub,
  SelectTrigger: passthrough(),
  SelectValue: passthrough('span'),
  SelectContent: passthrough(),
  SelectItem: SelectItemStub,
  Checkbox: CheckboxStub,
}

function mountDialog() {
  return mount(AddUserToTenantDialog, {
    props: { open: true, userId: 'user-9', email: 'pilot@example.test' },
    global: { stubs },
  })
}

function addButton(wrapper: ReturnType<typeof mountDialog>) {
  return wrapper.findAll('button').find((b) => b.text() === 'Add to workspace')!
}

const teamA: TenantRow = { id: 'tenant-a', name: 'Team A', slug: 'team-a', createdAt: '' }

describe('AddUserToTenantDialog', () => {
  beforeEach(() => {
    tenants.value = [teamA]
    mutate.mockReset()
    mutate.mockResolvedValue({ addUserToTenant: { id: 'user-9', email: 'pilot@example.test', roles: [] } })
    toastError.mockReset()
    toastSuccess.mockReset()
  })

  it('stays disabled until a workspace is chosen', async () => {
    const wrapper = mountDialog()
    expect(addButton(wrapper).attributes('disabled')).toBeDefined()

    await wrapper.get('[data-tenant="tenant-a"]').trigger('click')

    expect(addButton(wrapper).attributes('disabled')).toBeUndefined()
  })

  it('defaults to plain membership', async () => {
    const wrapper = mountDialog()

    await wrapper.get('[data-tenant="tenant-a"]').trigger('click')
    await addButton(wrapper).trigger('click')

    expect(mutate).toHaveBeenCalledWith({
      input: { userId: 'user-9', tenantId: 'tenant-a', roles: ['TenantMember'] },
    })
    expect(wrapper.emitted('added')).toEqual([['tenant-a']])
    expect(wrapper.emitted('update:open')).toEqual([[false]])
  })

  it('sends exactly the roles ticked', async () => {
    const wrapper = mountDialog()

    await wrapper.get('[data-tenant="tenant-a"]').trigger('click')
    await wrapper.get('[data-role="TenantAdmin"]').trigger('click')
    await wrapper.get('[data-role="TenantMember"]').trigger('click')
    await addButton(wrapper).trigger('click')

    expect(mutate.mock.calls[0]![0].input.roles).toEqual(['TenantAdmin'])
  })

  it('refuses to submit with every role unticked', async () => {
    const wrapper = mountDialog()

    await wrapper.get('[data-tenant="tenant-a"]').trigger('click')
    await wrapper.get('[data-role="TenantMember"]').trigger('click')

    expect(addButton(wrapper).attributes('disabled')).toBeDefined()
  })

  it('explains an instance with no workspaces', () => {
    tenants.value = []
    const wrapper = mountDialog()

    expect(wrapper.text()).toContain('no workspaces on this instance')
  })

  it('surfaces a refusal and stays open', async () => {
    mutate.mockRejectedValue({ errors: [{ message: 'This account is already a member of the tenant.' }] })
    const wrapper = mountDialog()

    await wrapper.get('[data-tenant="tenant-a"]').trigger('click')
    await addButton(wrapper).trigger('click')

    expect(toastError).toHaveBeenCalledWith('This account is already a member of the tenant.')
    expect(wrapper.emitted('update:open')).toBeUndefined()
  })
})
