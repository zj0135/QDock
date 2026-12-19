<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { api } from './api'
import TerminalPane from './components/TerminalPane.vue'
import {
  statusLabel,
  type HealthResponse,
  type ImageTemplate,
  type InstanceItem,
  type TemplateStatusResponse
} from './types'

const health = ref<HealthResponse | null>(null)
const templates = ref<ImageTemplate[]>([])
const instances = ref<InstanceItem[]>([])

const selectedArch = ref<string>('arm64')
const selectedTemplateId = ref<string>('')
const cpuCores = ref<number>(2)
const memoryMb = ref<number>(2048)
const sourceHostPath = ref<string>('')

const activeInstanceId = ref<string | null>(null)
const sidebarOpen = ref(true)
const creating = ref(false)
const loading = ref(false)
const pullingTemplateId = ref<string | null>(null)
const templateStatus = ref<Record<string, TemplateStatusResponse>>({})
const errorMessage = ref<string | null>(null)

const availableArchs = computed(() => {
  const set = new Set(templates.value.filter((t) => t.mode === 0).map((t) => t.arch))
  return Array.from(set)
})

const filteredTemplates = computed(() =>
  templates.value.filter((t) => t.mode === 0 && t.arch === selectedArch.value)
)

const selectedTemplate = computed(
  () => templates.value.find((t) => t.id === selectedTemplateId.value) ?? null
)

const selectedTemplateStatus = computed(() =>
  selectedTemplateId.value ? templateStatus.value[selectedTemplateId.value] ?? null : null
)

const isPulling = computed(() => pullingTemplateId.value !== null)

const activeInstance = computed(
  () => instances.value.find((i) => i.id === activeInstanceId.value) ?? null
)

function errorText(err: unknown): string {
  return err instanceof Error ? err.message : String(err)
}

async function refreshTemplateStatus(id: string) {
  try {
    const status = await api.getTemplateStatus(id)
    templateStatus.value = { ...templateStatus.value, [id]: status }
  } catch (err) {
    templateStatus.value = {
      ...templateStatus.value,
      [id]: {
        templateId: id,
        mode: 0,
        imageRef: '',
        ready: false,
        error: errorText(err)
      }
    }
  }
}

async function refreshAll() {
  loading.value = true
  errorMessage.value = null
  try {
    const [h, tpls, insts] = await Promise.all([
      api.getHealth(),
      api.getTemplates(),
      api.getInstances()
    ])
    health.value = h
    templates.value = tpls
    instances.value = insts

    if (!filteredTemplates.value.some((t) => t.id === selectedTemplateId.value)) {
      const first = filteredTemplates.value[0]
      if (first) {
        selectTemplate(first)
      }
    }

    if (activeInstanceId.value && !insts.some((i) => i.id === activeInstanceId.value)) {
      activeInstanceId.value = null
    }
  } catch (err) {
    errorMessage.value = errorText(err)
  } finally {
    loading.value = false
  }
}

function selectArch(arch: string) {
  selectedArch.value = arch
  const first = filteredTemplates.value[0]
  if (first) {
    selectTemplate(first)
  }
}

function selectTemplate(tpl: ImageTemplate) {
  selectedTemplateId.value = tpl.id
  cpuCores.value = tpl.defaultCpu
  memoryMb.value = tpl.defaultMemoryMb
  void refreshTemplateStatus(tpl.id)
}

async function handlePullTemplate(id: string) {
  if (pullingTemplateId.value) return
  pullingTemplateId.value = id
  errorMessage.value = null
  try {
    await api.pullTemplateImage(id)
  } catch (err) {
    errorMessage.value = errorText(err)
  } finally {
    await refreshTemplateStatus(id)
    pullingTemplateId.value = null
  }
}

function handlePullSelectedTemplate() {
  if (selectedTemplateId.value) {
    void handlePullTemplate(selectedTemplateId.value)
  }
}

async function handleCreateInstance() {
  if (!selectedTemplateId.value) return

  const cpu = Number(cpuCores.value)
  const memory = Number(memoryMb.value)
  if (!Number.isInteger(cpu) || cpu < 1 || cpu > 64) {
    errorMessage.value = 'CPU 核数需为 1–64 的整数'
    return
  }
  if (!Number.isFinite(memory) || memory < 256 || memory > 1048576) {
    errorMessage.value = '内存需为 256–1048576 MB 之间的数值'
    return
  }

  const templateId = selectedTemplateId.value
  creating.value = true
  errorMessage.value = null
  try {
    const status = templateStatus.value[templateId]
    if (!status || !status.ready) {
      pullingTemplateId.value = templateId
      await api.pullTemplateImage(templateId)
      pullingTemplateId.value = null
      await refreshTemplateStatus(templateId)
    }

    const created = await api.createInstance({
      templateId,
      cpuCores: cpu,
      memoryMb: memory,
      sourceHostPath: sourceHostPath.value.trim() || undefined
    })
    instances.value.unshift(created)
    activeInstanceId.value = created.id
  } catch (err) {
    const message = errorText(err)
    pullingTemplateId.value = null
    await refreshAll()
    errorMessage.value = message
  } finally {
    creating.value = false
    pullingTemplateId.value = null
  }
}

