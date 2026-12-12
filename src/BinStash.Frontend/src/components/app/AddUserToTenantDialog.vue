<script setup lang="ts">
/**
 * Adds an account to a workspace directly, as an instance admin — no invitation, no mail.
 *
 * The workspace is picked from every workspace on the instance, not from the admin's own
 * memberships: an instance admin staffing a workspace is usually not a member of it.
 */
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'

import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { Label } from '@/components/ui/label'
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from '@/components/ui/select'
import { useMutation, useQuery } from '@/composables/useGraphql'
import { AddUserToTenantDocument, InstanceTenantsDocument } from '@/graphql/generated'
import { errorMessage } from '@/lib/errors'

/** Mirrors the role names the server accepts; anything else is refused there too. */
const ASSIGNABLE_ROLES = ['TenantMember', 'TenantAdmin', 'TenantBillingAdmin'] as const

/**
 * The server's maximum page size. An instance with more workspaces than this would need a search
 * box here; the pilot deployments this exists for have a handful.
 */
const TENANT_LIMIT = 100

const props = defineProps<{ userId: string; email: string }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ added: [tenantId: string] }>()

const tenantId = ref<string | undefined>(undefined)
const roles = ref<string[]>(['TenantMember'])

watch(open, (isOpen) => {
  if (!isOpen) {
    tenantId.value = undefined
    roles.value = ['TenantMember']
  }
})

const tenantsQuery = useQuery(
  InstanceTenantsDocument,
  { first: TENANT_LIMIT },
  { enabled: open, fetchPolicy: 'network-only' },
)
const tenants = computed(() => tenantsQuery.result.value?.tenants?.nodes ?? [])
const selectedTenant = computed(() => tenants.value.find((t) => t.id === tenantId.value))

const { mutate: addToTenant, loading: adding } = useMutation(AddUserToTenantDocument)

function withRole(current: string[], role: string, checked: boolean): string[] {
  return checked ? [...new Set([...current, role])] : current.filter((r) => r !== role)
}

const canSubmit = computed(() => !adding.value && !!selectedTenant.value && roles.value.length > 0)

async function submit() {
  const tenant = selectedTenant.value
  if (!canSubmit.value || !tenant) return

  try {
    await addToTenant({ input: { userId: props.userId, tenantId: tenant.id, roles: roles.value } })
    open.value = false
    toast.success(`${props.email} added to ${tenant.name}.`)
    emit('added', tenant.id)
  } catch (caught) {
    toast.error(errorMessage(caught, 'Could not add the account to the workspace.'))
  }
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="sm:max-w-md">
      <DialogHeader>
        <DialogTitle>Add to workspace</DialogTitle>
        <DialogDescription>
          Give {{ props.email }} access to a workspace directly. No invitation is sent.
        </DialogDescription>
      </DialogHeader>

      <div class="space-y-4">
        <div class="space-y-2">
          <Label for="add-user-tenant">Workspace</Label>
          <Select v-model="tenantId" :disabled="adding || tenantsQuery.loading.value">
            <SelectTrigger id="add-user-tenant" class="w-full">
              <SelectValue
                :placeholder="tenantsQuery.loading.value ? 'Loading…' : 'Select a workspace'"
              />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="tenant in tenants" :key="tenant.id" :value="tenant.id">
                {{ tenant.name }}
                <span class="text-muted-foreground font-mono text-xs">{{ tenant.slug }}</span>
              </SelectItem>
            </SelectContent>
          </Select>
          <p
            v-if="!tenantsQuery.loading.value && !tenants.length"
            class="text-muted-foreground text-sm"
          >
            There are no workspaces on this instance yet.
          </p>
        </div>

        <div class="space-y-2">
          <Label>Roles</Label>
          <div class="space-y-2">
            <label
              v-for="role in ASSIGNABLE_ROLES"
              :key="role"
              class="flex items-center gap-2 text-sm"
            >
              <Checkbox
                :data-role="role"
                :model-value="roles.includes(role)"
                :disabled="adding"
                @update:model-value="(checked) => (roles = withRole(roles, role, !!checked))"
              />
              {{ role.replace('Tenant', '') }}
            </label>
          </div>
        </div>
      </div>

      <DialogFooter>
        <Button variant="outline" :disabled="adding" @click="open = false">Cancel</Button>
        <Button :disabled="!canSubmit" @click="submit">
          {{ adding ? 'Adding…' : 'Add to workspace' }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
