<script setup lang="ts">
import type { ToastItem, ToastKind } from '../types'

defineProps<{
  toasts: ToastItem[]
}>()

const emit = defineEmits<{
  dismiss: [id: number]
}>()

function containerClass(kind: ToastKind): string {
  switch (kind) {
    case 'success':
      return 'border-emerald-500/40 bg-slate-900/95 text-emerald-100'
    case 'warning':
      return 'border-amber-500/40 bg-slate-900/95 text-amber-100'
    case 'error':
      return 'border-rose-500/45 bg-slate-900/95 text-rose-100'
    default:
      return 'border-sky-500/40 bg-slate-900/95 text-sky-100'
  }
}

function dotClass(kind: ToastKind): string {
  switch (kind) {
    case 'success':
      return 'bg-emerald-400'
    case 'warning':
      return 'bg-amber-400'
    case 'error':
      return 'bg-rose-400'
    default:
      return 'bg-sky-400'
  }
}
</script>

<template>
  <div
    class="pointer-events-none fixed top-14 right-4 z-50 flex w-88 max-w-[calc(100vw-2rem)] flex-col gap-2"
    aria-live="polite"
  >
    <div
      v-for="toast in toasts"
      :key="toast.id"
      class="pointer-events-auto flex items-start gap-2.5 rounded-lg border px-3 py-2.5 shadow-xl shadow-black/40 backdrop-blur"
      :class="containerClass(toast.kind)"
      role="status"
    >
      <span class="mt-1 h-2 w-2 shrink-0 rounded-full" :class="dotClass(toast.kind)" />
      <div class="min-w-0 flex-1">
        <div class="text-xs font-semibold leading-snug">{{ toast.title }}</div>
        <div
          v-if="toast.detail"
          class="mt-0.5 break-words text-[11px] leading-relaxed text-slate-300"
        >
          {{ toast.detail }}
        </div>
      </div>
      <button
        type="button"
        class="shrink-0 rounded px-1 py-0.5 text-xs text-slate-400 transition hover:bg-slate-800 hover:text-slate-100"
        title="关闭通知"
        @click="emit('dismiss', toast.id)"
      >
        ×
      </button>
    </div>
  </div>
</template>
