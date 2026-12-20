<script setup lang="ts">
import { onBeforeUnmount, ref } from 'vue'
import { buildArtifactDownloadUrl } from '../api'
import type { ArtifactItem } from '../types'
import { formatBytes, formatShortTime, shortSha256 } from '../utils'

defineProps<{
  artifacts: ArtifactItem[]
  availableArchs: string[]
  selectedArch: string
  filterBuildJobId: string
  loading: boolean
}>()

const emit = defineEmits<{
  'update:selectedArch': [arch: string]
  'update:filterBuildJobId': [jobId: string]
  refresh: []
  openJobLog: [jobId: string]
  testInDesktop: [artifact: ArtifactItem]
}>()

const copiedId = ref<string | null>(null)
let copiedTimer: number | null = null

async function copySha256(item: ArtifactItem) {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(item.sha256)
    } else {
      const textarea = document.createElement('textarea')
      textarea.value = item.sha256
      textarea.style.position = 'fixed'
      textarea.style.opacity = '0'
      document.body.appendChild(textarea)
      textarea.select()
      document.execCommand('copy')
      document.body.removeChild(textarea)
    }
    copiedId.value = item.id
    if (copiedTimer !== null) {
      window.clearTimeout(copiedTimer)
    }
    copiedTimer = window.setTimeout(() => {
      copiedId.value = null
      copiedTimer = null
    }, 1800)
  } catch {
    // 剪贴板权限受限时静默忽略，用户仍可通过 title 查看完整哈希
  }
}

onBeforeUnmount(() => {
  if (copiedTimer !== null) {
    window.clearTimeout(copiedTimer)
    copiedTimer = null
  }
})
</script>

