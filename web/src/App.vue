<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { HubConnection } from '@microsoft/signalr'
import { api, ApiError, clearSessionToken, setSessionToken } from './api'
import { createWorkspaceConnection } from './realtime'
import ArtifactPanel from './components/ArtifactPanel.vue'
import BuildLogPane from './components/BuildLogPane.vue'
import BuildPanel from './components/BuildPanel.vue'
import DesktopPane from './components/DesktopPane.vue'
import TerminalPane from './components/TerminalPane.vue'
import ToastContainer from './components/ToastContainer.vue'
import {
  isBuildJobActive,
  statusLabel,
  type ArtifactItem,
  type BuildJobItem,
  type BuildJobStatusChangedEvent,
  type BuildLogReceivedEvent,
  type CreateBuildJobRequest,
  type HealthResponse,
  type HostMetricsUpdatedEvent,
  type ImageTemplate,
  type InstanceItem,
  type InstanceStatusChangedEvent,
  type RealtimeConnectionState,
  type RuntimeMode,
  type SerialLogReceivedEvent,
  type TemplatePullAcceptedResponse,
  type TemplatePullProgressEvent,
  type TemplatePullStatus,
  type TemplateStatusResponse,
  type ToastItem,
  type ToastKind
} from './types'

interface PullUiState {
  status: TemplatePullStatus
  progress: number
  message?: string | null
  error?: string | null
}

interface BuildLogBuffer {
  lines: string[]
  truncated: boolean
  loaded: boolean
}

interface SerialLogBuffer {
  lines: string[]
  truncated: boolean
}

interface BoundArtifactInfo {
  buildJobId: string
  arch: string
  fileName: string
  relativePath: string
}

type LeftSidebarTab = 'instances' | 'builds' | 'artifacts'
type RightWorkspaceTab = 'desktop' | 'terminal' | 'build-log'

const MAX_LOG_LINES = 5000
const MAX_SERIAL_LOG_LINES = 3000
const DEFAULT_LOG_TAIL = 2000
const MAX_TOASTS = 5

const health = ref<HealthResponse | null>(null)
const templates = ref<ImageTemplate[]>([])
const instances = ref<InstanceItem[]>([])
const buildJobs = ref<BuildJobItem[]>([])
const artifacts = ref<ArtifactItem[]>([])
const totalArtifactCount = ref<number>(0)
const discoveredArtifactArchs = ref<string[]>([])

const leftTab = ref<LeftSidebarTab>('instances')
const rightTab = ref<RightWorkspaceTab>('terminal')
const sidebarOpen = ref(true)
const createFormRef = ref<HTMLDivElement | null>(null)

const selectedMode = ref<RuntimeMode>(0)
const selectedArch = ref<string>('arm64')
const selectedTemplateId = ref<string>('')
const cpuCores = ref<number>(2)
const memoryMb = ref<number>(2048)
const sourceHostPath = ref<string>('')
const boundArtifact = ref<BoundArtifactInfo | null>(null)

const activeInstanceId = ref<string | null>(null)
const activeJobId = ref<string | null>(null)

const artifactFilterArch = ref<string>('')
const artifactFilterJobId = ref<string>('')

const creating = ref(false)
const submittingBuild = ref(false)
const loading = ref(false)
const loadingBuilds = ref(false)
const loadingArtifacts = ref(false)
const loadingLogJobId = ref<string | null>(null)

const templateStatus = ref<Record<string, TemplateStatusResponse>>({})
const pullStates = ref<Record<string, PullUiState>>({})
const busyInstanceIds = ref<Record<string, boolean>>({})
const cancellingJobIds = ref<Record<string, boolean>>({})
const buildLogBuffers = ref<Record<string, BuildLogBuffer>>({})
const serialLogBuffers = ref<Record<string, SerialLogBuffer>>({})
const jobArtifactsMap = ref<Record<string, ArtifactItem[]>>({})

const signalrState = ref<RealtimeConnectionState>('disconnected')
const hostMetrics = ref<HostMetricsUpdatedEvent | null>(null)
const errorMessage = ref<string | null>(null)
const authRequired = ref(false)
const tokenInput = ref('')
const tokenError = ref<string | null>(null)
const unlocking = ref(false)
const toasts = ref<ToastItem[]>([])

const pullPollTimers = new Map<string, number>()
const toastTimers = new Map<number, number>()
const pendingRealtimeLines = new Map<string, string[]>()
const logLoadSequence = new Map<string, number>()

let nextToastId = 1
let hubConnection: HubConnection | null = null
let disposed = false
let instancesRefreshPending = false
let buildsRefreshPending = false
let artifactFilterTimer: number | null = null

const availableArchs = computed(() => {
  const set = new Set(templates.value.filter((t) => t.isEnabled).map((t) => t.arch))
  return Array.from(set)
})

const isSystemMode = computed(() => selectedMode.value === 1)

const artifactArchOptions = computed(() => {
  const set = new Set<string>([
    ...availableArchs.value,
    ...discoveredArtifactArchs.value,
    ...artifacts.value.map((a) => a.arch)
  ])
  return Array.from(set)
})

const filteredTemplates = computed(() =>
  templates.value.filter((t) => t.isEnabled && t.mode === selectedMode.value && t.arch === selectedArch.value)
)

const selectedTemplate = computed(
  () => templates.value.find((t) => t.id === selectedTemplateId.value) ?? null
)

const selectedTemplateStatus = computed(() =>
  selectedTemplateId.value ? templateStatus.value[selectedTemplateId.value] ?? null : null
)

const selectedPullState = computed(() =>
  selectedTemplateId.value ? pullStates.value[selectedTemplateId.value] ?? null : null
)

const selectedPulling = computed(() => !isSystemMode.value && selectedPullState.value?.status === 'pulling')
const isPulling = computed(() => selectedPulling.value)

const isSelectedSystemTemplateReady = computed(() => {
  if (!isSystemMode.value) return true
  if (!selectedTemplate.value) return false
  return selectedTemplateStatus.value?.ready === true
})

const canCreateInstance = computed(() => {
  if (creating.value || !selectedTemplateId.value) return false
  if (isSystemMode.value) {
    return isSelectedSystemTemplateReady.value
  }
  return true
})

const selectedTemplateStatusText = computed(() => {
  const status = selectedTemplateStatus.value
  if (selectedTemplate.value?.mode === 1) {
    if (!status) return '正在检查基础盘...'
    if (status.error) return '基础盘状态检查失败'
    if (status.ready) return '基础盘已就绪'
    return '基础盘缺失，请先准备后再创建'
  }
  const pull = selectedPullState.value
  if (pull?.status === 'pulling') {
    const percent = pull.progress > 0 ? ` ${Math.round(pull.progress)}%` : ''
    const detail = pull.message ? ` · ${pull.message}` : ''
    return `拉取中${percent}${detail}`
  }
  if (status?.error) return '镜像状态检查失败'
  if (status?.ready) return '镜像已就绪'
  if (pull?.status === 'failed') {
    return `拉取失败：${pull.error || pull.message || '未知错误'}`
  }
  return '本地尚未拉取镜像'
})

const selectedTemplateDotClass = computed(() => {
  if (selectedTemplate.value?.mode === 1) {
    const status = selectedTemplateStatus.value
    if (!status) return 'bg-slate-400 animate-pulse'
    if (status.ready) return 'bg-emerald-400'
    return 'bg-rose-400'
  }
  const pull = selectedPullState.value
  if (pull?.status === 'pulling') return 'bg-amber-400 animate-pulse'
  if (selectedTemplateStatus.value?.ready) return 'bg-emerald-400'
  if (pull?.status === 'failed') return 'bg-rose-400'
  return 'bg-amber-400'
})

const activeInstance = computed(
  () => instances.value.find((i) => i.id === activeInstanceId.value) ?? null
)

const activeSerialBuffer = computed<SerialLogBuffer>(() => {
  if (!activeInstanceId.value) {
    return { lines: [], truncated: false }
  }
  return serialLogBuffers.value[activeInstanceId.value] ?? { lines: [], truncated: false }
})

const boundArtifactDisplayDir = computed(() => {
  if (!boundArtifact.value) return ''
  const root = health.value?.dataRoot?.replace(/[\\/]+$/, '')
  if (!root) return `artifacts/${boundArtifact.value.buildJobId}`
  const sep = root.includes('\\') ? '\\' : '/'
  return `${root}${sep}artifacts${sep}${boundArtifact.value.buildJobId}`
})

const activeJob = computed(
  () => buildJobs.value.find((j) => j.id === activeJobId.value) ?? null
)

const activeLogBuffer = computed<BuildLogBuffer>(() => {
  if (!activeJobId.value) {
    return { lines: [], truncated: false, loaded: false }
  }
  return buildLogBuffers.value[activeJobId.value] ?? { lines: [], truncated: false, loaded: false }
})

const activeJobArtifacts = computed<ArtifactItem[]>(() => {
  if (!activeJobId.value) return []
  const cached = jobArtifactsMap.value[activeJobId.value]
  if (cached && cached.length > 0) return cached
  return artifacts.value.filter((a) => a.buildJobId === activeJobId.value)
})

const runningInstanceCount = computed(
  () => instances.value.filter((i) => i.status === 3).length
)

// 与后端 HostQuotaGuard 活跃口径一致：Provisioning / Starting / Running / Stopping
const activeInstanceCount = computed(
  () => instances.value.filter((i) => i.status === 1 || i.status === 2 || i.status === 3 || i.status === 4).length
)

