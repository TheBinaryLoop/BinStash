<script setup lang="ts">
import { Search, UserPlus, UserRoundCog, Users } from '@lucide/vue'
import { useDebounce } from '@vueuse/core'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'

import AddUserToTenantDialog from '@/components/app/AddUserToTenantDialog.vue'
import AsyncSection from '@/components/app/AsyncSection.vue'
import ConfirmDialog from '@/components/app/ConfirmDialog.vue'
import CreateUserDialog from '@/components/app/CreateUserDialog.vue'
import EmptyState from '@/components/app/EmptyState.vue'
import PageHeader from '@/components/app/PageHeader.vue'
import ResetUserPasswordDialog from '@/components/app/ResetUserPasswordDialog.vue'
import { Avatar, AvatarFallback } from '@/components/ui/avatar'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'
import { Input } from '@/components/ui/input'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '@/components/ui/table'
import { useMutation, useQuery } from '@/composables/useGraphql'
import {
  AnonymizeUserDocument,
  ConfirmUserEmailDocument,
  DisableUserDocument,
  EnableUserDocument,
  InstanceUsersDocument,
} from '@/graphql/generated'
import type { InstanceUsersQuery } from '@/graphql/generated'
import { errorMessage } from '@/lib/errors'
import { initialsOf } from '@/lib/format'

type UserRow = NonNullable<InstanceUsersQuery['users']>['nodes'][number]

const PAGE_SIZE = 30

const search = ref('')
const debouncedSearch = useDebounce(search, 250)

const variables = computed(() => ({
  first: PAGE_SIZE,
  where: debouncedSearch.value.trim()
    ? {
        or: [
          { email: { contains: debouncedSearch.value.trim() } },
          { firstName: { contains: debouncedSearch.value.trim() } },
          { lastName: { contains: debouncedSearch.value.trim() } },
        ],
      }
    : undefined,
}))

const { result, loading, error, refetch, fetchMore } = useQuery(InstanceUsersDocument, variables)

const rows = computed(() => result.value?.users?.nodes ?? [])
const totalCount = computed(() => result.value?.users?.totalCount ?? 0)
const pageInfo = computed(() => result.value?.users?.pageInfo)
const loadingMore = ref(false)

async function loadMore() {
  if (!pageInfo.value?.hasNextPage) return
  loadingMore.value = true
  try {
    await fetchMore({ ...variables.value, after: pageInfo.value.endCursor })
  } finally {
    loadingMore.value = false
  }
}

/* ---- account administration --------------------------------------------- */
// Lets an instance without working email onboard people: every action here works without the
// instance sending a single message.

const createOpen = ref(false)

/** The row an action dialog is open for. One at a time, so one ref serves all of them. */
const target = ref<UserRow | null>(null)
const resetOpen = ref(false)
const addOpen = ref(false)
const confirmOpen = ref(false)
const disableOpen = ref(false)
const anonymizeOpen = ref(false)

function openAction(user: UserRow, action: 'reset' | 'add' | 'confirm' | 'disable' | 'anonymize') {
  target.value = user
  resetOpen.value = action === 'reset'
  addOpen.value = action === 'add'
  confirmOpen.value = action === 'confirm'
  disableOpen.value = action === 'disable'
  anonymizeOpen.value = action === 'anonymize'
}

const { mutate: confirmEmail } = useMutation(ConfirmUserEmailDocument, {
  refetchQueries: ['InstanceUsers'],
})

async function submitConfirmEmail() {
  if (!target.value) return
  try {
    await confirmEmail({ userId: target.value.id })
    confirmOpen.value = false
    toast.success(`${target.value.email} is now confirmed and can sign in.`)
  } catch (caught) {
    toast.error(errorMessage(caught, 'Could not confirm the email address.'))
  }
}

/* ---- offboarding ---------------------------------------------------------- */
// Disabling ends every session the account has, everywhere, at once; enabling lets it sign in
// again but restores none of them. Anonymizing erases a disabled account's personal data for good.

const REFETCH_USERS = { refetchQueries: ['InstanceUsers'] }
const { mutate: disableUser } = useMutation(DisableUserDocument, REFETCH_USERS)
const { mutate: enableUser } = useMutation(EnableUserDocument, REFETCH_USERS)
const { mutate: anonymizeUser } = useMutation(AnonymizeUserDocument, REFETCH_USERS)

async function submitDisable() {
  if (!target.value) return
  try {
    await disableUser({ userId: target.value.id })
    disableOpen.value = false
    toast.success(` is disabled and has been signed out everywhere.`)
  } catch (caught) {
    toast.error(errorMessage(caught, 'Could not disable the account.'))
  }
}

async function enable(user: UserRow) {
  try {
    await enableUser({ userId: user.id })
    toast.success(` can sign in again.`)
  } catch (caught) {
    toast.error(errorMessage(caught, 'Could not enable the account.'))
  }
}

async function submitAnonymize() {
  if (!target.value) return
  try {
    await anonymizeUser({ userId: target.value.id })
    anonymizeOpen.value = false
    toast.success('The account has been anonymized.')
  } catch (caught) {
    toast.error(errorMessage(caught, 'Could not anonymize the account.'))
  }
}
</script>