<template>
  <div class="flex min-h-0 flex-1 flex-col">
    <!-- Filters -->
    <div class="shrink-0 border-b border-slate-800 p-3.5">
      <div class="mb-2.5 flex items-center justify-between">
        <h2 class="text-xs font-semibold uppercase tracking-wider text-slate-400">
          产物筛选
        </h2>
        <button
          type="button"
          class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-[11px] text-slate-300 hover:bg-slate-700 disabled:opacity-50"
          :disabled="loading"
          @click="emit('refresh')"
        >
          {{ loading ? '加载中...' : '刷新' }}
        </button>
      </div>

      <!-- Arch Pills -->
      <div class="mb-2.5">
        <label class="mb-1 block text-xs text-slate-400">按架构筛选</label>
        <div class="flex flex-wrap gap-1.5">
          <button
            type="button"
            class="rounded-md border px-2 py-0.5 text-xs font-medium transition"
            :class="
              selectedArch === ''
                ? 'border-sky-500 bg-sky-500/20 text-sky-300'
                : 'border-slate-700 bg-slate-800/70 text-slate-300 hover:border-slate-600'
            "
            @click="emit('update:selectedArch', '')"
          >
            全部
          </button>
          <button
            v-for="arch in availableArchs"
            :key="arch"
            type="button"
            class="rounded-md border px-2 py-0.5 text-xs font-medium uppercase transition"
            :class="
              selectedArch === arch
                ? 'border-sky-500 bg-sky-500/20 text-sky-300'
                : 'border-slate-700 bg-slate-800/70 text-slate-300 hover:border-slate-600'
            "
            @click="emit('update:selectedArch', arch)"
          >
            {{ arch }}
          </button>
        </div>
      </div>

      <!-- Build Job ID Filter -->
      <div>
        <label for="artifact-job-filter" class="mb-1 block text-xs text-slate-400">
          按构建任务 ID 筛选
        </label>
        <div class="flex items-center gap-1.5">
          <input
            id="artifact-job-filter"
            :value="filterBuildJobId"
            type="text"
            placeholder="输入 job_... 精确匹配"
            class="min-w-0 flex-1 rounded border border-slate-700 bg-slate-900 px-2.5 py-1 font-mono text-xs text-slate-100 placeholder-slate-500 focus:border-sky-500 focus:outline-none"
            @input="emit('update:filterBuildJobId', ($event.target as HTMLInputElement).value)"
            @keydown.enter="emit('refresh')"
          />
          <button
            v-if="filterBuildJobId"
            type="button"
            class="shrink-0 rounded border border-slate-700 bg-slate-800 px-2 py-1 text-xs text-slate-300 hover:bg-slate-700"
            title="清除任务筛选"
            @click="emit('update:filterBuildJobId', '')"
          >
            清除
          </button>
        </div>
      </div>
    </div>

    <!-- Artifact List -->
    <div class="flex min-h-0 flex-1 flex-col p-3.5">
      <div class="mb-2 flex items-center justify-between">
        <h2 class="text-xs font-semibold uppercase tracking-wider text-slate-400">
          产物台账 ({{ artifacts.length }})
        </h2>
      </div>

      <div
        v-if="artifacts.length === 0"
        class="rounded-md border border-dashed border-slate-800 p-4 text-center text-xs text-slate-500"
      >
        {{
          selectedArch || filterBuildJobId
            ? '当前筛选条件下暂无产物'
            : '暂无构建产物，在一键打包中输出至 /workspace/dist 后自动入库'
        }}
      </div>

      <div v-else class="space-y-2 overflow-y-auto pr-1">
        <div
          v-for="item in artifacts"
          :key="item.id"
          class="rounded-md border border-slate-800 bg-slate-900/60 p-2.5 transition hover:border-slate-700"
        >
          <div class="mb-1 flex items-start justify-between gap-2">
            <span
              class="min-w-0 break-all font-mono text-xs font-medium text-slate-100"
              :title="item.relativePath"
            >
              {{ item.relativePath }}
            </span>
            <span
              class="shrink-0 rounded bg-sky-500/15 px-1.5 py-0.5 font-mono text-[10px] font-medium uppercase text-sky-300"
            >
              {{ item.arch }}
            </span>
          </div>

          <div class="mb-1.5 flex flex-wrap items-center gap-2 text-[10px] text-slate-400">
            <span class="font-mono text-slate-300">{{ formatBytes(item.sizeBytes) }}</span>
            <span>·</span>
            <span>{{ formatShortTime(item.createdAt) }}</span>
          </div>

          <!-- SHA-256 -->
          <div class="mb-2 flex items-center justify-between gap-2 rounded bg-slate-950/70 px-2 py-1 font-mono text-[10px]">
            <span class="truncate text-slate-400" :title="`SHA-256: ${item.sha256}`">
              SHA256: <span class="text-slate-300">{{ shortSha256(item.sha256) }}</span>
            </span>
            <button
              type="button"
              class="shrink-0 rounded border border-slate-700 bg-slate-800 px-1.5 py-0.5 text-[10px] transition hover:bg-slate-700"
              :class="copiedId === item.id ? 'border-emerald-500/40 text-emerald-300' : 'text-slate-300'"
              :title="item.sha256"
              @click="copySha256(item)"
            >
              {{ copiedId === item.id ? '已复制' : '复制' }}
            </button>
          </div>

          <!-- Job Link & Actions -->
          <div class="flex items-center justify-between gap-2">
            <button
              type="button"
              class="min-w-0 truncate font-mono text-[10px] text-sky-400 underline-offset-2 hover:text-sky-300 hover:underline"
              :title="`查看任务 ${item.buildJobId} 的构建日志`"
              @click="emit('openJobLog', item.buildJobId)"
            >
              {{ item.buildJobId }}
            </button>
            <div class="flex shrink-0 items-center gap-1.5">
              <button
                type="button"
                class="rounded border border-emerald-500/40 bg-emerald-500/15 px-2 py-0.5 text-[11px] font-medium text-emerald-300 transition hover:bg-emerald-500/25"
                :title="`将任务 ${item.buildJobId} 的产物目录绑定到 ${item.arch.toUpperCase()} 桌面实例`"
                @click="emit('testInDesktop', item)"
              >
                在桌面中测试
              </button>
              <a
                :href="buildArtifactDownloadUrl(item.id)"
                :download="item.fileName"
                class="rounded border border-sky-500/40 bg-sky-500/15 px-2.5 py-0.5 text-[11px] font-medium text-sky-300 transition hover:bg-sky-500/25"
              >
                下载
              </a>
            </div>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
