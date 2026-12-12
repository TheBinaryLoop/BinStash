<script setup lang="ts">
import { KeyRound, Plus, RotateCw, ShieldAlert, Trash2 } from '@lucide/vue'
import { computed, reactive, ref, watch } from 'vue'
import { toast } from 'vue-sonner'

import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Switch } from '@/components/ui/switch'
import CopyButton from '@/components/app/CopyButton.vue'
import { useMutation, useQuery } from '@/composables/useGraphql'
import {
  DeleteSsoProviderDocument,
  SetSsoProviderDocument,
  SetSsoSettingsDocument,
  SsoConfigDocument,
} from '@/graphql/generated'
import { errorMessage } from '@/lib/errors'

/**
 * Instance-admin editor for OpenID Connect providers.
 *
 * What is saved here goes to the instance settings table, which appsettings and environment
 * variables override. Fields pinned that way come back in `overriddenFields` and are shown
 * read-only. Handler wiring (authority, client, secret, scopes, claim mappings) is fixed when
 * the server starts, so changing it raises the "restart required" banner; policy switches
 * (enabled, provisioning, linking, domains, default workspace) apply to the next login.
 */

const SECRET_MASK = '****'

const config = useQuery(SsoConfigDocument, {})
const { mutate: saveProvider, loading: savingProvider } = useMutation(SetSsoProviderDocument)
const { mutate: removeProvider, loading: deleting } = useMutation(DeleteSsoProviderDocument)
const { mutate: saveSettings, loading: savingSettings } = useMutation(SetSsoSettingsDocument)

const sso = computed(() => config.result.value?.ssoConfig ?? null)
const providers = computed(() => sso.value?.providers ?? [])

/** Key of the provider being edited, or null while creating a new one. */
const selectedKey = ref<string | null>(null)
/** The form describes a provider that does not exist yet (none configured, or "Add provider"). */
const creating = ref(false)
/** Set only by "Add provider", so a refetch does not yank the admin out of a half-filled form. */
const addingNew = ref(false)

const emptyForm = () => ({
  key: '',
  enabled: true,
  displayName: '',
  authority: '',
  clientId: '',
  clientSecret: '',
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
  defaultTenantId: '',
  allowedEmailDomains: '',
})

const form = reactive(emptyForm())

const selected = computed(() => providers.value.find((p) => p.key === selectedKey.value) ?? null)
const overridden = computed(() => new Set(selected.value?.overriddenFields ?? []))
const isOverridden = (field: string) => overridden.value.has(field)

function load(key: string | null) {
  const source = providers.value.find((p) => p.key === key)
  Object.assign(form, emptyForm())
  if (!source) return
  Object.assign(form, {
    key: source.key,
    enabled: source.enabled,
    displayName: source.displayName ?? '',
    authority: source.authority ?? '',
    clientId: source.clientId ?? '',
    clientSecret: source.clientSecret ?? '',
    scopes: source.scopes,
    requireHttpsMetadata: source.requireHttpsMetadata,
    getClaimsFromUserInfoEndpoint: source.getClaimsFromUserInfoEndpoint,
    emailClaim: source.emailClaim,
    emailVerifiedClaim: source.emailVerifiedClaim,
    givenNameClaim: source.givenNameClaim,
    familyNameClaim: source.familyNameClaim,
    nameClaim: source.nameClaim,
    trustEmailWithoutVerifiedClaim: source.trustEmailWithoutVerifiedClaim,
    autoProvision: source.autoProvision,
    defaultTenantId: source.defaultTenantId ?? '',
    allowedEmailDomains: source.allowedEmailDomains ?? '',
  })
}

watch(
  providers,
  (list) => {
    if (addingNew.value) return
    if (!selectedKey.value || !list.some((p) => p.key === selectedKey.value)) {
      selectedKey.value = list[0]?.key ?? null
      creating.value = list.length === 0
    }
    load(selectedKey.value)
  },
  { immediate: true },
)

function select(key: string) {
  addingNew.value = false
  creating.value = false
  selectedKey.value = key
  load(key)
}

