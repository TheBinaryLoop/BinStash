<script setup lang="ts">
import { KeyRound } from '@lucide/vue'

import { Button } from '@/components/ui/button'
import { ssoLoginUrl, type SsoProvider } from '@/lib/sso'

/**
 * "Sign in with …" buttons. Plain links on purpose: the OpenID Connect flow is a full-page
 * redirect chain through the identity provider, not something the SPA can drive with fetch.
 */
const props = defineProps<{
  providers: SsoProvider[]
  returnUrl?: string | null
}>()
</script>

<template>
  <div v-if="props.providers.length > 0" class="space-y-2" data-testid="sso-providers">
    <Button
      v-for="provider in props.providers"
      :key="provider.key"
      as="a"
      variant="outline"
      class="w-full"
      :href="ssoLoginUrl(provider.key, props.returnUrl)"
      :data-provider="provider.key"
    >
      <KeyRound class="size-4" />
      Sign in with {{ provider.displayName }}
    </Button>
  </div>
</template>
