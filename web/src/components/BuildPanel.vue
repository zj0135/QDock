<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import {
  buildStatusLabel,
  isBuildJobActive,
  type BuildJobItem,
  type BuildJobStatus,
  type CreateBuildJobRequest,
  type ImageTemplate
} from '../types'
import { formatDuration, formatShortTime } from '../utils'

const props = defineProps<{
  templates: ImageTemplate[]
  jobs: BuildJobItem[]
  activeJobId: string | null
  submitting: boolean
  cancellingJobIds: Record<string, boolean>
  loading: boolean
}>()

const emit = defineEmits<{
  submit: [payload: CreateBuildJobRequest]
  select: [jobId: string]
  cancel: [jobId: string]
  refresh: []
}>()

const selectedArch = ref<string>('arm64')
const selectedTemplateId = ref<string>('')
const command = ref<string>('')
const sourcePath = ref<string>('')
const cpuCores = ref<number>(2)
const memoryMb = ref<number>(2048)
const formError = ref<string | null>(null)
const nowMs = ref<number>(Date.now())

let tickTimer: number | null = null

const userTemplates = computed(() =>
  props.templates.filter((t) => t.mode === 0 && t.isEnabled)
)

const availableArchs = computed(() => {
  const set = new Set(userTemplates.value.map((t) => t.arch))
  return Array.from(set)
})

const filteredTemplates = computed(() =>
  userTemplates.value.filter((t) => t.arch === selectedArch.value)
)

const selectedTemplate = computed(
  () => userTemplates.value.find((t) => t.id === selectedTemplateId.value) ?? null
)

const hasActiveJobs = computed(() => props.jobs.some((j) => isBuildJobActive(j.status)))

function applyTemplateDefaults(tpl: ImageTemplate) {
  selectedTemplateId.value = tpl.id
  cpuCores.value = tpl.defaultCpu
  memoryMb.value = tpl.defaultMemoryMb
}

watch(
  userTemplates,
  (tpls) => {
    if (tpls.length === 0) return
    if (!availableArchs.value.includes(selectedArch.value)) {
      selectedArch.value = availableArchs.value[0]
    }
    if (!filteredTemplates.value.some((t) => t.id === selectedTemplateId.value)) {
      const first = filteredTemplates.value[0]
      if (first) {
        applyTemplateDefaults(first)
      }
    }
  },
  { immediate: true }
)

