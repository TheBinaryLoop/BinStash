import { mount } from '@vue/test-utils'
import { defineComponent, h, ref } from 'vue'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import {
  AnonymizeUserDocument,
  DisableUserDocument,
  EnableUserDocument,
} from '@/graphql/generated'

import InstanceUsersPage from './InstanceUsersPage.vue'

/**
 * Offboarding from the users list. Disabling and anonymizing end access for good or for a long
 * time, so both go through a confirmation and send exactly the row's id; enabling is harmless and
 * immediate. The list has to show which accounts are offboarded, and an anonymized account — a
 * tombstone — offers no actions at all.
 *
 * reka-ui's dropdown and dialog rely on pointer events and portals that jsdom lacks, so they are
 * stubbed; `ConfirmDialog` is stubbed to a button that confirms, keyed by its title.
 */

type Row = {
  id: string
  email: string
  firstName: string
  middleName: string | null
  lastName: string
  isEmailVerified: boolean
  isOnboardingCompleted: boolean
  status: 'ACTIVE' | 'DISABLED' | 'ANONYMIZED'
}

const rows = ref<Row[]>([])
const calls: { document: unknown; variables: unknown }[] = []
const toastError = vi.fn()
const toastSuccess = vi.fn()

vi.mock('@/composables/useGraphql', () => ({
  useQuery: () => ({
    result: ref({
      users: {
        totalCount: rows.value.length,
        pageInfo: { hasNextPage: false, endCursor: null },
        nodes: rows.value,
      },
    }),
    loading: ref(false),
    error: ref(undefined),
    refetch: vi.fn(),
    fetchMore: vi.fn(),
  }),
  useMutation: (document: unknown) => ({
    mutate: (variables: unknown) => {
      calls.push({ document, variables })
      return Promise.resolve({})
    },
    loading: ref(false),
    error: ref(undefined),
  }),
}))

vi.mock('vue-sonner', () => ({
  toast: {
    success: (...args: unknown[]) => toastSuccess(...args),
    error: (...args: unknown[]) => toastError(...args),
  },
}))

const passthrough = (tag = 'div') =>
  defineComponent({ setup: (_p, { slots }) => () => h(tag, slots.default?.()) })

const MenuItemStub = defineComponent({
  emits: ['select'],
  setup(_p, { emit, slots }) {
    return () =>
      h('button', { type: 'button', 'data-menu-item': '', onClick: () => emit('select') }, slots.default?.())
  },
})

const ConfirmDialogStub = defineComponent({
  props: { open: Boolean, title: { type: String, required: true } },
  emits: ['confirm'],
  setup(props, { emit }) {
    return () =>
      props.open
        ? h('button', { type: 'button', 'data-confirm': props.title, onClick: () => emit('confirm') })
        : null
  },
})

const stubs = {
  DropdownMenu: passthrough(),
  DropdownMenuTrigger: passthrough(),
  DropdownMenuContent: passthrough(),
  DropdownMenuItem: MenuItemStub,
  ConfirmDialog: ConfirmDialogStub,
  CreateUserDialog: true,
  ResetUserPasswordDialog: true,
  AddUserToTenantDialog: true,
}

function row(id: string, status: Row['status']): Row {
  return {
    id,
    email: `${id}@example.test`,
    firstName: 'Test',
    middleName: null,
    lastName: id,
    isEmailVerified: true,
    isOnboardingCompleted: true,
    status,
  }
}

function mountPage() {
  return mount(InstanceUsersPage, { global: { stubs } })
}

function menuItem(wrapper: ReturnType<typeof mountPage>, label: string) {
  return wrapper.findAll('[data-menu-item]').find((b) => b.text() === label)
}

const flush = () => new Promise((resolve) => setTimeout(resolve))

describe('InstanceUsersPage offboarding', () => {
  beforeEach(() => {
    calls.length = 0
    toastError.mockReset()
    toastSuccess.mockReset()
  })

  it('shows which accounts are disabled or anonymized', () => {
    rows.value = [row('active', 'ACTIVE'), row('disabled', 'DISABLED'), row('gone', 'ANONYMIZED')]
    const text = mountPage().text()

    expect(text).toContain('Disabled')
    expect(text).toContain('Anonymized')
  })

  it('disables an active account only after confirmation, by its id', async () => {
    rows.value = [row('alice', 'ACTIVE')]
    const wrapper = mountPage()

    expect(menuItem(wrapper, 'Enable account')).toBeUndefined()
    await menuItem(wrapper, 'Disable account')!.trigger('click')
    expect(calls).toHaveLength(0)

    await wrapper.get('[data-confirm="Disable account?"]').trigger('click')
    await flush()

    expect(calls).toEqual([{ document: DisableUserDocument, variables: { userId: 'alice' } }])
    expect(toastSuccess).toHaveBeenCalled()
  })

  it('enables a disabled account at once, and offers to anonymize it', async () => {
    rows.value = [row('bob', 'DISABLED')]
    const wrapper = mountPage()

    expect(menuItem(wrapper, 'Disable account')).toBeUndefined()
    await menuItem(wrapper, 'Enable account')!.trigger('click')
    await flush()

    expect(calls).toEqual([{ document: EnableUserDocument, variables: { userId: 'bob' } }])
    expect(menuItem(wrapper, 'Anonymize account')).toBeDefined()
  })

  it('anonymizes a disabled account only after confirmation', async () => {
    rows.value = [row('carol', 'DISABLED')]
    const wrapper = mountPage()

    await menuItem(wrapper, 'Anonymize account')!.trigger('click')
    expect(calls).toHaveLength(0)

    await wrapper.get('[data-confirm="Anonymize account?"]').trigger('click')
    await flush()

    expect(calls).toEqual([{ document: AnonymizeUserDocument, variables: { userId: 'carol' } }])
  })

  it('offers no actions on an anonymized account', () => {
    rows.value = [row('gone', 'ANONYMIZED')]
    const wrapper = mountPage()

    expect(wrapper.findAll('[data-menu-item]')).toHaveLength(0)
  })
})
