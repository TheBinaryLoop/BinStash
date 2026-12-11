<script setup lang="ts">
/**
 * Sets a new password on someone else's account, as an instance admin.
 *
 * This is the mail-free replacement for "forgot password". The server also stops existing sessions
 * from being renewed and lifts a lockout, which the description states up front: the admin is
 * usually doing this for someone standing next to them, and a sign-out elsewhere a few minutes
 * later is worth knowing about.
 */
import { AlertTriangle } from '@lucide/vue'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'

import OneTimePassword from '@/components/app/OneTimePassword.vue'
import { Alert, AlertDescription } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Switch } from '@/components/ui/switch'
import { useMutation } from '@/composables/useGraphql'
import { ResetUserPasswordDocument } from '@/graphql/generated'
import { errorMessage } from '@/lib/errors'

const props = defineProps<{ userId: string; email: string }>()
const open = defineModel<boolean>('open', { default: false })

const generatePassword = ref(true)
const password = ref('')
const revealed = ref<string | null>(null)

watch(open, (isOpen) => {
  if (!isOpen) {
    generatePassword.value = true
    password.value = ''
    revealed.value = null
  }
})

const { mutate: resetPassword, loading: resetting } = useMutation(ResetUserPasswordDocument)

const canSubmit = computed(() => !resetting.value && (generatePassword.value || !!password.value))

async function submit() {
  if (!canSubmit.value) return

  try {
    const data = await resetPassword({
      input: {
        userId: props.userId,
        newPassword: generatePassword.value ? null : password.value,
      },
    })
    const result = data?.resetUserPassword
    if (!result) return

    toast.success(`Password reset for ${props.email}.`)

    if (result.generatedPassword) {
      revealed.value = result.generatedPassword
    } else {
      open.value = false
    }
  } catch (caught) {
    toast.error(errorMessage(caught, 'Could not reset the password.'))
  }
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="sm:max-w-md">
      <DialogHeader>
        <DialogTitle>{{ revealed ? 'Password reset' : 'Reset password' }}</DialogTitle>
        <DialogDescription>{{ props.email }}</DialogDescription>
      </DialogHeader>

      <OneTimePassword v-if="revealed" :email="props.email" :password="revealed" />

      <form v-else id="reset-user-password" class="space-y-4" @submit.prevent="submit">
        <Alert>
          <AlertTriangle />
          <AlertDescription>
            The current password stops working immediately. Existing sessions can no longer be
            renewed and end within minutes. A lockout from failed sign-ins is lifted.
          </AlertDescription>
        </Alert>

        <div class="flex items-center justify-between gap-4">
          <Label for="reset-generate" class="font-normal">Generate a password</Label>
          <Switch id="reset-generate" v-model="generatePassword" :disabled="resetting" />
        </div>

        <div v-if="!generatePassword" class="space-y-2">
          <Label for="reset-password">New password</Label>
          <Input
            id="reset-password"
            v-model="password"
            type="password"
            autocomplete="new-password"
            required
            :disabled="resetting"
          />
        </div>
      </form>

      <DialogFooter>
        <Button v-if="revealed" @click="open = false">Done</Button>
        <template v-else>
          <Button variant="outline" :disabled="resetting" @click="open = false">Cancel</Button>
          <Button type="submit" form="reset-user-password" :disabled="!canSubmit">
            {{ resetting ? 'Resetting…' : 'Reset password' }}
          </Button>
        </template>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