watch(
  hasActiveJobs,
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

function selectArch(arch: string) {
  selectedArch.value = arch
  const first = filteredTemplates.value[0]
  if (first) {
    applyTemplateDefaults(first)
  } else {
    selectedTemplateId.value = ''
  }
}

function handleTemplateSelect(event: Event) {
  const id = (event.target as HTMLSelectElement).value
  const tpl = filteredTemplates.value.find((t) => t.id === id)
  if (tpl) {
    applyTemplateDefaults(tpl)
  } else {
    selectedTemplateId.value = id
  }
}

function handleSubmit() {
  formError.value = null

  if (!selectedTemplateId.value) {
    formError.value = '请先选择构建模板'
    return
  }

  const trimmedCmd = command.value.trim()
  if (!trimmedCmd) {
    formError.value = '请输入构建命令或脚本'
    return
  }

  const cpu = Number(cpuCores.value)
  const mem = Number(memoryMb.value)
  if (!Number.isInteger(cpu) || cpu < 1 || cpu > 64) {
    formError.value = 'CPU 核数需为 1–64 的整数'
    return
  }
  if (!Number.isFinite(mem) || mem < 256 || mem > 1048576) {
    formError.value = '内存需为 256–1048576 MB 之间的数值'
    return
  }

  emit('submit', {
    templateId: selectedTemplateId.value,
    command: trimmedCmd,
    sourcePath: sourcePath.value.trim() || undefined,
    cpuCores: cpu,
    memoryMb: mem
  })
}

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
</script>

<template>
  <div class="flex min-h-0 flex-1 flex-col">
    <!-- One-Click Build Form -->
    <div class="max-h-[60%] shrink-0 overflow-y-auto border-b border-slate-800 p-3.5">
      <h2 class="mb-2.5 text-xs font-semibold uppercase tracking-wider text-slate-400">
        一键交叉打包任务
      </h2>

      <!-- Arch Selector -->
      <div class="mb-2.5">
        <label class="mb-1 block text-xs text-slate-400">目标架构</label>
        <div class="flex flex-wrap gap-1.5">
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
            @click="selectArch(arch)"
          >
            {{ arch }}
          </button>
        </div>
      </div>

      <!-- Template Selector -->
      <div class="mb-2.5">
        <label for="build-template-select" class="mb-1 block text-xs text-slate-400">
          用户级构建模板
        </label>
        <select
          id="build-template-select"
          :value="selectedTemplateId"
          class="w-full rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
          @change="handleTemplateSelect"
        >
          <option v-for="tpl in filteredTemplates" :key="tpl.id" :value="tpl.id">
            {{ tpl.osName }} {{ tpl.osVersion }}
            {{ tpl.libcType && tpl.libcVersion ? `(${tpl.libcType} ${tpl.libcVersion})` : '' }} —
            {{ tpl.id }}
          </option>
        </select>
        <div
          v-if="selectedTemplate"
          class="mt-1 flex items-center justify-between gap-2 font-mono text-[10px] text-slate-500"
        >
          <span class="truncate" :title="selectedTemplate.imageRef">{{ selectedTemplate.imageRef }}</span>
          <span class="shrink-0">产物目录: /workspace/dist</span>
        </div>
      </div>

      <!-- Build Command -->
      <div class="mb-2.5">
        <label for="build-command-input" class="mb-1 block text-xs text-slate-400">
          构建脚本 / 命令
        </label>
        <textarea
          id="build-command-input"
          v-model="command"
          rows="4"
          placeholder="# 示例 1：验证架构并生成产物&#10;mkdir -p /workspace/dist && uname -a > /workspace/dist/hello.txt&#10;# 示例 2：在挂载源码目录编译并输出到 /workspace/dist&#10;cd /workspace/src && make && cp ./build/app /workspace/dist/"
          class="w-full resize-y rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 font-mono text-xs leading-relaxed text-slate-100 placeholder-slate-500 focus:border-sky-500 focus:outline-none"
        />
      </div>

      <!-- Optional Source Path -->
      <div class="mb-2.5">
        <label for="build-source-path" class="mb-1 block text-xs text-slate-400">
          宿主机源码路径（可选，挂载至 /workspace/src）
        </label>
        <input
          id="build-source-path"
          v-model="sourcePath"
          type="text"
          placeholder="例如 C:\Git\MyApp（留空则无源码挂载）"
          class="w-full rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 font-mono text-xs text-slate-100 placeholder-slate-500 focus:border-sky-500 focus:outline-none"
        />
      </div>

      <!-- CPU & Memory -->
      <div class="mb-2.5 grid grid-cols-2 gap-2">
        <div>
          <label for="build-cpu-input" class="mb-1 block text-xs text-slate-400">CPU 核数</label>
          <input
            id="build-cpu-input"
            v-model.number="cpuCores"
            type="number"
            min="1"
            max="64"
            class="w-full rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
          />
        </div>
        <div>
          <label for="build-mem-input" class="mb-1 block text-xs text-slate-400">内存 (MB)</label>
          <input
            id="build-mem-input"
            v-model.number="memoryMb"
            type="number"
            min="256"
            max="1048576"
            step="256"
            class="w-full rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
          />
        </div>
      </div>

      <div
        v-if="formError"
        class="mb-2.5 rounded border border-rose-500/30 bg-rose-950/50 px-2.5 py-1.5 text-[11px] text-rose-200"
      >
        {{ formError }}
      </div>

      <button
        type="button"
        class="w-full rounded-md bg-sky-600 px-3 py-2 text-xs font-medium text-white transition hover:bg-sky-500 disabled:cursor-not-allowed disabled:opacity-50"
        :disabled="submitting || !selectedTemplateId"
        @click="handleSubmit"
      >
        {{ submitting ? '正在提交构建...' : '开始构建' }}
      </button>
    </div>

    <!-- Build Jobs History / Running List -->
    <div class="flex min-h-0 flex-1 flex-col p-3.5">
      <div class="mb-2 flex items-center justify-between">
        <h2 class="text-xs font-semibold uppercase tracking-wider text-slate-400">
          构建任务 ({{ jobs.length }})
        </h2>
        <button
          type="button"
          class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-[11px] text-slate-300 hover:bg-slate-700 disabled:opacity-50"
          :disabled="loading"
          @click="emit('refresh')"
        >
          刷新
        </button>
      </div>

      <div
        v-if="jobs.length === 0"
        class="rounded-md border border-dashed border-slate-800 p-4 text-center text-xs text-slate-500"
      >
        暂无构建任务，在上方填写命令并点击“开始构建”
      </div>

      <div v-else class="space-y-2 overflow-y-auto pr-1">
        <div
          v-for="job in jobs"
          :key="job.id"
          class="cursor-pointer rounded-md border p-2.5 transition"
          :class="
            activeJobId === job.id
              ? 'border-sky-500 bg-sky-500/10'
              : 'border-slate-800 bg-slate-900/60 hover:border-slate-700'
          "
          @click="emit('select', job.id)"
        >
          <div class="mb-1 flex items-center justify-between gap-2">
            <span class="truncate font-mono text-[11px] font-medium text-slate-100" :title="job.id">
              {{ job.id }}
            </span>
            <span
              class="shrink-0 rounded px-1.5 py-0.5 text-[10px] font-medium"
              :class="statusBadgeClass(job.status)"
            >
              {{ buildStatusLabel(job.status) }}
            </span>
          </div>

          <div class="mb-1 flex flex-wrap items-center gap-1.5 font-mono text-[10px] text-slate-400">
            <span class="rounded bg-slate-800 px-1 py-0.5 uppercase text-slate-300">
              {{ job.arch }}
            </span>
            <span class="truncate" :title="job.template?.name || job.templateId">
              {{ job.template ? `${job.template.osName} ${job.template.osVersion}` : job.templateId }}
            </span>
          </div>

          <div
            class="mb-1.5 truncate font-mono text-[10px] text-slate-500"
            :title="job.command"
          >
            $ {{ job.command }}
          </div>

          <div class="flex items-center justify-between gap-2 text-[10px] text-slate-400">
            <div class="flex flex-wrap items-center gap-2">
              <span :title="job.startedAt">{{ formatShortTime(job.startedAt) }}</span>
              <span>耗时 {{ formatDuration(job.startedAt, job.finishedAt, nowMs) }}</span>
              <span v-if="job.exitCode !== null && job.exitCode !== undefined">
                退出码 {{ job.exitCode }}
              </span>
              <span
                v-if="job.artifactCount > 0"
                class="rounded bg-emerald-500/15 px-1.5 py-0.2 text-emerald-300"
              >
                {{ job.artifactCount }} 产物
              </span>
            </div>

            <button
              v-if="isBuildJobActive(job.status)"
              type="button"
              class="shrink-0 rounded border border-rose-500/30 bg-rose-500/10 px-2 py-0.5 text-[10px] text-rose-300 hover:bg-rose-500/20 disabled:cursor-not-allowed disabled:opacity-50"
              :disabled="!!cancellingJobIds[job.id]"
              @click.stop="emit('cancel', job.id)"
            >
              {{ cancellingJobIds[job.id] ? '取消中...' : '取消构建' }}
            </button>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
