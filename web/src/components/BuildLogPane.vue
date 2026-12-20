<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { buildArtifactDownloadUrl } from '../api'
import {
  buildStatusLabel,
  isBuildJobActive,
  type ArtifactItem,
  type BuildJobItem,
  type BuildJobStatus
} from '../types'
import { formatBytes, formatDuration, formatShortTime } from '../utils'

const props = defineProps<{
  job: BuildJobItem | null
  lines: string[]
  truncated: boolean
  loading: boolean
  cancelling: boolean
  jobArtifacts: ArtifactItem[]
}>()

const emit = defineEmits<{
  cancel: [jobId: string]
  reload: [jobId: string]
  clear: [jobId: string]
  viewArtifacts: [jobId: string]
}>()

const logContainerRef = ref<HTMLDivElement | null>(null)
const autoScroll = ref(true)
const nowMs = ref(Date.now())
let isProgrammaticScroll = false
let tickTimer: number | null = null

const isJobActive = computed(() => (props.job ? isBuildJobActive(props.job.status) : false))

function scrollToBottom() {
  const el = logContainerRef.value
  if (!el) return
  isProgrammaticScroll = true
  el.scrollTop = el.scrollHeight
  window.requestAnimationFrame(() => {
    isProgrammaticScroll = false
  })
}

function handleScroll() {
  if (isProgrammaticScroll) return
  const el = logContainerRef.value
  if (!el) return
  const distanceToBottom = el.scrollHeight - el.scrollTop - el.clientHeight
  if (distanceToBottom > 32) {
    autoScroll.value = false
  } else if (distanceToBottom <= 16) {
    autoScroll.value = true
  }
}

function resumeAutoScroll() {
  autoScroll.value = true
  void nextTick(scrollToBottom)
}

function toggleAutoScroll() {
  autoScroll.value = !autoScroll.value
  if (autoScroll.value) {
    void nextTick(scrollToBottom)
  }
}

watch(
  () => props.lines.length,
  () => {
    if (autoScroll.value) {
      void nextTick(scrollToBottom)
    }
  }
)

watch(
  () => props.job?.id,
  () => {
    autoScroll.value = true
    void nextTick(scrollToBottom)
  }
)

watch(
  isJobActive,
  (active) => {
    if (active) {
      if (tickTimer === null) {
        nowMs.value = Date.now()
        tickTimer = window.setInterval(() => {
          nowMs.value = Date.now()
        }, 1000)
      }
    } else if (tickTimer !== null) {
      window.clearInterval(tickTimer)
      tickTimer = null
    }
  },
  { immediate: true }
)

onBeforeUnmount(() => {
  if (tickTimer !== null) {
    window.clearInterval(tickTimer)
    tickTimer = null
  }
})

function statusBadgeClass(status: BuildJobStatus): string {
  switch (status) {
    case 0:
      return 'bg-amber-500/20 text-amber-300'
    case 1:
      return 'bg-sky-500/20 text-sky-300 animate-pulse'
    case 2:
      return 'bg-emerald-500/20 text-emerald-300'
    case 3:
      return 'bg-rose-500/20 text-rose-300'
    case 4:
      return 'bg-slate-700 text-slate-300'
    default:
      return 'bg-slate-700 text-slate-300'
  }
}

function lineClass(line: string): string {
  if (line.startsWith('[QDock] Error:') || line.startsWith('[QDock] Build failed') || line.startsWith('[QDock] Quota rejected')) {
    return 'text-rose-300'
  }
  if (line.startsWith('[QDock] Succeeded')) {
    return 'text-emerald-300'
  }
  if (line.startsWith('[QDock]')) {
    return 'text-sky-300'
  }
  return 'text-slate-200'
}
</script>