function startNew() {
  addingNew.value = true
  creating.value = true
  selectedKey.value = null
  load(null)
}

/** Only fields an admin may change; overridden ones are left out so the server keeps them. */
function buildInput() {
  const input: Record<string, unknown> = { key: form.key.trim().toLowerCase() }
  const put = (field: keyof ReturnType<typeof emptyForm>, value: unknown) => {
    if (!isOverridden(field.charAt(0).toUpperCase() + field.slice(1))) input[field] = value
  }
  put('enabled', form.enabled)
  put('displayName', form.displayName)
  put('authority', form.authority)
  put('clientId', form.clientId)
  // The mask round-trips as "keep the stored secret".
  put('clientSecret', form.clientSecret === '' && selected.value?.clientSecret ? SECRET_MASK : form.clientSecret)
  put('scopes', form.scopes)
  put('requireHttpsMetadata', form.requireHttpsMetadata)
  put('getClaimsFromUserInfoEndpoint', form.getClaimsFromUserInfoEndpoint)
  put('emailClaim', form.emailClaim)
  put('emailVerifiedClaim', form.emailVerifiedClaim)
  put('givenNameClaim', form.givenNameClaim)
  put('familyNameClaim', form.familyNameClaim)
  put('nameClaim', form.nameClaim)
  put('trustEmailWithoutVerifiedClaim', form.trustEmailWithoutVerifiedClaim)
  put('autoProvision', form.autoProvision)
  put('defaultTenantId', form.defaultTenantId)
  put('allowedEmailDomains', form.allowedEmailDomains)
  return input
}

async function submit() {
  try {
    const input = buildInput()
    await saveProvider({ input: input as never })
    await config.refetch()
    addingNew.value = false
    creating.value = false
    selectedKey.value = input.key as string
    load(selectedKey.value)
    toast.success('Single sign-on provider saved.')
  } catch (caught) {
    toast.error(errorMessage(caught, 'Could not save the provider.'))
  }
}

async function remove() {
  if (!selectedKey.value) return
  try {
    await removeProvider({ key: selectedKey.value })
    selectedKey.value = null
    await config.refetch()
    toast.success('Provider removed.')
  } catch (caught) {
    toast.error(errorMessage(caught, 'Could not remove the provider.'))
  }
}

async function togglePasswordLogin(value: boolean) {
  try {
    await saveSettings({ input: { disablePasswordLoginForNonAdmins: value } })
    await config.refetch()
  } catch (caught) {
    toast.error(errorMessage(caught, 'Could not change the setting.'))
  }
}

const busy = computed(() => savingProvider.value || deleting.value)
const callbackUrl = computed(() =>
  selected.value?.callbackUrl ??
  (form.key ? `${window.location.origin}/api/auth/sso/${form.key.trim().toLowerCase()}/callback` : ''),
)
</script>