const hostMetricsDisplay = computed(() => {
  const m = hostMetrics.value
  if (!m) return null
  const cpu = Math.min(100, Math.max(0, m.cpuUsage))
  const totalMb = Math.max(0, m.memTotalMb)
  const usedMb = totalMb > 0 ? Math.min(totalMb, Math.max(0, m.memUsedMb)) : 0
  const availMb = Math.max(0, totalMb - usedMb)
  const availRatio = totalMb > 0 ? availMb / totalMb : 1
  const usedRatio = totalMb > 0 ? usedMb / totalMb : 0
  const totalGb = (totalMb / 1024).toFixed(1)
  const usedGb = (usedMb / 1024).toFixed(1)
  const availGb = (availMb / 1024).toFixed(1)
  const usedPct = (usedRatio * 100).toFixed(1)

  let cpuClass = 'border-slate-700/80 bg-slate-800/70 text-slate-300'
  if (cpu >= 90) {
    cpuClass = 'border-rose-500/40 bg-rose-500/10 text-rose-300'
  } else if (cpu >= 75) {
    cpuClass = 'border-amber-500/40 bg-amber-500/10 text-amber-300'
  }

  let memClass = 'border-slate-700/80 bg-slate-800/70 text-slate-300'
  if (totalMb > 0 && availRatio < 0.05) {
    memClass = 'border-rose-500/40 bg-rose-500/10 text-rose-300'
  } else if (totalMb > 0 && availRatio < 0.15) {
    memClass = 'border-amber-500/40 bg-amber-500/10 text-amber-300'
  }

  return {
    cpuText: `CPU ${cpu.toFixed(1)}%`,
    cpuClass,
    cpuTitle: `宿主机 CPU 使用率：${cpu.toFixed(1)}%（每 3 秒采样）`,
    memText: totalMb > 0 ? `内存余量 ${availGb} / ${totalGb} GB` : '内存余量 —',
    memClass,
    memTitle: totalMb > 0
      ? `宿主机内存：已用 ${usedGb} / ${totalGb} GB（${usedPct}%），可用余量 ${availGb} GB`
      : '未能读取宿主机内存总量'
  }
})

const activeBuildCount = computed(
  () => buildJobs.value.filter((j) => isBuildJobActive(j.status)).length
)

const signalrBadge = computed(() => {
  switch (signalrState.value) {
    case 'connected':
      return {
        label: '实时通道已连接',
        pillClass: 'border-emerald-500/30 bg-emerald-500/10 text-emerald-300',
        dotClass: 'bg-emerald-400'
      }
    case 'reconnecting':
      return {
        label: '实时通道重连中',
        pillClass: 'border-amber-500/30 bg-amber-500/10 text-amber-300',
        dotClass: 'bg-amber-400 animate-pulse'
      }
    default:
      return {
        label: '实时通道未连接',
        pillClass: 'border-rose-500/30 bg-rose-500/10 text-rose-300',
        dotClass: 'bg-rose-400'
      }
  }
})

function errorText(err: unknown): string {
  return err instanceof Error ? err.message : String(err)
}

const sleep = (ms: number) => new Promise<void>((resolve) => window.setTimeout(resolve, ms))

function pushToast(kind: ToastKind, title: string, detail?: string, durationMs = 5500) {
  const id = nextToastId++
  const item: ToastItem = { id, kind, title, detail }
  const next = [item, ...toasts.value]
  if (next.length > MAX_TOASTS) {
    const removed = next.splice(MAX_TOASTS)
    for (const r of removed) {
      const t = toastTimers.get(r.id)
      if (t !== undefined) {
        window.clearTimeout(t)
        toastTimers.delete(r.id)
      }
    }
  }
  toasts.value = next

  if (durationMs > 0) {
    const timer = window.setTimeout(() => {
      dismissToast(id)
    }, durationMs)
    toastTimers.set(id, timer)
  }
}

function dismissToast(id: number) {
  const timer = toastTimers.get(id)
  if (timer !== undefined) {
    window.clearTimeout(timer)
    toastTimers.delete(id)
  }
  toasts.value = toasts.value.filter((t) => t.id !== id)
}

function isIdleAutoStopMessage(message?: string | null): boolean {
  if (!message) return false
  const lower = message.toLowerCase()
  return message.includes('空闲') || message.includes('自动停止') || lower.includes('idle')
}

function mergeLogLines(
  history: string[],
  realtime: string[],
  maxLines: number
): { lines: string[]; trimmed: boolean } {
  let combined: string[]
  if (realtime.length === 0) {
    combined = history.slice()
  } else {
    let overlap = 0
    const maxOverlap = Math.min(history.length, realtime.length)
    for (let k = maxOverlap; k >= 1; k--) {
      let match = true
      for (let i = 0; i < k; i++) {
        if (history[history.length - k + i] !== realtime[i]) {
          match = false
          break
        }
      }
      if (match) {
        overlap = k
        break
      }
    }

    if (overlap > 0) {
      combined = [...history, ...realtime.slice(overlap)]
    } else {
      const windowStart = Math.max(0, history.length - realtime.length - 32)
      let contained = false
      for (let start = history.length - realtime.length; start >= windowStart; start--) {
        let match = true
        for (let i = 0; i < realtime.length; i++) {
          if (history[start + i] !== realtime[i]) {
            match = false
            break
          }
        }
        if (match) {
          contained = true
          break
        }
      }
      combined = contained ? history.slice() : [...history, ...realtime]
    }
  }

  if (combined.length > maxLines) {
    return { lines: combined.slice(combined.length - maxLines), trimmed: true }
  }
  return { lines: combined, trimmed: false }
}

function startPullPolling(id: string) {
  if (pullPollTimers.has(id)) return
  const timer = window.setInterval(() => {
    void pollPullStatus(id)
  }, 1500)
  pullPollTimers.set(id, timer)
}

function stopPullPolling(id: string) {
  const timer = pullPollTimers.get(id)
  if (timer !== undefined) {
    window.clearInterval(timer)
    pullPollTimers.delete(id)
  }
}

async function pollPullStatus(id: string) {
  try {
    const status = await api.getTemplateStatus(id)
    applyTemplateStatus(id, status)
    if (status.pullStatus !== 'pulling') {
      stopPullPolling(id)
    }
  } catch {
    // 轮询失败时保留当前状态，等待下一轮或 SignalR 事件
  }
}

function applyPullSnapshot(
  id: string,
  snapshot: {
    status: TemplatePullStatus
    progress?: number
    message?: string | null
    error?: string | null
  }
) {
  pullStates.value = {
    ...pullStates.value,
    [id]: {
      status: snapshot.status,
      progress: snapshot.progress ?? 0,
      message: snapshot.message ?? null,
      error: snapshot.error ?? (snapshot.status === 'failed' ? snapshot.message ?? null : null)
    }
  }
  if (snapshot.status === 'pulling') {
    startPullPolling(id)
  } else {
    stopPullPolling(id)
  }
}

function applyPullAccepted(id: string, accepted: TemplatePullAcceptedResponse) {
  applyPullSnapshot(id, {
    status: accepted.status,
    progress: accepted.progress,
    message: accepted.message,
    error: accepted.error
  })
}

function applyTemplateStatus(id: string, status: TemplateStatusResponse) {
  templateStatus.value = { ...templateStatus.value, [id]: status }
  const pullStatus = status.pullStatus ?? 'idle'
  const current = pullStates.value[id]
  if (pullStatus !== 'idle' || current?.status === 'pulling') {
    pullStates.value = {
      ...pullStates.value,
      [id]: {
        status: pullStatus,
        progress: status.pullProgress ?? 0,
        message: status.pullMessage ?? null,
        error: status.pullError ?? null
      }
    }
  }
  if (pullStatus === 'pulling') {
    startPullPolling(id)
  } else {
    stopPullPolling(id)
  }
}

async function refreshTemplateStatus(id: string) {
  const tplMode = templates.value.find((t) => t.id === id)?.mode ?? 0
  try {
    const status = await api.getTemplateStatus(id)
    applyTemplateStatus(id, status)
  } catch (err) {
    templateStatus.value = {
      ...templateStatus.value,
      [id]: {
        templateId: id,
        mode: tplMode,
        imageRef: '',
        ready: false,
        error: errorText(err)
      }
    }
  }
}

function upsertInstance(item: InstanceItem) {
  const idx = instances.value.findIndex((i) => i.id === item.id)
  if (idx >= 0) {
    instances.value[idx] = item
  } else {
    instances.value.unshift(item)
  }
}

function upsertBuildJob(item: BuildJobItem) {
  const idx = buildJobs.value.findIndex((j) => j.id === item.id)
  if (idx >= 0) {
    buildJobs.value[idx] = {
      ...buildJobs.value[idx],
      ...item
    }
  } else {
    buildJobs.value.unshift(item)
  }
  if (item.artifacts) {
    jobArtifactsMap.value = {
      ...jobArtifactsMap.value,
      [item.id]: item.artifacts
    }
  }
}

function canDestroyStatus(status: InstanceItem['status']): boolean {
  return status === 2 || status === 3 || status === 5 || status === 7
}

function instanceStatusBadgeClass(status: InstanceItem['status']): string {
  switch (status) {
    case 3:
      return 'bg-emerald-500/20 text-emerald-300'
    case 2:
      return 'bg-amber-500/20 text-amber-300 animate-pulse'
    case 1:
    case 4:
      return 'bg-sky-500/20 text-sky-300'
    case 7:
      return 'bg-rose-500/20 text-rose-300'
    default:
      return 'bg-slate-700 text-slate-300'
  }
}