<template>
  <div class="flex min-h-0 flex-1 flex-col bg-slate-950">
    <!-- Empty State -->
    <div
      v-if="!job"
      class="flex flex-1 flex-col items-center justify-center p-8 text-center"
    >
      <div class="mb-2 text-sm font-medium text-slate-300">未选择构建任务</div>
      <p class="max-w-md text-xs text-slate-500">
        在左侧切换到“一键打包”提交交叉打包任务，或点击已有构建任务 / 产物关联的任务 ID 即可在此实时查看构建日志。
      </p>
    </div>

    <template v-else>
      <!-- Job Metadata Header -->
      <div class="shrink-0 border-b border-slate-800 bg-slate-900/50 px-3.5 py-2">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <div class="flex min-w-0 flex-wrap items-center gap-2 text-xs">
            <span class="font-mono font-semibold text-slate-100">{{ job.id }}</span>
            <span class="rounded bg-slate-800 px-1.5 py-0.5 font-mono text-[10px] uppercase text-slate-300">
              {{ job.arch }}
            </span>
            <span class="text-[11px] text-slate-400">
              {{ job.template ? `${job.template.osName} ${job.template.osVersion}` : job.templateId }}
            </span>
            <span
              class="rounded px-1.5 py-0.5 text-[10px] font-medium"
              :class="statusBadgeClass(job.status)"
            >
              {{ buildStatusLabel(job.status) }}
            </span>
            <span
              v-if="job.exitCode !== null && job.exitCode !== undefined"
              class="rounded border border-slate-700 bg-slate-800/80 px-1.5 py-0.5 font-mono text-[10px]"
              :class="job.exitCode === 0 ? 'text-emerald-300' : 'text-rose-300'"
            >
              exit {{ job.exitCode }}
            </span>
            <span class="text-[11px] text-slate-500" :title="job.startedAt">
              {{ formatShortTime(job.startedAt) }} · 耗时 {{ formatDuration(job.startedAt, job.finishedAt, nowMs) }}
            </span>
          </div>

          <div class="flex items-center gap-1.5 text-[11px]">
            <button
              v-if="isJobActive"
              type="button"
              class="rounded border border-rose-500/35 bg-rose-500/10 px-2 py-0.5 text-rose-300 transition hover:bg-rose-500/20 disabled:cursor-not-allowed disabled:opacity-50"
              :disabled="cancelling"
              @click="emit('cancel', job.id)"
            >
              {{ cancelling ? '取消中...' : '取消构建' }}
            </button>
            <button
              type="button"
              class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-slate-200 transition hover:bg-slate-700 disabled:opacity-50"
              :disabled="loading"
              @click="emit('reload', job.id)"
            >
              {{ loading ? '拉取中...' : '刷新日志' }}
            </button>
            <button
              type="button"
              class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-slate-300 transition hover:bg-slate-700"
              @click="emit('clear', job.id)"
            >
              清空
            </button>
            <button
              type="button"
              class="rounded border px-2 py-0.5 transition"
              :class="
                autoScroll
                  ? 'border-sky-500/40 bg-sky-500/15 text-sky-300'
                  : 'border-slate-700 bg-slate-800 text-slate-400 hover:text-slate-200'
              "
              @click="toggleAutoScroll"
            >
              自动跟随: {{ autoScroll ? '开' : '关' }}
            </button>
          </div>
        </div>

        <!-- Command Summary -->
        <div
          class="mt-1.5 flex items-center gap-2 rounded bg-slate-950/70 px-2.5 py-1 font-mono text-[11px] text-slate-300"
          :title="job.command"
        >
          <span class="shrink-0 text-slate-500">$</span>
          <span class="truncate">{{ job.command }}</span>
        </div>
      </div>

      <!-- Truncation Notice -->
      <div
        v-if="truncated"
        class="shrink-0 border-b border-amber-500/25 bg-amber-950/40 px-3.5 py-1 text-[11px] text-amber-200"
      >
        构建日志较长，已截断早期内容，当前展示末尾最近 {{ lines.length }} 行。
      </div>

      <!-- Log Stream Viewport -->
      <div class="relative min-h-0 flex-1 overflow-hidden">
        <div
          ref="logContainerRef"
          class="h-full overflow-y-auto px-3.5 py-3 font-mono text-xs leading-5"
          @scroll="handleScroll"
        >
          <div v-if="loading && lines.length === 0" class="text-slate-500">
            正在加载构建日志...
          </div>
          <div v-else-if="lines.length === 0" class="text-slate-500">
            {{ isJobActive ? '构建任务已就绪，正在等待日志输出...' : '该构建任务暂无可展示的日志输出。' }}
          </div>
          <div v-else class="space-y-0.5">
            <div
              v-for="(line, idx) in lines"
              :key="idx"
              class="flex gap-3 whitespace-pre-wrap break-all"
            >
              <span class="w-10 shrink-0 select-none text-right text-[11px] text-slate-600">
                {{ idx + 1 }}
              </span>
              <span class="min-w-0 flex-1" :class="lineClass(line)">{{ line || ' ' }}</span>
            </div>
          </div>
        </div>

        <!-- Scroll to Bottom Button -->
        <button
          v-if="!autoScroll && lines.length > 0"
          type="button"
          class="absolute right-5 bottom-4 rounded-full border border-sky-500/40 bg-slate-900/95 px-3 py-1 text-xs font-medium text-sky-300 shadow-lg shadow-black/50 transition hover:bg-sky-500/20"
          @click="resumeAutoScroll"
        >
          ↓ 回到底部
        </button>
      </div>

      <!-- Output Artifacts Bar -->
      <div
        v-if="job.status === 2 && (jobArtifacts.length > 0 || job.artifactCount > 0)"
        class="shrink-0 border-t border-slate-800 bg-slate-900/60 px-3.5 py-2"
      >
        <div class="mb-1.5 flex items-center justify-between text-xs">
          <span class="font-medium text-emerald-300">
            构建产物 ({{ jobArtifacts.length || job.artifactCount }})
          </span>
          <button
            type="button"
            class="text-[11px] text-sky-400 hover:text-sky-300 hover:underline"
            @click="emit('viewArtifacts', job.id)"
          >
            在产物台账中查看 →
          </button>
        </div>
        <div v-if="jobArtifacts.length > 0" class="flex flex-wrap gap-1.5">
          <a
            v-for="art in jobArtifacts"
            :key="art.id"
            :href="buildArtifactDownloadUrl(art.id)"
            :download="art.fileName"
            class="inline-flex items-center gap-1.5 rounded border border-slate-700 bg-slate-800/80 px-2 py-1 font-mono text-[11px] text-slate-200 transition hover:border-sky-500/50 hover:bg-sky-500/10 hover:text-sky-200"
            :title="`下载 ${art.relativePath} (SHA-256: ${art.sha256})`"
          >
            <span>{{ art.relativePath }}</span>
            <span class="text-[10px] text-slate-400">({{ formatBytes(art.sizeBytes) }})</span>
            <span class="text-sky-400">↓</span>
          </a>
        </div>
      </div>
    </template>
  </div>
</template>