<template>
  <div class="space-y-4" data-testid="sso-settings">
    <Alert v-if="sso?.pendingRestart" data-testid="sso-restart-banner">
      <RotateCw class="size-4" />
      <AlertTitle>Restart required</AlertTitle>
      <AlertDescription>
        A provider's connection settings changed since the server started. Sign-in keeps using the
        previous settings until the server is restarted.
      </AlertDescription>
    </Alert>

    <section class="bg-card hairline space-y-3 rounded-lg p-5">
      <div class="flex items-start justify-between gap-4">
        <div>
          <h2 class="text-sm font-medium">Password sign-in</h2>
          <p class="text-muted-foreground text-xs">
            When on, only instance admins can still sign in with a password — they are the
            break-glass path if the identity provider is unavailable. Has no effect until a
            provider is active.
          </p>
        </div>
        <Switch
          id="sso-disable-password"
          :model-value="sso?.disablePasswordLoginForNonAdmins ?? false"
          :disabled="savingSettings || (sso?.overriddenKeys ?? []).length > 0"
          @update:model-value="togglePasswordLogin"
        />
      </div>
      <Label for="sso-disable-password" class="text-xs">SSO only for non-admins</Label>
    </section>

    <section class="bg-card hairline space-y-4 rounded-lg p-5">
      <div class="flex flex-wrap items-center gap-2">
        <h2 class="mr-auto text-sm font-medium">OpenID Connect providers</h2>
        <Button
          v-for="p in providers"
          :key="p.key"
          size="sm"
          :variant="p.key === selectedKey && !creating ? 'default' : 'outline'"
          :data-provider="p.key"
          @click="select(p.key)"
        >
          <KeyRound class="size-3.5" />
          {{ p.displayName || p.key }}
          <Badge v-if="p.pendingRestart" variant="secondary">restart</Badge>
          <Badge v-else-if="!p.active" variant="secondary">inactive</Badge>
        </Button>
        <Button size="sm" variant="outline" data-testid="sso-new" @click="startNew">
          <Plus class="size-3.5" /> Add provider
        </Button>
      </div>

      <form class="space-y-4" @submit.prevent="submit">
        <div class="grid gap-4 sm:grid-cols-2">
          <div class="space-y-2">
            <Label for="sso-key">Key</Label>
            <Input
              id="sso-key"
              v-model.trim="form.key"
              class="font-mono"
              placeholder="keycloak"
              :disabled="!creating || busy"
            />
            <p class="text-muted-foreground text-xs">Lowercase, part of the redirect URI.</p>
          </div>
          <div class="space-y-2">
            <Label for="sso-display">Button label</Label>
            <Input id="sso-display" v-model="form.displayName" placeholder="Company account" :disabled="busy || isOverridden('DisplayName')" />
          </div>
          <div class="space-y-2 sm:col-span-2">
            <Label for="sso-authority">Authority (issuer URL)</Label>
            <Input
              id="sso-authority"
              v-model.trim="form.authority"
              class="font-mono"
              placeholder="https://login.microsoftonline.com/<tenant-id>/v2.0"
              :disabled="busy || isOverridden('Authority')"
            />
          </div>
          <div class="space-y-2">
            <Label for="sso-client">Client ID</Label>
            <Input id="sso-client" v-model.trim="form.clientId" class="font-mono" :disabled="busy || isOverridden('ClientId')" />
          </div>
          <div class="space-y-2">
            <Label for="sso-secret">Client secret</Label>
            <Input id="sso-secret" v-model="form.clientSecret" type="password" :disabled="busy || isOverridden('ClientSecret')" />
            <p class="text-muted-foreground text-xs">
              Stored secrets show as {{ SECRET_MASK }}; leave as-is to keep it. Prefer setting it
              through the environment in production.
            </p>
          </div>
          <div class="space-y-2">
            <Label for="sso-scopes">Scopes</Label>
            <Input id="sso-scopes" v-model="form.scopes" class="font-mono" :disabled="busy || isOverridden('Scopes')" />
          </div>
          <div class="space-y-2">
            <Label for="sso-tenant">Default workspace ID for new users</Label>
            <Input
              id="sso-tenant"
              v-model.trim="form.defaultTenantId"
              class="font-mono"
              placeholder="instance default (single-tenant only)"
              :disabled="busy || isOverridden('DefaultTenantId')"
            />
          </div>
          <div class="space-y-2 sm:col-span-2">
            <Label for="sso-domains">Allowed email domains</Label>
            <Input
              id="sso-domains"
              v-model="form.allowedEmailDomains"
              class="font-mono"
              placeholder="any (e.g. example.com contoso.com)"
              :disabled="busy || isOverridden('AllowedEmailDomains')"
            />
          </div>
        </div>

        <div class="grid gap-3 sm:grid-cols-2">
          <label class="flex items-center gap-2 text-sm">
            <Switch v-model="form.enabled" :disabled="busy || isOverridden('Enabled')" /> Enabled
          </label>
          <label class="flex items-center gap-2 text-sm">
            <Switch v-model="form.autoProvision" :disabled="busy || isOverridden('AutoProvision')" />
            Create accounts on first sign-in
          </label>
          <label class="flex items-center gap-2 text-sm">
            <Switch v-model="form.getClaimsFromUserInfoEndpoint" :disabled="busy || isOverridden('GetClaimsFromUserInfoEndpoint')" />
            Read the userinfo endpoint
          </label>
          <label class="flex items-center gap-2 text-sm">
            <Switch v-model="form.requireHttpsMetadata" :disabled="busy || isOverridden('RequireHttpsMetadata')" />
            Require HTTPS discovery
          </label>
          <label class="flex items-center gap-2 text-sm sm:col-span-2">
            <Switch
              v-model="form.trustEmailWithoutVerifiedClaim"
              data-testid="sso-trust-email"
              :disabled="busy || isOverridden('TrustEmailWithoutVerifiedClaim')"
            />
            Trust email without <code class="font-mono text-xs">email_verified</code>
          </label>
        </div>

        <Alert v-if="form.trustEmailWithoutVerifiedClaim" variant="destructive" data-testid="sso-trust-warning">
          <ShieldAlert class="size-4" />
          <AlertTitle>Account takeover risk</AlertTitle>
          <AlertDescription>
            Existing accounts will be linked to whoever the identity provider says owns the email
            address, without proof that the address was verified. Only enable this for an IdP that
            never lets users choose their own email (see docs/sso-oidc.md).
          </AlertDescription>
        </Alert>

        <details class="space-y-3">
          <summary class="cursor-pointer text-sm">Claim mappings</summary>
          <div class="grid gap-4 pt-3 sm:grid-cols-3">
            <div class="space-y-2">
              <Label for="sso-claim-email">Email</Label>
              <Input id="sso-claim-email" v-model.trim="form.emailClaim" class="font-mono" :disabled="busy || isOverridden('EmailClaim')" />
            </div>
            <div class="space-y-2">
              <Label for="sso-claim-verified">Email verified</Label>
              <Input id="sso-claim-verified" v-model.trim="form.emailVerifiedClaim" class="font-mono" :disabled="busy || isOverridden('EmailVerifiedClaim')" />
            </div>
            <div class="space-y-2">
              <Label for="sso-claim-name">Full name</Label>
              <Input id="sso-claim-name" v-model.trim="form.nameClaim" class="font-mono" :disabled="busy || isOverridden('NameClaim')" />
            </div>
            <div class="space-y-2">
              <Label for="sso-claim-given">Given name</Label>
              <Input id="sso-claim-given" v-model.trim="form.givenNameClaim" class="font-mono" :disabled="busy || isOverridden('GivenNameClaim')" />
            </div>
            <div class="space-y-2">
              <Label for="sso-claim-family">Family name</Label>
              <Input id="sso-claim-family" v-model.trim="form.familyNameClaim" class="font-mono" :disabled="busy || isOverridden('FamilyNameClaim')" />
            </div>
          </div>
        </details>

        <div v-if="callbackUrl" class="space-y-1">
          <Label class="text-xs">Redirect URI to register at the identity provider</Label>
          <div class="flex items-center gap-2">
            <code class="bg-muted rounded px-2 py-1 font-mono text-xs" data-testid="sso-callback">{{ callbackUrl }}</code>
            <CopyButton :value="callbackUrl" />
          </div>
        </div>

        <p v-if="selected && selected.overriddenFields.length > 0" class="text-muted-foreground text-xs">
          Set by appsettings or the environment (read-only here): {{ selected.overriddenFields.join(', ') }}.
        </p>

        <div class="flex gap-2">
          <Button type="submit" :disabled="busy" data-testid="sso-save">
            {{ savingProvider ? 'Saving…' : 'Save provider' }}
          </Button>
          <Button
            v-if="selected && !creating"
            type="button"
            variant="outline"
            class="gap-2"
            :disabled="busy || selected.overriddenFields.length > 0"
            @click="remove"
          >
            <Trash2 class="size-4" /> Remove
          </Button>
        </div>
      </form>
    </section>
  </div>
</template>
