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
import { ConfirmUserEmailDocument, InstanceUsersDocument } from '@/graphql/generated'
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

/** The row an action dialog is open for. One at a time, so one ref serves all three. */
const target = ref<UserRow | null>(null)
const resetOpen = ref(false)
const addOpen = ref(false)
const confirmOpen = ref(false)

function openAction(user: UserRow, action: 'reset' | 'add' | 'confirm') {
  target.value = user
  resetOpen.value = action === 'reset'
  addOpen.value = action === 'add'
  confirmOpen.value = action === 'confirm'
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
                    <Badge :variant="user.isEmailVerified ? 'secondary' : 'destructive'" class="text-xs">
                      {{ user.isEmailVerified ? 'Verified' : 'Unverified' }}
                    </Badge>
                    <Badge v-if="!user.isOnboardingCompleted" variant="outline" class="text-xs">
                      Onboarding
                    </Badge>
                  </div>
                </TableCell>
                <TableCell>
                  <DropdownMenu>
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
    </template>
  </div>
</template>