function clearSerialLogBuffer(instanceId: string) {
  if (!(instanceId in serialLogBuffers.value)) return
  const { [instanceId]: _, ...rest } = serialLogBuffers.value
  serialLogBuffers.value = rest
}

async function refreshInstances() {
  if (instancesRefreshPending) return
  instancesRefreshPending = true
  try {
    const insts = await api.getInstances()
    instances.value = insts
    if (activeInstanceId.value && !insts.some((i) => i.id === activeInstanceId.value)) {
      activeInstanceId.value = null
      if (rightTab.value === 'desktop') {
        rightTab.value = 'terminal'
      }
    }
  } catch {
    // 保持现有列表，等待下次刷新或 SignalR 事件
  } finally {
    instancesRefreshPending = false
  }
}

async function refreshBuildJobs() {
  if (buildsRefreshPending) return
  buildsRefreshPending = true
  loadingBuilds.value = true
  try {
    const jobs = await api.getBuilds()
    buildJobs.value = jobs
  } catch {
    // 保持现有任务列表
  } finally {
    buildsRefreshPending = false
    loadingBuilds.value = false
  }
}

async function refreshBuildJobDetail(jobId: string) {
  try {
    const detail = await api.getBuild(jobId)
    upsertBuildJob(detail)
  } catch {
    // 忽略瞬时拉取失败
  }
}

function recordDiscoveredArchs(list: ArtifactItem[]) {
  if (list.length === 0) return
  const set = new Set(discoveredArtifactArchs.value)
  let changed = false
  for (const item of list) {
    if (item.arch && !set.has(item.arch)) {
      set.add(item.arch)
      changed = true
    }
  }
  if (changed) {
    discoveredArtifactArchs.value = Array.from(set)
  }
}

async function refreshArtifacts() {
  loadingArtifacts.value = true
  try {
    const arch = artifactFilterArch.value.trim() || undefined
    const buildJobId = artifactFilterJobId.value.trim() || undefined
    const list = await api.getArtifacts({ arch, buildJobId })
    artifacts.value = list
    recordDiscoveredArchs(list)
    if (!arch && !buildJobId) {
      totalArtifactCount.value = list.length
    }
  } catch {
    // 保持现有产物列表
  } finally {
    loadingArtifacts.value = false
  }
}

async function loadBuildLogs(jobId: string) {
  const seq = (logLoadSequence.get(jobId) ?? 0) + 1
  logLoadSequence.set(jobId, seq)
  pendingRealtimeLines.set(jobId, [])
  loadingLogJobId.value = jobId

  try {
    const resp = await api.getBuildLogs(jobId, DEFAULT_LOG_TAIL)
    if (disposed || logLoadSequence.get(jobId) !== seq) {
      return
    }
    const realtimeBuffered = pendingRealtimeLines.get(jobId) ?? []
    pendingRealtimeLines.delete(jobId)

    const merged = mergeLogLines(resp.lines, realtimeBuffered, MAX_LOG_LINES)
    buildLogBuffers.value = {
      ...buildLogBuffers.value,
      [jobId]: {
        lines: merged.lines,
        truncated: resp.truncated || merged.trimmed,
        loaded: true
      }
    }
  } catch (err) {
    if (logLoadSequence.get(jobId) === seq) {
      pendingRealtimeLines.delete(jobId)
      errorMessage.value = errorText(err)
    }
  } finally {
    if (loadingLogJobId.value === jobId && logLoadSequence.get(jobId) === seq) {
      loadingLogJobId.value = null
    }
  }
}

function clearBuildLogBuffer(jobId: string) {
  buildLogBuffers.value = {
    ...buildLogBuffers.value,
    [jobId]: {
      lines: [],
      truncated: false,
      loaded: true
    }
  }
}

async function refreshAll() {
  loading.value = true
  errorMessage.value = null
  try {
    const arch = artifactFilterArch.value.trim() || undefined
    const buildJobId = artifactFilterJobId.value.trim() || undefined
    const [h, tpls, insts, jobs, arts] = await Promise.all([
      api.getHealth(),
      api.getTemplates(),
      api.getInstances(),
      api.getBuilds(),
      api.getArtifacts({ arch, buildJobId })
    ])
    health.value = h
    templates.value = tpls
    instances.value = insts
    buildJobs.value = jobs
    artifacts.value = arts
    recordDiscoveredArchs(arts)
    if (!arch && !buildJobId) {
      totalArtifactCount.value = arts.length
    }

    if (!filteredTemplates.value.some((t) => t.id === selectedTemplateId.value)) {
      const first = filteredTemplates.value[0]
      if (first) {
        selectTemplate(first)
      } else {
        selectedTemplateId.value = ''
      }
    }

    if (activeInstanceId.value && !insts.some((i) => i.id === activeInstanceId.value)) {
      activeInstanceId.value = null
      if (rightTab.value === 'desktop') {
        rightTab.value = 'terminal'
      }
    }

    if (activeJobId.value && rightTab.value === 'build-log') {
      void loadBuildLogs(activeJobId.value)
    }
    authRequired.value = false
    tokenError.value = null
  } catch (err) {
    if (err instanceof ApiError && err.status === 401) {
      clearSessionToken()
      authRequired.value = true
      errorMessage.value = null
      disconnectWorkspaceHub()
      return
    }
    errorMessage.value = errorText(err)
  } finally {
    loading.value = false
  }
}

async function handleUnlock() {
  const token = tokenInput.value.trim()
  if (!token) {
    tokenError.value = '请输入会话 Token'
    return
  }

  unlocking.value = true
  tokenError.value = null
  setSessionToken(token)
  try {
    await api.getTemplates()
    authRequired.value = false
    tokenInput.value = ''
    await refreshAll()
    if (!disposed && !authRequired.value && !hubConnection) {
      connectWorkspaceHub()
    }
  } catch (err) {
    if (err instanceof ApiError && err.status === 401) {
      clearSessionToken()
      tokenError.value = '会话 Token 无效，请检查 DATA_ROOT/runtime/session-token'
    } else {
      tokenError.value = errorText(err)
    }
  } finally {
    unlocking.value = false
  }
}

function selectMode(mode: RuntimeMode) {
  if (selectedMode.value === mode) return
  selectedMode.value = mode
  const inCurrentArch = filteredTemplates.value[0]
  if (inCurrentArch) {
    selectTemplate(inCurrentArch)
    return
  }
  const fallback = templates.value.find((t) => t.isEnabled && t.mode === mode)
  if (fallback) {
    selectedArch.value = fallback.arch
    selectTemplate(fallback)
    return
  }
  selectedTemplateId.value = ''
}

function selectArch(arch: string) {
  selectedArch.value = arch
  const first = filteredTemplates.value[0]
  if (first) {
    selectTemplate(first)
  } else {
    selectedTemplateId.value = ''
  }
}

function selectTemplate(tpl: ImageTemplate) {
  selectedTemplateId.value = tpl.id
  cpuCores.value = tpl.defaultCpu
  memoryMb.value = tpl.defaultMemoryMb
  void refreshTemplateStatus(tpl.id)
}

function handleTemplateSelect(event: Event) {
  const id = (event.target as HTMLSelectElement).value
  const tpl = filteredTemplates.value.find((t) => t.id === id)
  if (tpl) {
    selectTemplate(tpl)
  }
}

function selectInstance(id: string) {
  activeInstanceId.value = id
  const inst = instances.value.find((i) => i.id === id)
  rightTab.value = inst?.mode === 1 ? 'desktop' : 'terminal'
}

function clearBoundArtifact() {
  boundArtifact.value = null
}

async function handleTestInDesktop(artifact: ArtifactItem) {
  const targetArch = artifact.arch.toLowerCase()
  const systemTemplate = templates.value.find(
    (t) => t.isEnabled && t.mode === 1 && t.arch.toLowerCase() === targetArch
  )
  if (!systemTemplate) {
    pushToast(
      'warning',
      `暂无 ${artifact.arch.toUpperCase()} 的系统级桌面模板`,
      '当前未配置该架构的系统级桌面模板，创建表单未变更'
    )
    return
  }

  selectedMode.value = 1
  selectedArch.value = systemTemplate.arch
  selectTemplate(systemTemplate)
  boundArtifact.value = {
    buildJobId: artifact.buildJobId,
    arch: artifact.arch,
    fileName: artifact.fileName,
    relativePath: artifact.relativePath
  }
  leftTab.value = 'instances'
  sidebarOpen.value = true
  errorMessage.value = null

  pushToast(
    'info',
    '已预填桌面测试配置',
    `已绑定构建任务 ${artifact.buildJobId} 的产物目录，请确认配置后点击“启动桌面实例”`
  )

  await nextTick()
  createFormRef.value?.scrollIntoView({ behavior: 'smooth', block: 'start' })
  createFormRef.value?.focus({ preventScroll: true })
}

function openBuildJobLog(jobId: string) {
  activeJobId.value = jobId
  rightTab.value = 'build-log'
  if (!buildJobs.value.some((j) => j.id === jobId)) {
    void refreshBuildJobDetail(jobId)
  } else {
    const job = buildJobs.value.find((j) => j.id === jobId)
    if (job && job.status === 2 && job.artifactCount > 0 && !jobArtifactsMap.value[jobId]) {
      void refreshBuildJobDetail(jobId)
    }
  }
  void loadBuildLogs(jobId)
}

