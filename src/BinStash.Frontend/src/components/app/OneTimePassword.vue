<script setup lang="ts">
/**
 * Shows a server-generated password exactly once.
 *
 * The server keeps only the hash, so once this closes the password is gone for good — the copy
 * says so, because an admin who dismisses it without copying has to reset the password again.
 */
import { KeyRound } from '@lucide/vue'

import CopyButton from '@/components/app/CopyButton.vue'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'

const props = defineProps<{ password: string; email: string }>()
</script>

<template>
  <div class="space-y-3">
    <Alert>
      <KeyRound />
      <AlertTitle>Copy this password now</AlertTitle>
      <AlertDescription>
        It is shown only once and cannot be retrieved later. Pass it to {{ props.email }} over a
        channel you trust.
      </AlertDescription>
    </Alert>

    <div class="bg-muted flex items-center justify-between gap-2 rounded-md px-3 py-2">
      <code data-testid="one-time-password" class="font-mono text-sm break-all select-all">
        {{ props.password }}
      </code>
      <CopyButton :value="props.password" label="Copy" variant="outline" />
    </div>
  </div>
</template>