async function handleStart(id: string) {
  errorMessage.value = null
  try {
    const updated = await api.startInstance(id)
    const idx = instances.value.findIndex((i) => i.id === id)
    if (idx >= 0) instances.value[idx] = updated
    activeInstanceId.value = id
  } catch (err) {
    const message = errorText(err)
    await refreshAll()
    errorMessage.value = message
  }
}

async function handleStop(id: string) {
  errorMessage.value = null
  try {
    const updated = await api.stopInstance(id)
    const idx = instances.value.findIndex((i) => i.id === id)
    if (idx >= 0) instances.value[idx] = updated
  } catch (err) {
    const message = errorText(err)
    await refreshAll()
    errorMessage.value = message
  }
}

async function handleDestroy(id: string) {
  errorMessage.value = null
  try {
    await api.destroyInstance(id)
    instances.value = instances.value.filter((i) => i.id !== id)
    if (activeInstanceId.value === id) {
      activeInstanceId.value = null
    }
  } catch (err) {
    errorMessage.value = errorText(err)
  }
}

onMounted(() => {
  void refreshAll()
})
</script>

<template>
  <div class="flex h-screen flex-col bg-slate-950 text-slate-100">
    <!-- Top Header -->
    <header class="flex h-12 shrink-0 items-center justify-between border-b border-slate-800 bg-slate-900/80 px-4">
      <div class="flex items-center gap-3">
        <button
          type="button"
          class="flex h-7 w-7 items-center justify-center rounded border border-slate-700 bg-slate-800/80 text-slate-300 transition hover:bg-slate-700 hover:text-white"
          :title="sidebarOpen ? '折叠左侧面板' : '展开左侧面板'"
          @click="sidebarOpen = !sidebarOpen"
        >
          <svg
            xmlns="http://www.w3.org/2000/svg"
            viewBox="0 0 20 20"
            fill="currentColor"
            class="h-4 w-4 transition-transform"
            :class="sidebarOpen ? '' : 'rotate-180'"
          >
            <path
              fill-rule="evenodd"
              d="M12.79 5.23a.75.75 0 0 1-.02 1.06L8.832 10l3.938 3.71a.75.75 0 1 1-1.04 1.08l-4.5-4.25a.75.75 0 0 1 0-1.08l4.5-4.25a.75.75 0 0 1 1.06.02Z"
              clip-rule="evenodd"
            />
          </svg>
        </button>
        <span class="text-base font-semibold tracking-tight text-sky-400">QDock</span>
        <span class="rounded bg-slate-800 px-2 py-0.5 text-xs text-slate-400">
          多架构仿真与交叉打包工作台
        </span>
      </div>
      <div class="flex items-center gap-3 text-xs">
        <div
          v-if="health"
          class="flex items-center gap-2 rounded-full border px-2.5 py-1"
          :class="
            health.docker.connected
              ? 'border-emerald-500/30 bg-emerald-500/10 text-emerald-300'
              : 'border-amber-500/30 bg-amber-500/10 text-amber-300'
          "
        >
          <span
            class="h-2 w-2 rounded-full"
            :class="health.docker.connected ? 'bg-emerald-400' : 'bg-amber-400'"
          />
          <span v-if="health.docker.connected">
            Docker {{ health.docker.version }} ({{ health.docker.arch }})
          </span>
          <span v-else>Docker 未连接</span>
        </div>
        <button
          type="button"
          class="rounded border border-slate-700 bg-slate-800 px-2.5 py-1 text-slate-200 hover:bg-slate-700 disabled:opacity-50"
          :disabled="loading"
          @click="refreshAll"
        >
          刷新
        </button>
      </div>
    </header>

    <!-- Error Banner -->
    <div
      v-if="errorMessage"
      class="flex items-center justify-between border-b border-rose-500/30 bg-rose-950/60 px-4 py-2 text-xs text-rose-200"
    >
      <span>{{ errorMessage }}</span>
      <button type="button" class="text-rose-300 hover:text-white" @click="errorMessage = null">
        关闭
      </button>
    </div>

    <!-- Main Split Workspace -->
    <div class="flex min-h-0 flex-1">
      <!-- Left Sidebar -->
      <aside
        v-show="sidebarOpen"
        class="flex w-88 shrink-0 flex-col border-r border-slate-800 bg-slate-900/40"
      >
        <!-- Create Form -->
        <div class="border-b border-slate-800 p-4">
          <h2 class="mb-3 text-xs font-semibold uppercase tracking-wider text-slate-400">
            交叉打包环境（用户级容器）
          </h2>

          <!-- Arch selector -->
          <div class="mb-3">
            <label class="mb-1.5 block text-xs text-slate-400">目标架构</label>
            <div class="flex flex-wrap gap-1.5">
              <button
                v-for="arch in availableArchs"
                :key="arch"
                type="button"
                class="rounded-md border px-2.5 py-1 text-xs font-medium uppercase transition"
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

          <!-- Template list with glibc/musl badges -->
          <div class="mb-3">
            <label class="mb-1.5 block text-xs text-slate-400">系统镜像（含 libc 版本）</label>
            <div class="max-h-44 space-y-1.5 overflow-y-auto pr-1">
              <button
                v-for="tpl in filteredTemplates"
                :key="tpl.id"
                type="button"
                class="flex w-full items-center justify-between rounded-md border px-2.5 py-2 text-left transition"
                :class="
                  selectedTemplateId === tpl.id
                    ? 'border-sky-500 bg-sky-500/15 text-slate-100'
                    : 'border-slate-800 bg-slate-900/70 text-slate-300 hover:border-slate-700'
                "
                @click="selectTemplate(tpl)"
              >
                <div class="min-w-0">
                  <div class="truncate text-xs font-medium">{{ tpl.osName }} {{ tpl.osVersion }}</div>
                  <div class="truncate font-mono text-[11px] text-slate-400">{{ tpl.imageRef }}</div>
                </div>
                <span
                  v-if="tpl.libcType && tpl.libcVersion"
                  class="ml-2 shrink-0 rounded px-1.5 py-0.5 font-mono text-[10px]"
                  :class="
                    tpl.libcType === 'glibc'
                      ? 'bg-indigo-500/20 text-indigo-300'
                      : 'bg-teal-500/20 text-teal-300'
                  "
                >
                  {{ tpl.libcType }} {{ tpl.libcVersion }}
                </span>
              </button>
            </div>
          </div>

          <!-- Template image readiness -->
          <div
            v-if="selectedTemplate"
            class="mb-3 flex items-center justify-between gap-2 rounded-md border border-slate-800 bg-slate-900/60 px-2.5 py-1.5 text-[11px]"
          >
            <div class="flex min-w-0 items-center gap-1.5">
              <span
                class="h-1.5 w-1.5 shrink-0 rounded-full"
                :class="selectedTemplateStatus?.ready ? 'bg-emerald-400' : 'bg-amber-400'"
              />
              <span
                class="truncate text-slate-300"
                :title="selectedTemplateStatus?.error ?? undefined"
              >
                {{
                  selectedTemplateStatus?.error
                    ? '镜像状态检查失败'
                    : selectedTemplateStatus?.ready
                      ? '镜像已就绪'
                      : '本地尚未拉取镜像'
                }}
              </span>
            </div>
            <button
              type="button"
              class="shrink-0 rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-slate-200 hover:bg-slate-700 disabled:opacity-50"
              :disabled="isPulling || creating"
              @click="handlePullSelectedTemplate"
            >
              {{ pullingTemplateId === selectedTemplateId ? '拉取中...' : '拉取镜像' }}
            </button>
          </div>

          <!-- CPU & Memory -->
          <div class="mb-3 grid grid-cols-2 gap-2">
            <div>
              <label class="mb-1 block text-xs text-slate-400">CPU 核数</label>
              <input
                v-model.number="cpuCores"
                type="number"
                min="1"
                max="64"
                class="w-full rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
              />
            </div>
            <div>
              <label class="mb-1 block text-xs text-slate-400">内存 (MB)</label>
              <input
                v-model.number="memoryMb"
                type="number"
                min="256"
                max="1048576"
                step="256"
                class="w-full rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
              />
            </div>
          </div>

          <!-- Source Host Path -->
          <div class="mb-3">
            <label class="mb-1 block text-xs text-slate-400">宿主机源码路径（可选，挂载至 /workspace/src）</label>
            <input
              v-model="sourceHostPath"
              type="text"
              placeholder="例如 C:\Git\MyApp"
              class="w-full rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 font-mono text-xs text-slate-100 placeholder-slate-500 focus:border-sky-500 focus:outline-none"
            />
          </div>

          <button
            type="button"
            class="w-full rounded-md bg-sky-600 px-3 py-2 text-xs font-medium text-white transition hover:bg-sky-500 disabled:cursor-not-allowed disabled:opacity-50"
            :disabled="creating || !selectedTemplateId"
            @click="handleCreateInstance"
          >
            {{
              creating
                ? isPulling
                  ? '正在拉取镜像...'
                  : '正在拉起容器...'
                : '启动交叉打包终端'
            }}
          </button>
        </div>

        <!-- Instance List -->
        <div class="flex min-h-0 flex-1 flex-col p-4">
          <div class="mb-2 flex items-center justify-between">
            <h2 class="text-xs font-semibold uppercase tracking-wider text-slate-400">
              运行实例 ({{ instances.length }})
            </h2>
          </div>

          <div v-if="instances.length === 0" class="rounded-md border border-dashed border-slate-800 p-4 text-center text-xs text-slate-500">
            暂无实例，在上方选择模板并点击启动
          </div>

          <div v-else class="space-y-2 overflow-y-auto pr-1">
            <div
              v-for="inst in instances"
              :key="inst.id"
              class="cursor-pointer rounded-md border p-2.5 transition"
              :class="
                activeInstanceId === inst.id
                  ? 'border-sky-500 bg-sky-500/10'
                  : 'border-slate-800 bg-slate-900/60 hover:border-slate-700'
              "
              @click="activeInstanceId = inst.id"
            >
              <div class="mb-1 flex items-center justify-between gap-2">
                <span class="truncate text-xs font-medium text-slate-100">{{ inst.name }}</span>
                <span
                  class="shrink-0 rounded px-1.5 py-0.5 text-[10px] font-medium"
                  :class="
                    inst.status === 3
                      ? 'bg-emerald-500/20 text-emerald-300'
                      : inst.status === 7
                        ? 'bg-rose-500/20 text-rose-300'
                        : 'bg-slate-700 text-slate-300'
                  "
                >
                  {{ statusLabel(inst.status) }}
                </span>
              </div>
              <div class="mb-2 flex items-center gap-2 font-mono text-[11px] text-slate-400">
                <span class="uppercase">{{ inst.arch }}</span>
                <span>·</span>
                <span>{{ inst.cpuCores }}C / {{ inst.memoryMb }}MB</span>
              </div>
              <div
                v-if="inst.status === 7 && inst.lastError"
                class="mb-2 break-words rounded bg-rose-500/10 px-1.5 py-1 text-[10px] leading-snug text-rose-300"
              >
                {{ inst.lastError }}
              </div>
              <div class="flex items-center gap-1.5">
                <button
                  v-if="inst.status === 5"
                  type="button"
                  class="rounded border border-emerald-500/30 bg-emerald-500/10 px-2 py-0.5 text-[11px] text-emerald-300 hover:bg-emerald-500/20"
                  @click.stop="handleStart(inst.id)"
                >
                  启动
                </button>
                <button
                  v-if="inst.status === 3"
                  type="button"
                  class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-[11px] text-slate-200 hover:bg-slate-700"
                  @click.stop="handleStop(inst.id)"
                >
                  停止
                </button>
                <button
                  type="button"
                  class="rounded border border-rose-500/30 bg-rose-500/10 px-2 py-0.5 text-[11px] text-rose-300 hover:bg-rose-500/20"
                  @click.stop="handleDestroy(inst.id)"
                >
                  销毁
                </button>
              </div>
            </div>
          </div>
        </div>
      </aside>

      <!-- Right Workspace -->
      <main class="flex min-w-0 flex-1 flex-col">
        <div
          v-if="activeInstance"
          class="flex shrink-0 items-center justify-between gap-3 border-b border-slate-800 bg-slate-900/40 px-3 py-1.5 text-[11px] text-slate-400"
        >
          <div class="flex min-w-0 items-center gap-2">
            <span class="truncate font-medium text-slate-200">{{ activeInstance.name }}</span>
            <span class="shrink-0 rounded bg-slate-800 px-1.5 py-0.5 font-mono uppercase">
              {{ activeInstance.arch }}
            </span>
            <span class="shrink-0">{{ statusLabel(activeInstance.status) }}</span>
          </div>
          <div class="flex min-w-0 items-center gap-1.5">
            <span class="shrink-0 text-slate-500">产物目录</span>
            <span class="truncate font-mono text-slate-300" :title="activeInstance.artifactHostPath">
              {{ activeInstance.artifactHostPath || '—' }}
            </span>
          </div>
        </div>

        <template v-if="activeInstance && activeInstance.status === 3">
          <TerminalPane :instance-id="activeInstance.id" />
        </template>
        <div v-else class="flex flex-1 flex-col items-center justify-center p-8 text-center">
          <div class="mb-2 text-sm font-medium text-slate-300">
            {{ activeInstance ? `实例当前状态：${statusLabel(activeInstance.status)}` : '未选择运行中的实例' }}
          </div>
          <p class="max-w-md text-xs text-slate-500">
            在左侧选择目标架构与系统镜像（支持按 glibc / musl 版本筛选），点击“启动交叉打包终端”即可在此处直连异构容器交互终端。
          </p>
        </div>
      </main>
    </div>
  </div>
</template>