<template>
  <div class="space-y-6">
    <PageHeader title="Users" description="Every account registered on this instance.">
      <template #badge>
        <Badge v-if="totalCount" variant="secondary" class="font-mono">{{ totalCount }}</Badge>
      </template>
      <template #actions>
        <Button class="gap-2" @click="createOpen = true">
          <UserPlus class="size-4" />
          Create user
        </Button>
      </template>
    </PageHeader>

    <div class="relative">
      <Search
        class="text-muted-foreground pointer-events-none absolute top-1/2 left-3 size-4 -translate-y-1/2"
      />
      <Input v-model.trim="search" placeholder="Search by name or email…" class="pl-9" />
    </div>

    <AsyncSection
      :loading="loading"
      :error="error"
      :has-data="rows.length > 0"
      :skeleton-rows="5"
      @retry="refetch()"
    >
      <EmptyState
        v-if="!rows.length"
        :icon="Users"
        :title="search ? 'No matching users' : 'No users yet'"
      />

      <div v-else class="space-y-4">
        <div class="bg-card hairline overflow-hidden rounded-lg">
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>User</TableHead>
                <TableHead>Email</TableHead>
                <TableHead class="w-40">Status</TableHead>
                <TableHead class="w-12" />
              </TableRow>
            </TableHeader>
            <TableBody>
              <TableRow v-for="user in rows" :key="user.id">
                <TableCell>
                  <div class="flex items-center gap-2.5">
                    <Avatar class="size-7">
                      <AvatarFallback class="bg-secondary text-xs">
                        {{ initialsOf(user.firstName, user.lastName, user.email[0]) }}
                      </AvatarFallback>
                    </Avatar>
                    <span class="truncate text-sm font-medium">
                      {{ [user.firstName, user.middleName, user.lastName].filter(Boolean).join(' ') }}
                    </span>
                  </div>
                </TableCell>
                <TableCell class="text-muted-foreground text-sm">{{ user.email }}</TableCell>
                <TableCell>
                  <div class="flex flex-wrap gap-1">
                    <Badge v-if="user.status === 'DISABLED'" variant="destructive" class="text-xs">
                      Disabled
                    </Badge>
                    <Badge v-else-if="user.status === 'ANONYMIZED'" variant="outline" class="text-xs">
                      Anonymized
                    </Badge>
                    <Badge
                      v-if="user.status !== 'ANONYMIZED'"
                      :variant="user.isEmailVerified ? 'secondary' : 'destructive'"
                      class="text-xs"
                    >
                      {{ user.isEmailVerified ? 'Verified' : 'Unverified' }}
                    </Badge>
                    <Badge v-if="!user.isOnboardingCompleted" variant="outline" class="text-xs">
                      Onboarding
                    </Badge>
                  </div>
                </TableCell>
                <TableCell>
                  <DropdownMenu v-if="user.status !== 'ANONYMIZED'">
                    <DropdownMenuTrigger as-child>
                      <Button
                        variant="ghost"
                        size="icon"
                        :aria-label="`Actions for ${user.email}`"
                      >
                        <UserRoundCog class="size-4" />
                      </Button>
                    </DropdownMenuTrigger>
                    <DropdownMenuContent align="end">
                      <DropdownMenuItem
                        v-if="!user.isEmailVerified"
                        @select="openAction(user, 'confirm')"
                      >
                        Confirm email
                      </DropdownMenuItem>
                      <DropdownMenuItem @select="openAction(user, 'add')">
                        Add to workspace
                      </DropdownMenuItem>
                      <DropdownMenuItem @select="openAction(user, 'reset')">
                        Reset password
                      </DropdownMenuItem>
                      <DropdownMenuItem
                        v-if="user.status === 'ACTIVE'"
                        class="text-destructive"
                        @select="openAction(user, 'disable')"
                      >
                        Disable account
                      </DropdownMenuItem>
                      <template v-else>
                        <DropdownMenuItem @select="enable(user)">Enable account</DropdownMenuItem>
                        <DropdownMenuItem
                          class="text-destructive"
                          @select="openAction(user, 'anonymize')"
                        >
                          Anonymize account
                        </DropdownMenuItem>
                      </template>
                    </DropdownMenuContent>
                  </DropdownMenu>
                </TableCell>
              </TableRow>
            </TableBody>
          </Table>
        </div>

        <div v-if="pageInfo?.hasNextPage" class="flex justify-center">
          <Button variant="outline" size="sm" :disabled="loadingMore" @click="loadMore">
            {{ loadingMore ? 'Loading…' : 'Load more' }}
          </Button>
        </div>
      </div>
    </AsyncSection>

    <CreateUserDialog v-model:open="createOpen" />

    <template v-if="target">
      <ResetUserPasswordDialog
        v-model:open="resetOpen"
        :user-id="target.id"
        :email="target.email"
      />
      <AddUserToTenantDialog v-model:open="addOpen" :user-id="target.id" :email="target.email" />
      <ConfirmDialog
        v-model:open="confirmOpen"
        title="Confirm email address?"
        :description="`${target.email} will be able to sign in without confirming the address by mail.`"
        confirm-label="Confirm email"
        @confirm="submitConfirmEmail"
      >
        <p class="text-muted-foreground text-sm">
          Only do this if you know the address belongs to this person.
        </p>
      </ConfirmDialog>
      <ConfirmDialog
        v-model:open="disableOpen"
        title="Disable account?"
        :description="` will be signed out everywhere and can no longer sign in.`"
        confirm-label="Disable"
        destructive
        @confirm="submitDisable"
      >
        <p class="text-muted-foreground text-sm">
          Password, single sign-on, the CLI and any API keys the account holds all stop working at
          once. You can enable the account again later; it will have to sign in afresh.
        </p>
      </ConfirmDialog>
      <ConfirmDialog
        v-model:open="anonymizeOpen"
        title="Anonymize account?"
        :description="`The personal data of  will be erased. This cannot be undone.`"
        confirm-label="Anonymize"
        destructive
        @confirm="submitAnonymize"
      >
        <p class="text-muted-foreground text-sm">
          Name, email, password, single sign-on links, memberships and access grants are removed.
          The account stays as an anonymous placeholder so the audit trail keeps its references;
          entries written before keep the email address they were recorded with.
        </p>
      </ConfirmDialog>
    </template>
  </div>
</template>