function viewJobArtifacts(jobId: string) {
  artifactFilterArch.value = ''
  artifactFilterJobId.value = jobId
  leftTab.value = 'artifacts'
  void refreshArtifacts()
}

async function handlePullTemplate(id: string) {
  const tpl = templates.value.find((t) => t.id === id)
  if (tpl?.mode === 1) {
    return
  }
  errorMessage.value = null
  try {
    const accepted = await api.pullTemplateImage(id)
    applyPullAccepted(id, accepted)
    if (accepted.status !== 'pulling') {
      await refreshTemplateStatus(id)
    }
  } catch (err) {
    errorMessage.value = errorText(err)
    await refreshTemplateStatus(id)
  }
}

function handlePullSelectedTemplate() {
  if (selectedTemplateId.value && !isSystemMode.value) {
    void handlePullTemplate(selectedTemplateId.value)
  }
}

async function ensureTemplateReady(templateId: string): Promise<void> {
  const tpl = templates.value.find((t) => t.id === templateId)
  if (tpl?.mode === 1) {
    const status = await api.getTemplateStatus(templateId)
    applyTemplateStatus(templateId, status)
    if (!status.ready) {
      throw new Error(
        status.detail
          ? `基础盘不存在，请先将 QCOW2 基础盘放置到：${status.detail}`
          : '系统级基础盘未就绪，请先准备基础盘'
      )
    }
    return
  }

  let status = await api.getTemplateStatus(templateId)
  applyTemplateStatus(templateId, status)
  if (status.ready) return

  if (status.mode === 1) {
    throw new Error(
      status.detail
        ? `基础盘不存在，请先将 QCOW2 基础盘放置到：${status.detail}`
        : '系统级基础盘未就绪，请先准备基础盘'
    )
  }

  if (status.pullStatus !== 'pulling') {
    const accepted = await api.pullTemplateImage(templateId)
    applyPullAccepted(templateId, accepted)
    if (accepted.status === 'failed') {
      throw new Error(accepted.error || accepted.message || '镜像拉取失败')
    }
  }

  const deadline = Date.now() + 10 * 60 * 1000
  while (!disposed && Date.now() < deadline) {
    await sleep(800)
    if (disposed) return
    status = await api.getTemplateStatus(templateId)
    applyTemplateStatus(templateId, status)
    if (status.ready) return
    if (status.pullStatus === 'failed') {
      throw new Error(status.pullError || status.pullMessage || '镜像拉取失败')
    }
    if (status.pullStatus === 'idle' || status.pullStatus === 'succeeded') {
      // 后台任务丢失（如服务重启）或状态不一致时重新触发拉取
      const accepted = await api.pullTemplateImage(templateId)
      applyPullAccepted(templateId, accepted)
      if (accepted.status === 'failed') {
        throw new Error(accepted.error || accepted.message || '镜像拉取失败')
      }
    }
  }

  if (disposed) return
  throw new Error('等待镜像拉取超时，请稍后重试')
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
  const tpl = templates.value.find((t) => t.id === templateId)
  const creatingSystem = tpl?.mode === 1

  creating.value = true
  errorMessage.value = null
  try {
    if (creatingSystem) {
      // 系统级模板仅校验基础盘是否存在，绝不调用 /pull。
      const status = await api.getTemplateStatus(templateId)
      applyTemplateStatus(templateId, status)
      if (!status.ready) {
        throw new Error(
          status.detail
            ? `基础盘不存在，请先将 QCOW2 基础盘放置到：${status.detail}`
            : '系统级基础盘未就绪，请先准备基础盘'
        )
      }
    } else {
      // 用户级镜像未就绪时触发后台拉取并等待完成，避免同步阻塞与重复拉取
      await ensureTemplateReady(templateId)
    }
    if (disposed) return

    const created = await api.createInstance({
      templateId,
      cpuCores: cpu,
      memoryMb: memory,
      sourceHostPath: sourceHostPath.value.trim() || undefined,
      artifactJobId: creatingSystem && boundArtifact.value ? boundArtifact.value.buildJobId : undefined
    })
    if (creatingSystem) {
      clearSerialLogBuffer(created.id)
      boundArtifact.value = null
    }
    upsertInstance(created)
    activeInstanceId.value = created.id
    rightTab.value = created.mode === 1 ? 'desktop' : 'terminal'
  } catch (err) {
    if (disposed) return
    const message = errorText(err)
    await refreshAll()
    await refreshTemplateStatus(templateId)
    errorMessage.value = message
  } finally {
    creating.value = false
  }
}

async function handleSubmitBuild(payload: CreateBuildJobRequest) {
  submittingBuild.value = true
  errorMessage.value = null
  try {
    const created = await api.createBuild(payload)
    upsertBuildJob(created)
    if (!buildLogBuffers.value[created.id]) {
      buildLogBuffers.value = {
        ...buildLogBuffers.value,
        [created.id]: { lines: [], truncated: false, loaded: false }
      }
    }
    activeJobId.value = created.id
    rightTab.value = 'build-log'
    void loadBuildLogs(created.id)
    pushToast('info', `构建任务已提交：${created.id}`, `目标架构 ${created.arch.toUpperCase()}，正在执行`)
  } catch (err) {
    errorMessage.value = errorText(err)
  } finally {
    submittingBuild.value = false
  }
}

async function handleCancelBuild(jobId: string) {
  if (cancellingJobIds.value[jobId]) return
  cancellingJobIds.value = { ...cancellingJobIds.value, [jobId]: true }
  errorMessage.value = null
  try {
    await api.cancelBuild(jobId)
    pushToast('info', `已请求取消构建：${jobId}`, '等待容器优雅退出并回收资源')
  } catch (err) {
    errorMessage.value = errorText(err)
    await refreshBuildJobs()
  } finally {
    const { [jobId]: _, ...rest } = cancellingJobIds.value
    cancellingJobIds.value = rest
  }
}

async function handleStart(id: string) {
  if (busyInstanceIds.value[id]) return
  busyInstanceIds.value = { ...busyInstanceIds.value, [id]: true }
  errorMessage.value = null
  try {
    const updated = await api.startInstance(id)
    if (updated.mode === 1) {
      clearSerialLogBuffer(updated.id)
    }
    upsertInstance(updated)
    activeInstanceId.value = id
    rightTab.value = updated.mode === 1 ? 'desktop' : 'terminal'
  } catch (err) {
    const message = errorText(err)
    await refreshAll()
    errorMessage.value = message
  } finally {
    const { [id]: _, ...rest } = busyInstanceIds.value
    busyInstanceIds.value = rest
  }
}

async function handleStop(id: string) {
  if (busyInstanceIds.value[id]) return
  busyInstanceIds.value = { ...busyInstanceIds.value, [id]: true }
  errorMessage.value = null
  try {
    const updated = await api.stopInstance(id)
    upsertInstance(updated)
  } catch (err) {
    const message = errorText(err)
    await refreshAll()
    errorMessage.value = message
  } finally {
    const { [id]: _, ...rest } = busyInstanceIds.value
    busyInstanceIds.value = rest
  }
}

async function handleDestroy(id: string) {
  if (busyInstanceIds.value[id]) return
  busyInstanceIds.value = { ...busyInstanceIds.value, [id]: true }
  errorMessage.value = null
  try {
    await api.destroyInstance(id)
    clearSerialLogBuffer(id)
    instances.value = instances.value.filter((i) => i.id !== id)
    if (activeInstanceId.value === id) {
      activeInstanceId.value = null
      if (rightTab.value === 'desktop') {
        rightTab.value = 'terminal'
      }
    }
  } catch (err) {
    const message = errorText(err)
    await refreshInstances()
    errorMessage.value = message
  } finally {
    const { [id]: _, ...rest } = busyInstanceIds.value
    busyInstanceIds.value = rest
  }
}

function handleInstanceStatusChanged(evt: InstanceStatusChangedEvent) {
  const idx = instances.value.findIndex((i) => i.id === evt.instanceId)
  const existing = idx >= 0 ? instances.value[idx] : null
  const prevStatus = existing?.status
  const instName = existing?.name ?? evt.instanceId

  if (idx >= 0) {
    if (evt.status === 6) {
      clearSerialLogBuffer(evt.instanceId)
      instances.value = instances.value.filter((i) => i.id !== evt.instanceId)
      if (activeInstanceId.value === evt.instanceId) {
        activeInstanceId.value = null
        if (rightTab.value === 'desktop') {
          rightTab.value = 'terminal'
        }
      }
      return
    }
    if (evt.status === 2 && prevStatus !== 2) {
      clearSerialLogBuffer(evt.instanceId)
    }
    const current = instances.value[idx]
    instances.value[idx] = {
      ...current,
      status: evt.status,
      lastError:
        evt.status === 7
          ? evt.message ?? current.lastError
          : evt.status === 3
            ? null
            : current.lastError
    }
  } else if (evt.status !== 6) {
    // 包括本页刚触发创建的新实例，尽快同步到列表以展示实时状态流转。
    void refreshInstances()
  }

  if (evt.status === 3 && prevStatus === 2 && existing?.mode === 1) {
    pushToast(
      'success',
      `桌面实例已就绪：${instName}`,
      '检测到 SSH Banner，桌面交互与 SSH 终端已解锁'
    )
  } else if (evt.status === 7 && prevStatus !== 7) {
    pushToast(
      'error',
      `实例异常：${instName}`,
      evt.message || '容器发生异常退出或 OOM 终止，请检查实例状态',
      7000
    )
  } else if (evt.status === 5 && prevStatus !== 5 && isIdleAutoStopMessage(evt.message)) {
    pushToast(
      'warning',
      `实例已自动停止：${instName}`,
      evt.message || '实例因空闲超时已自动停止',
      6000
    )
  }
}

function handleTemplatePullProgress(evt: TemplatePullProgressEvent) {
  applyPullSnapshot(evt.templateId, {
    status: evt.status,
    progress: evt.progress,
    message: evt.message,
    error: evt.status === 'failed' ? evt.message ?? null : null
  })
  if (evt.status !== 'pulling') {
    void refreshTemplateStatus(evt.templateId)
  }
}

function handleSerialLogReceived(evt: SerialLogReceivedEvent) {
  const current = serialLogBuffers.value[evt.instanceId]
  const nextLines = current ? [...current.lines, evt.line] : [evt.line]
  let truncated = current?.truncated ?? false
  let trimmedLines = nextLines
  if (nextLines.length > MAX_SERIAL_LOG_LINES) {
    trimmedLines = nextLines.slice(nextLines.length - MAX_SERIAL_LOG_LINES)
    truncated = true
  }

  serialLogBuffers.value = {
    ...serialLogBuffers.value,
    [evt.instanceId]: {
      lines: trimmedLines,
      truncated
    }
  }
}

function handleBuildLogReceived(evt: BuildLogReceivedEvent) {
  const pending = pendingRealtimeLines.get(evt.jobId)
  if (pending) {
    pending.push(evt.line)
  }

  const current = buildLogBuffers.value[evt.jobId]
  const nextLines = current ? [...current.lines, evt.line] : [evt.line]
  let truncated = current?.truncated ?? false
  let trimmedLines = nextLines
  if (nextLines.length > MAX_LOG_LINES) {
    trimmedLines = nextLines.slice(nextLines.length - MAX_LOG_LINES)
    truncated = true
  }

  buildLogBuffers.value = {
    ...buildLogBuffers.value,
    [evt.jobId]: {
      lines: trimmedLines,
      truncated,
      loaded: current?.loaded ?? false
    }
  }
}

function handleBuildJobStatusChanged(evt: BuildJobStatusChangedEvent) {
  const idx = buildJobs.value.findIndex((j) => j.id === evt.jobId)
  const prevStatus = idx >= 0 ? buildJobs.value[idx].status : undefined
  const isTerminal = evt.status === 2 || evt.status === 3 || evt.status === 4

  if (idx >= 0) {
    const current = buildJobs.value[idx]
    buildJobs.value[idx] = {
      ...current,
      status: evt.status,
      exitCode: evt.exitCode ?? current.exitCode,
      artifactCount: evt.artifactCount,
      finishedAt: isTerminal ? current.finishedAt ?? new Date().toISOString() : current.finishedAt
    }
  } else {
    void refreshBuildJobs()
  }

  if (isTerminal && prevStatus !== evt.status) {
    if (evt.status === 2) {
      pushToast(
        'success',
        `构建成功：${evt.jobId}`,
        evt.message || `共采集 ${evt.artifactCount} 个产物文件`
      )
      void refreshArtifacts()
      if (artifactFilterArch.value || artifactFilterJobId.value) {
        // 有筛选条件时同步更新总产物数徽标
        void api.getArtifacts().then((all) => {
          totalArtifactCount.value = all.length
          recordDiscoveredArchs(all)
        }).catch(() => {})
      }
      void refreshBuildJobDetail(evt.jobId)
    } else if (evt.status === 3) {
      pushToast(
        'error',
        `构建失败：${evt.jobId}`,
        evt.message || (evt.exitCode !== null && evt.exitCode !== undefined ? `退出码 ${evt.exitCode}` : '构建任务执行失败'),
        7000
      )
      void refreshBuildJobDetail(evt.jobId)
    } else if (evt.status === 4) {
      pushToast(
        'warning',
        `构建已取消：${evt.jobId}`,
        evt.message || '构建任务已被取消'
      )
      void refreshBuildJobDetail(evt.jobId)
    }
  }
}

function handleHostMetricsUpdated(evt: HostMetricsUpdatedEvent) {
  if (
    !Number.isFinite(evt.cpuUsage) ||
    !Number.isFinite(evt.memUsedMb) ||
    !Number.isFinite(evt.memTotalMb)
  ) {
    return
  }
  hostMetrics.value = evt
}

function syncRealtimeState() {
  void refreshInstances()
  void refreshBuildJobs()
  void refreshArtifacts()
  if (selectedTemplateId.value) {
    void refreshTemplateStatus(selectedTemplateId.value)
  }
  if (activeJobId.value) {
    void loadBuildLogs(activeJobId.value)
  }
}

async function startHubConnection(connection: HubConnection) {
  let retried = false
  while (!disposed && hubConnection === connection) {
    try {
      signalrState.value = retried ? 'reconnecting' : 'disconnected'
      await connection.start()
      if (disposed || hubConnection !== connection) {
        void connection.stop()
        return
      }
      signalrState.value = 'connected'
      if (retried) {
        // 首次连接或断线恢复经历重试后补偿同步，避免错过的实时事件导致视图滞后。
        syncRealtimeState()
      }
      return
    } catch (err) {
      retried = true
      signalrState.value = 'reconnecting'
      console.warn('SignalR 连接失败，3 秒后重试:', err)
      await sleep(3000)
    }
  }
}

function connectWorkspaceHub() {
  const connection = createWorkspaceConnection()
  hubConnection = connection
  connection.on('InstanceStatusChanged', handleInstanceStatusChanged)
  connection.on('TemplatePullProgress', handleTemplatePullProgress)
  connection.on('BuildLogReceived', handleBuildLogReceived)
  connection.on('BuildJobStatusChanged', handleBuildJobStatusChanged)
  connection.on('SerialLogReceived', handleSerialLogReceived)
  connection.on('HostMetricsUpdated', handleHostMetricsUpdated)

  connection.onreconnecting(() => {
    if (!disposed && hubConnection === connection) {
      signalrState.value = 'reconnecting'
    }
  })

  connection.onreconnected(() => {
    if (!disposed && hubConnection === connection) {
      signalrState.value = 'connected'
      syncRealtimeState()
    }
  })

  connection.onclose(() => {
    if (!disposed && hubConnection === connection) {
      signalrState.value = 'disconnected'
      void startHubConnection(connection)
    }
  })

  void startHubConnection(connection)
}

watch(artifactFilterArch, () => {
  void refreshArtifacts()
})

watch(artifactFilterJobId, () => {
  if (artifactFilterTimer !== null) {
    window.clearTimeout(artifactFilterTimer)
  }
  artifactFilterTimer = window.setTimeout(() => {
    artifactFilterTimer = null
    void refreshArtifacts()
  }, 250)
})

function disconnectWorkspaceHub() {
  const connection = hubConnection
  hubConnection = null
  signalrState.value = 'disconnected'
  if (connection) {
    void connection.stop()
  }
}

onMounted(async () => {
  disposed = false
  await refreshAll()
  if (!disposed && !authRequired.value) {
    connectWorkspaceHub()
  }
})

onBeforeUnmount(() => {
  disposed = true
  disconnectWorkspaceHub()
  for (const timer of pullPollTimers.values()) {
    window.clearInterval(timer)
  }
  pullPollTimers.clear()
  for (const timer of toastTimers.values()) {
    window.clearTimeout(timer)
  }
  toastTimers.clear()
  if (artifactFilterTimer !== null) {
    window.clearTimeout(artifactFilterTimer)
    artifactFilterTimer = null
  }
})
</script>

<template>
  <div class="flex h-screen flex-col bg-slate-950 text-slate-100">
    <!-- Top Header -->
    <header class="flex min-h-12 shrink-0 flex-wrap items-center justify-between gap-2 border-b border-slate-800 bg-slate-900/80 px-4 py-1.5">
      <div class="flex min-w-0 items-center gap-3">
        <button
          type="button"
          class="flex h-7 w-7 shrink-0 items-center justify-center rounded border border-slate-700 bg-slate-800/80 text-slate-300 transition hover:bg-slate-700 hover:text-white"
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
        <span class="shrink-0 text-base font-semibold tracking-tight text-sky-400">QDock</span>
        <span class="hidden whitespace-nowrap rounded bg-slate-800 px-2 py-0.5 text-xs text-slate-400 xl:inline">
          多架构仿真与交叉打包工作台
        </span>
      </div>
      <div class="flex flex-wrap items-center justify-end gap-2 text-xs">
        <!-- Host Resource Metrics -->
        <template v-if="hostMetricsDisplay">
          <div
            class="whitespace-nowrap rounded-full border px-2.5 py-1 font-mono tabular-nums"
            :class="hostMetricsDisplay.cpuClass"
            :title="hostMetricsDisplay.cpuTitle"
          >
            {{ hostMetricsDisplay.cpuText }}
          </div>
          <div
            class="whitespace-nowrap rounded-full border px-2.5 py-1 font-mono tabular-nums"
            :class="hostMetricsDisplay.memClass"
            :title="hostMetricsDisplay.memTitle"
          >
            {{ hostMetricsDisplay.memText }}
          </div>
        </template>
        <div
          v-else
          class="whitespace-nowrap rounded-full border border-slate-800 bg-slate-900/70 px-2.5 py-1 text-slate-400"
          title="等待服务端推送宿主机 CPU 与内存指标（每 3 秒更新）"
        >
          监控等待中
        </div>

        <!-- Active Instance Count -->
        <div
          class="flex items-center gap-1.5 whitespace-nowrap rounded-full border px-2.5 py-1 font-mono tabular-nums"
          :class="
            activeInstanceCount > 0
              ? 'border-sky-500/35 bg-sky-500/10 text-sky-300'
              : 'border-slate-700/80 bg-slate-800/70 text-slate-300'
          "
          :title="`活跃实例（Provisioning / Starting / Running / Stopping）：${activeInstanceCount}，当前运行中：${runningInstanceCount}，未销毁总数：${instances.length}`"
        >
          <span
            class="h-1.5 w-1.5 rounded-full"
            :class="activeInstanceCount > 0 ? 'bg-sky-400' : 'bg-slate-500'"
          />
          <span>{{ instances.length > 0 ? `活跃 ${activeInstanceCount}/${instances.length}` : '活跃 0' }}</span>
        </div>

        <!-- SignalR Connection Status -->
        <div
          class="flex items-center gap-1.5 whitespace-nowrap rounded-full border px-2.5 py-1"
          :class="signalrBadge.pillClass"
          title="SignalR 工作区实时事件推送状态"
        >
          <span class="h-2 w-2 shrink-0 rounded-full" :class="signalrBadge.dotClass" />
          <span>{{ signalrBadge.label }}</span>
        </div>

        <!-- Docker Health -->
        <div
          v-if="health"
          class="flex items-center gap-2 whitespace-nowrap rounded-full border px-2.5 py-1"
          :class="
            health.docker.connected
              ? 'border-emerald-500/30 bg-emerald-500/10 text-emerald-300'
              : 'border-amber-500/30 bg-amber-500/10 text-amber-300'
          "
        >
          <span
            class="h-2 w-2 shrink-0 rounded-full"
            :class="health.docker.connected ? 'bg-emerald-400' : 'bg-amber-400'"
          />
          <span v-if="health.docker.connected">
            Docker {{ health.docker.version }} ({{ health.docker.arch }})
          </span>
          <span v-else>Docker 未连接</span>
        </div>

        <button
          type="button"
          class="whitespace-nowrap rounded border border-slate-700 bg-slate-800 px-2.5 py-1 text-slate-200 hover:bg-slate-700 disabled:opacity-50"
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
        class="flex w-92 shrink-0 flex-col border-r border-slate-800 bg-slate-900/40"
      >
        <!-- Sidebar Tab Switcher -->
        <div class="grid shrink-0 grid-cols-3 border-b border-slate-800 bg-slate-900/80 p-1.5 text-xs">
          <button
            type="button"
            class="flex items-center justify-center gap-1.5 rounded-md px-2 py-1.5 font-medium transition"
            :class="
              leftTab === 'instances'
                ? 'bg-sky-500/20 text-sky-300 shadow-inner'
                : 'text-slate-400 hover:bg-slate-800/60 hover:text-slate-200'
            "
            @click="leftTab = 'instances'"
          >
            <span>实例</span>
            <span
              v-if="runningInstanceCount > 0 || instances.length > 0"
              class="rounded-full px-1.5 py-0.2 font-mono text-[10px]"
              :class="
                runningInstanceCount > 0
                  ? 'bg-emerald-500/20 text-emerald-300'
                  : 'bg-slate-800 text-slate-400'
              "
            >
              {{ runningInstanceCount > 0 ? runningInstanceCount : instances.length }}
            </span>
          </button>

          <button
            type="button"
            class="flex items-center justify-center gap-1.5 rounded-md px-2 py-1.5 font-medium transition"
            :class="
              leftTab === 'builds'
                ? 'bg-sky-500/20 text-sky-300 shadow-inner'
                : 'text-slate-400 hover:bg-slate-800/60 hover:text-slate-200'
            "
            @click="leftTab = 'builds'"
          >
            <span>一键打包</span>
            <span
              v-if="activeBuildCount > 0"
              class="rounded-full bg-sky-500/25 px-1.5 py-0.2 font-mono text-[10px] text-sky-300 animate-pulse"
            >
              {{ activeBuildCount }}
            </span>
            <span
              v-else-if="buildJobs.length > 0"
              class="rounded-full bg-slate-800 px-1.5 py-0.2 font-mono text-[10px] text-slate-400"
            >
              {{ buildJobs.length }}
            </span>
          </button>

          <button
            type="button"
            class="flex items-center justify-center gap-1.5 rounded-md px-2 py-1.5 font-medium transition"
            :class="
              leftTab === 'artifacts'
                ? 'bg-sky-500/20 text-sky-300 shadow-inner'
                : 'text-slate-400 hover:bg-slate-800/60 hover:text-slate-200'
            "
            @click="leftTab = 'artifacts'"
          >
            <span>产物台账</span>
            <span
              v-if="totalArtifactCount > 0"
              class="rounded-full bg-slate-800 px-1.5 py-0.2 font-mono text-[10px] text-slate-300"
            >
              {{ totalArtifactCount }}
            </span>
          </button>
        </div>

        <!-- Tab 1: Interactive Instances -->
        <div v-show="leftTab === 'instances'" class="flex min-h-0 flex-1 flex-col">
          <!-- Create Form -->
          <div
            ref="createFormRef"
            tabindex="-1"
            class="max-h-[62%] shrink-0 overflow-y-auto border-b border-slate-800 p-3.5 focus:outline-none"
          >
            <h2 class="mb-2 text-xs font-semibold uppercase tracking-wider text-slate-400">
              {{ isSystemMode ? '桌面测试环境（系统级 QEMU）' : '交叉打包环境（用户级容器）' }}
            </h2>

            <!-- Mode switcher -->
            <div class="mb-2.5 grid grid-cols-2 gap-1 rounded-md border border-slate-800 bg-slate-950/70 p-0.5 text-[11px]">
              <button
                type="button"
                class="rounded px-2 py-1 font-medium transition"
                :class="
                  !isSystemMode
                    ? 'bg-sky-500/20 text-sky-300'
                    : 'text-slate-400 hover:text-slate-200'
                "
                @click="selectMode(0)"
              >
                用户级容器
              </button>
              <button
                type="button"
                class="rounded px-2 py-1 font-medium transition"
                :class="
                  isSystemMode
                    ? 'bg-emerald-500/20 text-emerald-300'
                    : 'text-slate-400 hover:text-slate-200'
                "
                @click="selectMode(1)"
              >
                系统级桌面
              </button>
            </div>

            <!-- Arch selector -->
            <div class="mb-2.5">
              <label for="instance-arch-select" class="mb-1 block text-xs text-slate-400">目标架构</label>
              <select
                id="instance-arch-select"
                :value="selectedArch"
                :disabled="availableArchs.length === 0"
                class="w-full rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none disabled:opacity-50"
                @change="selectArch(($event.target as HTMLSelectElement).value)"
              >
                <option v-for="arch in availableArchs" :key="arch" :value="arch">
                  {{ arch.toUpperCase() }}
                </option>
              </select>
            </div>

            <!-- Template selector with glibc/musl badge -->
            <div class="mb-2.5">
              <label for="instance-template-select" class="mb-1 block text-xs text-slate-400">
                {{ isSystemMode ? '桌面虚拟机模板（QCOW2 基础盘）' : '系统镜像（含 libc 版本）' }}
              </label>
              <div
                v-if="filteredTemplates.length === 0"
                class="rounded-md border border-dashed border-slate-800 bg-slate-900/40 px-2.5 py-3 text-center text-[11px] text-slate-500"
              >
                当前架构（{{ selectedArch.toUpperCase() }}）暂无可用的{{ isSystemMode ? '系统级桌面' : '用户级容器' }}模板
              </div>
              <template v-else>
                <select
                  id="instance-template-select"
                  :value="selectedTemplateId"
                  class="w-full rounded border border-slate-700 bg-slate-900 px-2.5 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
                  @change="handleTemplateSelect"
                >
                  <option v-for="tpl in filteredTemplates" :key="tpl.id" :value="tpl.id">
                    {{ tpl.osName }} {{ tpl.osVersion }}
                    {{ tpl.libcType && tpl.libcVersion ? `(${tpl.libcType} ${tpl.libcVersion})` : '' }} —
                    {{ tpl.imageRef }}
                  </option>
                </select>
                <div
                  v-if="selectedTemplate"
                  class="mt-1 flex items-center justify-between gap-2 text-[10px]"
                >
                  <span class="truncate font-mono text-slate-500" :title="selectedTemplate.imageRef">
                    {{ selectedTemplate.imageRef }}
                  </span>
                  <span
                    v-if="selectedTemplate.libcType && selectedTemplate.libcVersion"
                    class="shrink-0 rounded px-1.5 py-0.5 font-mono"
                    :class="
                      selectedTemplate.libcType === 'glibc'
                        ? 'bg-indigo-500/20 text-indigo-300'
                        : 'bg-teal-500/20 text-teal-300'
                    "
                  >
                    {{ selectedTemplate.libcType }} {{ selectedTemplate.libcVersion }}
                  </span>
                </div>
              </template>
            </div>

            <!-- Template image / base disk readiness -->
            <div
              v-if="selectedTemplate"
              class="mb-2.5 flex items-center justify-between gap-2 rounded-md border border-slate-800 bg-slate-900/60 px-2.5 py-1.5 text-[11px]"
            >
              <div class="flex min-w-0 items-center gap-1.5">
                <span
                  class="h-1.5 w-1.5 shrink-0 rounded-full"
                  :class="selectedTemplateDotClass"
                />
                <span
                  class="truncate text-slate-300"
                  :title="selectedTemplateStatus?.error ?? selectedTemplateStatus?.detail ?? selectedPullState?.message ?? undefined"
                >
                  {{ selectedTemplateStatusText }}
                </span>
              </div>
              <button
                v-if="selectedTemplate.mode === 0"
                type="button"
                class="shrink-0 rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-slate-200 hover:bg-slate-700 disabled:opacity-50"
                :disabled="selectedPulling || creating"
                @click="handlePullSelectedTemplate"
              >
                {{ selectedPulling ? '拉取中...' : '拉取镜像' }}
              </button>
              <button
                v-else
                type="button"
                class="shrink-0 rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-slate-200 hover:bg-slate-700"
                @click="refreshTemplateStatus(selectedTemplate.id)"
              >
                重新检测
              </button>
            </div>
            <div
              v-if="isSystemMode && selectedTemplate && selectedTemplateStatus && !selectedTemplateStatus.ready"
              class="mb-2.5 -mt-1 rounded-md border border-amber-500/30 bg-amber-950/35 px-2.5 py-2 text-[11px] leading-relaxed text-amber-200"
            >
              <div class="font-medium">需先准备基础盘（系统级模板不支持自动拉取）</div>
              <div v-if="selectedTemplateStatus.error" class="mt-0.5 break-all text-rose-300">
                {{ selectedTemplateStatus.error }}
              </div>
              <div v-else-if="selectedTemplateStatus.detail" class="mt-0.5 break-all font-mono text-[10px] text-amber-300/90">
                期望路径：{{ selectedTemplateStatus.detail }}
              </div>
            </div>
            <div
              v-if="!isSystemMode && selectedPulling"
              class="mb-2.5 -mt-1.5 h-1 overflow-hidden rounded bg-slate-800"
            >
              <div
                class="h-full bg-sky-500 transition-all"
                :class="(selectedPullState?.progress ?? 0) <= 0 ? 'w-full animate-pulse opacity-70' : ''"
                :style="(selectedPullState?.progress ?? 0) > 0 ? { width: `${Math.min(100, selectedPullState?.progress ?? 0)}%` } : undefined"
              />
            </div>

            <!-- Bound artifact directory notice (system mode only) -->
            <div
              v-if="isSystemMode && boundArtifact"
              class="mb-2.5 rounded-md border border-emerald-500/35 bg-emerald-950/30 px-2.5 py-2 text-[11px]"
            >
              <div class="mb-1 flex items-center justify-between gap-2">
                <span class="font-medium text-emerald-300">已绑定构建产物（只读挂载 /mnt/artifacts）</span>
                <button
                  type="button"
                  class="shrink-0 rounded border border-emerald-500/35 bg-emerald-500/10 px-1.5 py-0.5 text-[10px] text-emerald-200 hover:bg-emerald-500/20"
                  @click="clearBoundArtifact"
                >
                  清除绑定
                </button>
              </div>
              <div class="font-mono text-[10px] text-slate-300">
                任务：{{ boundArtifact.buildJobId }} · 架构：{{ boundArtifact.arch.toUpperCase() }}
              </div>
              <div class="mt-0.5 break-all font-mono text-[10px] text-slate-400" :title="boundArtifactDisplayDir">
                目录：{{ boundArtifactDisplayDir }}
              </div>
              <div class="mt-0.5 truncate font-mono text-[10px] text-slate-500" :title="boundArtifact.relativePath">
                触发产物：{{ boundArtifact.fileName }}
              </div>
            </div>

            <!-- CPU & Memory -->
            <div class="mb-2.5 grid grid-cols-2 gap-2">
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

            <!-- Source Host Path (user mode only) -->
            <div v-if="!isSystemMode" class="mb-2.5">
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
              class="w-full rounded-md px-3 py-2 text-xs font-medium text-white transition disabled:cursor-not-allowed disabled:opacity-50"
              :class="isSystemMode ? 'bg-emerald-600 hover:bg-emerald-500' : 'bg-sky-600 hover:bg-sky-500'"
              :disabled="!canCreateInstance"
              @click="handleCreateInstance"
            >
              {{
                creating
                  ? isSystemMode
                    ? '正在启动桌面实例...'
                    : isPulling
                      ? '正在拉取镜像...'
                      : '正在拉起容器...'
                  : isSystemMode
                    ? '启动桌面实例'
                    : '启动交叉打包终端'
              }}
            </button>
          </div>

          <!-- Instance List -->
          <div class="flex min-h-0 flex-1 flex-col p-3.5">
            <div class="mb-2 flex items-center justify-between">
              <h2 class="text-xs font-semibold uppercase tracking-wider text-slate-400">
                运行实例 ({{ instances.length }})
              </h2>
            </div>

            <div
              v-if="instances.length === 0"
              class="rounded-md border border-dashed border-slate-800 p-4 text-center text-xs text-slate-500"
            >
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
                @click="selectInstance(inst.id)"
              >
                <div class="mb-1 flex items-center justify-between gap-2">
                  <span class="truncate text-xs font-medium text-slate-100">{{ inst.name }}</span>
                  <span
                    class="shrink-0 rounded px-1.5 py-0.5 text-[10px] font-medium"
                    :class="instanceStatusBadgeClass(inst.status)"
                  >
                    {{ statusLabel(inst.status) }}
                  </span>
                </div>
                <div class="mb-2 flex items-center gap-2 font-mono text-[11px] text-slate-400">
                  <span
                    class="rounded px-1 py-0.2 text-[10px]"
                    :class="inst.mode === 1 ? 'bg-emerald-500/15 text-emerald-300' : 'bg-slate-800 text-slate-300'"
                  >
                    {{ inst.mode === 1 ? '桌面' : '容器' }}
                  </span>
                  <span class="uppercase">{{ inst.arch }}</span>
                  <span>·</span>
                  <span>{{ inst.cpuCores }}C / {{ inst.memoryMb }}MB</span>
                </div>
                <div
                  v-if="inst.mode === 1 && inst.artifactHostPath"
                  class="mb-2 truncate font-mono text-[10px] text-slate-500"
                  :title="`挂载产物目录：${inst.artifactHostPath}`"
                >
                  产物: {{ inst.artifactHostPath }}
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
                    class="rounded border border-emerald-500/30 bg-emerald-500/10 px-2 py-0.5 text-[11px] text-emerald-300 hover:bg-emerald-500/20 disabled:cursor-not-allowed disabled:opacity-50"
                    :disabled="!!busyInstanceIds[inst.id]"
                    @click.stop="handleStart(inst.id)"
                  >
                    启动
                  </button>
                  <button
                    v-if="inst.status === 3"
                    type="button"
                    class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-[11px] text-slate-200 hover:bg-slate-700 disabled:cursor-not-allowed disabled:opacity-50"
                    :disabled="!!busyInstanceIds[inst.id]"
                    @click.stop="handleStop(inst.id)"
                  >
                    停止
                  </button>
                  <button
                    type="button"
                    class="rounded border border-rose-500/30 bg-rose-500/10 px-2 py-0.5 text-[11px] text-rose-300 hover:bg-rose-500/20 disabled:cursor-not-allowed disabled:opacity-50"
                    :disabled="!!busyInstanceIds[inst.id] || !canDestroyStatus(inst.status)"
                    :title="inst.status === 2 ? '取消启动并销毁实例' : '销毁实例'"
                    @click.stop="handleDestroy(inst.id)"
                  >
                    {{ inst.status === 2 ? '取消启动' : '销毁' }}
                  </button>
                </div>
              </div>
            </div>
          </div>
        </div>

        <!-- Tab 2: One-Click Build Panel -->
        <BuildPanel
          v-show="leftTab === 'builds'"
          :templates="templates"
          :jobs="buildJobs"
          :active-job-id="activeJobId"
          :submitting="submittingBuild"
          :cancelling-job-ids="cancellingJobIds"
          :loading="loadingBuilds"
          @submit="handleSubmitBuild"
          @select="openBuildJobLog"
          @cancel="handleCancelBuild"
          @refresh="refreshBuildJobs"
        />

        <!-- Tab 3: Artifact Ledger Panel -->
        <ArtifactPanel
          v-show="leftTab === 'artifacts'"
          :artifacts="artifacts"
          :available-archs="artifactArchOptions"
          :selected-arch="artifactFilterArch"
          :filter-build-job-id="artifactFilterJobId"
          :loading="loadingArtifacts"
          @update:selected-arch="artifactFilterArch = $event"
          @update:filter-build-job-id="artifactFilterJobId = $event"
          @refresh="refreshArtifacts"
          @open-job-log="openBuildJobLog"
          @test-in-desktop="handleTestInDesktop"
        />
      </aside>

      <!-- Right Workspace -->
      <main class="flex min-w-0 flex-1 flex-col">
        <!-- Workspace View Tabs -->
        <div class="flex shrink-0 items-center justify-between border-b border-slate-800 bg-slate-900/60 px-3">
          <div class="flex items-center gap-1 pt-1 text-xs">
            <button
              v-if="activeInstance?.mode === 1"
              type="button"
              class="flex items-center gap-2 rounded-t-md border-x border-t px-3 py-1.5 font-medium transition"
              :class="
                rightTab === 'desktop'
                  ? 'border-slate-800 bg-slate-950 text-sky-300'
                  : 'border-transparent text-slate-400 hover:text-slate-200'
              "
              @click="rightTab = 'desktop'"
            >
              <span>桌面</span>
              <span
                class="h-1.5 w-1.5 rounded-full"
                :class="
                  activeInstance.status === 3
                    ? 'bg-emerald-400'
                    : activeInstance.status === 2
                      ? 'bg-amber-400 animate-pulse'
                      : activeInstance.status === 7
                        ? 'bg-rose-400'
                        : 'bg-slate-500'
                "
              />
            </button>

            <button
              type="button"
              class="flex items-center gap-2 rounded-t-md border-x border-t px-3 py-1.5 font-medium transition"
              :class="
                rightTab === 'terminal'
                  ? 'border-slate-800 bg-slate-950 text-sky-300'
                  : 'border-transparent text-slate-400 hover:text-slate-200'
              "
              @click="rightTab = 'terminal'"
            >
              <span>交互终端</span>
              <span
                v-if="activeInstance"
                class="h-1.5 w-1.5 rounded-full"
                :class="
                  activeInstance.status === 3
                    ? 'bg-emerald-400'
                    : activeInstance.status === 2
                      ? 'bg-amber-400 animate-pulse'
                      : activeInstance.status === 7
                        ? 'bg-rose-400'
                        : 'bg-slate-500'
                "
              />
            </button>

            <button
              type="button"
              class="flex items-center gap-2 rounded-t-md border-x border-t px-3 py-1.5 font-medium transition"
              :class="
                rightTab === 'build-log'
                  ? 'border-slate-800 bg-slate-950 text-sky-300'
                  : 'border-transparent text-slate-400 hover:text-slate-200'
              "
              @click="rightTab = 'build-log'"
            >
              <span>构建日志</span>
              <span
                v-if="activeJob"
                class="rounded bg-slate-800 px-1.5 py-0.2 font-mono text-[10px]"
                :class="
                  isBuildJobActive(activeJob.status)
                    ? 'text-sky-300 animate-pulse'
                    : activeJob.status === 2
                      ? 'text-emerald-300'
                      : activeJob.status === 3
                        ? 'text-rose-300'
                        : 'text-slate-400'
                "
              >
                {{ activeJob.id.slice(-8) }}
              </span>
            </button>
          </div>
        </div>

        <!-- Desktop View (v-show preserves noVNC session across tab switches) -->
        <div
          v-if="activeInstance && activeInstance.mode === 1"
          v-show="rightTab === 'desktop'"
          class="flex min-h-0 flex-1 flex-col"
        >
          <div class="flex shrink-0 items-center justify-between gap-3 border-b border-slate-800 bg-slate-900/40 px-3 py-1.5 text-[11px] text-slate-400">
            <div class="flex min-w-0 items-center gap-2">
              <span class="truncate font-medium text-slate-200">{{ activeInstance.name }}</span>
              <span class="shrink-0 rounded bg-emerald-500/15 px-1.5 py-0.5 font-mono text-[10px] text-emerald-300">
                桌面
              </span>
              <span class="shrink-0 rounded bg-slate-800 px-1.5 py-0.5 font-mono uppercase">
                {{ activeInstance.arch }}
              </span>
              <span class="shrink-0">{{ statusLabel(activeInstance.status) }}</span>
            </div>
            <div class="flex min-w-0 items-center gap-1.5">
              <span class="shrink-0 text-slate-500">产物目录（只读挂载）</span>
              <span class="truncate font-mono text-slate-300" :title="activeInstance.artifactHostPath">
                {{ activeInstance.artifactHostPath || '—' }}
              </span>
            </div>
          </div>

          <DesktopPane
            :instance="activeInstance"
            :serial-lines="activeSerialBuffer.lines"
            :serial-truncated="activeSerialBuffer.truncated"
            :visible="rightTab === 'desktop'"
            @instance-updated="upsertInstance"
            @notify="pushToast"
          />
        </div>

        <!-- Terminal View (v-show preserves Xterm.js session across tab switches) -->
        <div v-show="rightTab === 'terminal'" class="flex min-h-0 flex-1 flex-col">
          <div
            v-if="activeInstance"
            class="flex shrink-0 items-center justify-between gap-3 border-b border-slate-800 bg-slate-900/40 px-3 py-1.5 text-[11px] text-slate-400"
          >
            <div class="flex min-w-0 items-center gap-2">
              <span class="truncate font-medium text-slate-200">{{ activeInstance.name }}</span>
              <span
                class="shrink-0 rounded px-1.5 py-0.5 font-mono text-[10px]"
                :class="activeInstance.mode === 1 ? 'bg-emerald-500/15 text-emerald-300' : 'bg-slate-800 text-slate-300'"
              >
                {{ activeInstance.mode === 1 ? '桌面 SSH' : '容器' }}
              </span>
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
          <div
            v-else-if="activeInstance && activeInstance.mode === 1 && activeInstance.status === 2"
            class="flex flex-1 flex-col items-center justify-center p-8 text-center"
          >
            <div class="mb-2 flex items-center gap-2 text-sm font-medium text-amber-300">
              <span class="h-2 w-2 rounded-full bg-amber-400 animate-pulse" />
              <span>系统级实例启动引导中，SSH 终端尚未就绪</span>
            </div>
            <p class="mb-4 max-w-md text-xs text-slate-400">
              SSH 交互终端需等待检测到 SSH Banner 并进入 Running 状态后开放；引导期间可先切换到「桌面」标签观看实时开机画面与串口日志。
            </p>
            <button
              type="button"
              class="rounded border border-sky-500/40 bg-sky-500/15 px-3 py-1.5 text-xs font-medium text-sky-300 transition hover:bg-sky-500/25"
              @click="rightTab = 'desktop'"
            >
              前往桌面视图查看开机进度
            </button>
          </div>
          <div v-else class="flex flex-1 flex-col items-center justify-center p-8 text-center">
            <div class="mb-2 text-sm font-medium text-slate-300">
              {{ activeInstance ? `实例当前状态：${statusLabel(activeInstance.status)}` : '未选择运行中的实例' }}
            </div>
            <p class="max-w-md text-xs text-slate-500">
              在左侧选择目标架构与系统镜像（支持按 glibc / musl 版本筛选），点击“启动交叉打包终端”或“启动桌面实例”即可在此处交互操作。
            </p>
          </div>
        </div>

        <!-- Build Log View -->
        <div v-show="rightTab === 'build-log'" class="flex min-h-0 flex-1 flex-col">
          <BuildLogPane
            :job="activeJob"
            :lines="activeLogBuffer.lines"
            :truncated="activeLogBuffer.truncated"
            :loading="activeJobId !== null && loadingLogJobId === activeJobId"
            :cancelling="activeJobId !== null && !!cancellingJobIds[activeJobId]"
            :job-artifacts="activeJobArtifacts"
            @cancel="handleCancelBuild"
            @reload="loadBuildLogs"
            @clear="clearBuildLogBuffer"
            @view-artifacts="viewJobArtifacts"
          />
        </div>
      </main>
    </div>

    <!-- Single-service Session Token Prompt -->
    <div
      v-if="authRequired"
      class="fixed inset-0 z-50 flex items-center justify-center bg-slate-950/90 p-4 backdrop-blur-sm"
    >
      <form
        class="w-full max-w-md rounded-lg border border-slate-800 bg-slate-900 p-6 shadow-2xl"
        @submit.prevent="handleUnlock"
      >
        <div class="mb-1 text-base font-semibold text-sky-400">QDock 会话校验</div>
        <p class="mb-4 text-xs leading-relaxed text-slate-400">
          单服务模式下浏览器需提供会话 Token（默认写入
          <code class="rounded bg-slate-800 px-1 py-0.5 font-mono text-[11px] text-slate-200">DATA_ROOT/runtime/session-token</code>），
          也可直接通过 <code class="rounded bg-slate-800 px-1 py-0.5 font-mono text-[11px] text-slate-200">?token=...</code> 打开。
        </p>
        <label for="qdock-session-token-input" class="mb-1.5 block text-xs text-slate-300">
          会话 Token
        </label>
        <input
          id="qdock-session-token-input"
          v-model="tokenInput"
          type="password"
          autocomplete="off"
          placeholder="粘贴会话 Token"
          class="mb-2 w-full rounded border border-slate-700 bg-slate-950 px-3 py-2 font-mono text-xs text-slate-100 placeholder-slate-500 focus:border-sky-500 focus:outline-none"
        />
        <div v-if="tokenError" class="mb-3 rounded border border-rose-500/30 bg-rose-950/60 px-2.5 py-1.5 text-xs text-rose-300">
          {{ tokenError }}
        </div>
        <button
          type="submit"
          class="mt-1 w-full rounded-md bg-sky-600 px-3 py-2 text-xs font-medium text-white transition hover:bg-sky-500 disabled:cursor-not-allowed disabled:opacity-50"
          :disabled="unlocking"
        >
          {{ unlocking ? '校验中...' : '进入工作台' }}
        </button>
      </form>
    </div>

    <!-- Non-blocking Toast Notifications -->
    <ToastContainer :toasts="toasts" @dismiss="dismissToast" />
  </div>
</template>
