<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import RFB from '@novnc/novnc'
import { api, buildVncWsUrl } from '../api'
import { statusLabel, type InstanceItem, type InstanceSnapshotItem, type ToastKind } from '../types'

type DesktopConnState = 'idle' | 'connecting' | 'connected' | 'disconnected' | 'error'
type ActiveSnapshotPanel = 'none' | 'create' | 'list' | 'reset'

const SNAPSHOT_NAME_RE = /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/
const MAX_SNAPSHOT_DESC_LENGTH = 500

const props = withDefaults(
  defineProps<{
    instance: InstanceItem
    serialLines: string[]
    serialTruncated?: boolean
    visible?: boolean
  }>(),
  {
    serialTruncated: false,
    visible: true
  }
)

const emit = defineEmits<{
  'instance-updated': [instance: InstanceItem]
  notify: [kind: ToastKind, title: string, detail?: string]
}>()

const MAX_AUTO_RETRIES = 60
const INITIAL_RETRY_DELAY_MS = 1500
const MAX_RETRY_DELAY_MS = 2000
const MAX_RENDERED_SERIAL_LINES = 500
const ANSI_ESCAPE_RE = new RegExp('\\x1b\\[[0-?]*[ -/]*[@-~]', 'g')

function stripAnsi(line: string): string {
  return line.replace(ANSI_ESCAPE_RE, '')
}

const desktopRootRef = ref<HTMLDivElement | null>(null)
const viewportRef = ref<HTMLDivElement | null>(null)
const screenRef = ref<HTMLDivElement | null>(null)
const serialContainerRef = ref<HTMLDivElement | null>(null)

const connState = ref<DesktopConnState>('idle')
const connError = ref<string | null>(null)
const desktopName = ref<string>('')
const retryAttempt = ref<number>(0)
const isFullscreen = ref<boolean>(false)
const serialOpen = ref<boolean>(props.instance.status === 2)
const serialAutoScroll = ref<boolean>(true)

const snapshots = ref<InstanceSnapshotItem[]>([])
const loadingSnapshots = ref<boolean>(false)
const snapshotsError = ref<string | null>(null)
const activePanel = ref<ActiveSnapshotPanel>('none')
const snapshotNameInput = ref<string>('')
const snapshotDescInput = ref<string>('')
const createSnapshotError = ref<string | null>(null)
const creatingSnapshot = ref<boolean>(false)
const rollbackTargetName = ref<string | null>(null)
const rollingBackName = ref<string | null>(null)
const rollbackError = ref<string | null>(null)
const resettingOverlay = ref<boolean>(false)
const resetError = ref<string | null>(null)

let snapshotLoadSeq = 0
let snapshotOpEpoch = 0
let rfb: RFB | null = null
let rfbEpoch = 0
let retryTimer: number | null = null
let resizeTimer: number | null = null
let resizeObserver: ResizeObserver | null = null
let unmounted = false
let isProgrammaticSerialScroll = false

let activeListeners: {
  onConnect: () => void
  onDisconnect: (ev: Event) => void
  onCredentialsRequired: () => void
  onSecurityFailure: (ev: Event) => void
  onDesktopName: (ev: Event) => void
} | null = null

const isStarting = computed(() => props.instance.status === 2)
const isRunning = computed(() => props.instance.status === 3)
const isStopped = computed(() => props.instance.status === 5)
const isError = computed(() => props.instance.status === 7)
const canConnectStatus = computed(() => isStarting.value || isRunning.value)
const canInteract = computed(() => isRunning.value && connState.value === 'connected')
const isSnapshotBusy = computed(
  () => creatingSnapshot.value || rollingBackName.value !== null || resettingOverlay.value
)
const canCreateSnapshot = computed(() => isRunning.value && !isSnapshotBusy.value)
const canResetOverlay = computed(() => (isStopped.value || isError.value) && !isSnapshotBusy.value)
const isSnapshotNameValid = computed(() => SNAPSHOT_NAME_RE.test(snapshotNameInput.value))
const canSubmitSnapshot = computed(
  () =>
    canCreateSnapshot.value &&
    isSnapshotNameValid.value &&
    snapshotDescInput.value.trim().length <= MAX_SNAPSHOT_DESC_LENGTH
)
const resetButtonTitle = computed(() => {
  if (resettingOverlay.value) return '正在重置差分盘...'
  if (isSnapshotBusy.value) return '正在执行快照或回滚操作，请稍候'
  if (!isStopped.value && !isError.value) return '请先停止实例后再重置差分盘'
  return '删除当前差分盘并重新派生干净系统盘'
})
const createSnapshotTitle = computed(() => {
  if (creatingSnapshot.value) return '正在创建快照...'
  if (isSnapshotBusy.value) return '正在执行其他快照/重置操作'
  if (!isRunning.value) return '仅 Running 状态的实例支持创建快照'
  return '通过 QMP 在线保存当前虚拟机快照'
})
const activeBusyNotice = computed(() => {
  if (creatingSnapshot.value) return '正在创建在线快照，请勿关闭页面或操作虚拟机...'
  if (rollingBackName.value) return `正在回滚至快照 "${rollingBackName.value}"，请稍候...`
  if (resettingOverlay.value) return '正在销毁旧差分盘并重新派生干净差分盘...'
  return null
})

const renderedSerialLines = computed(() => {
  if (props.serialLines.length <= MAX_RENDERED_SERIAL_LINES) {
    return props.serialLines
  }
  return props.serialLines.slice(props.serialLines.length - MAX_RENDERED_SERIAL_LINES)
})

const serialHiddenCount = computed(() =>
  Math.max(0, props.serialLines.length - MAX_RENDERED_SERIAL_LINES)
)

const statusBadge = computed(() => {
  if (isError.value) {
    return {
      label: '启动/运行异常',
      pillClass: 'border-rose-500/35 bg-rose-500/10 text-rose-300',
      dotClass: 'bg-rose-400'
    }
  }
  if (isStarting.value) {
    return {
      label: '启动引导中 (SSH 就绪探测)',
      pillClass: 'border-amber-500/35 bg-amber-500/10 text-amber-300',
      dotClass: 'bg-amber-400 animate-pulse'
    }
  }
  if (isRunning.value) {
    return {
      label: '运行中 · 交互已解锁',
      pillClass: 'border-emerald-500/35 bg-emerald-500/10 text-emerald-300',
      dotClass: 'bg-emerald-400'
    }
  }
  return {
    label: statusLabel(props.instance.status),
    pillClass: 'border-slate-700 bg-slate-800/80 text-slate-300',
    dotClass: 'bg-slate-400'
  }
})

const connDotClass = computed(() => {
  switch (connState.value) {
    case 'connected':
      return 'bg-emerald-400'
    case 'connecting':
      return 'bg-amber-400 animate-pulse'
    case 'error':
      return 'bg-rose-500'
    default:
      return 'bg-slate-500'
  }
})

const connLabel = computed(() => {
  switch (connState.value) {
    case 'connected':
      return isRunning.value ? '已连接' : '已连接（只读预览）'
    case 'connecting':
      return retryAttempt.value > 0 ? `正在重连 (${retryAttempt.value})` : '正在连接桌面'
    case 'error':
      return '连接异常'
    case 'disconnected':
      return '未连接'
    default:
      return '等待连接'
  }
})

function clearRetryTimer() {
  if (retryTimer !== null) {
    window.clearTimeout(retryTimer)
    retryTimer = null
  }
}

function clearResizeTimer() {
  if (resizeTimer !== null) {
    window.clearTimeout(resizeTimer)
    resizeTimer = null
  }
}

function detachListeners(instance: RFB) {
  if (!activeListeners) return
  instance.removeEventListener('connect', activeListeners.onConnect)
  instance.removeEventListener('disconnect', activeListeners.onDisconnect)
  instance.removeEventListener('credentialsrequired', activeListeners.onCredentialsRequired)
  instance.removeEventListener('securityfailure', activeListeners.onSecurityFailure)
  instance.removeEventListener('desktopname', activeListeners.onDesktopName)
  activeListeners = null
}

function disposeRfb(clearCanvas = false) {
  rfbEpoch += 1
  const current = rfb
  rfb = null
  if (current) {
    detachListeners(current)
    try {
      current.disconnect()
    } catch {
      // ignore teardown errors from partially initialized RFB sessions
    }
  }
  if (clearCanvas && screenRef.value) {
    screenRef.value.replaceChildren()
  }
}

function refreshViewportScale() {
  if (!rfb || !viewportRef.value) return
  if (viewportRef.value.clientWidth === 0 || viewportRef.value.clientHeight === 0) return
  try {
    // Re-assigning scaleViewport forces noVNC to recalculate canvas scaling.
    rfb.scaleViewport = true
  } catch {
    // ignore transient scaling error while tearing down
  }
}

function scheduleViewportScale() {
  if (resizeTimer !== null) return
  resizeTimer = window.setTimeout(() => {
    resizeTimer = null
    refreshViewportScale()
  }, 60)
}

function focusDesktop() {
  if (!rfb || !isRunning.value || connState.value !== 'connected') return
  try {
    rfb.focus({ preventScroll: true })
  } catch {
    // ignore focus failures when element is hidden
  }
}

function scheduleAutoRetry() {
  clearRetryTimer()
  if (unmounted || !isStarting.value) return
  if (retryAttempt.value >= MAX_AUTO_RETRIES) {
    connState.value = 'error'
    connError.value = `在 Starting 阶段自动重连已达上限（${MAX_AUTO_RETRIES} 次），请检查容器状态或点击“重连桌面”。`
    return
  }

  retryAttempt.value += 1
  const delay = Math.min(INITIAL_RETRY_DELAY_MS + (retryAttempt.value - 1) * 250, MAX_RETRY_DELAY_MS)
  retryTimer = window.setTimeout(() => {
    retryTimer = null
    if (!unmounted && isStarting.value) {
      connect(props.instance.id, true)
    }
  }, delay)
}

function connect(instanceId: string, isRetry = false) {
  clearRetryTimer()
  disposeRfb(true)

  if (!canConnectStatus.value || !screenRef.value) {
    connState.value = isError.value ? 'error' : 'disconnected'
    connError.value = isError.value ? props.instance.lastError || '实例启动或运行失败，已断开桌面连接。' : null
    return
  }

  if (!isRetry) {
    retryAttempt.value = 0
  }

  connState.value = 'connecting'
  connError.value = null
  desktopName.value = ''

  const epoch = rfbEpoch + 1
  rfbEpoch = epoch

  let client: RFB
  try {
    client = new RFB(screenRef.value, buildVncWsUrl(instanceId), { shared: true })
  } catch (err) {
    connState.value = 'error'
    connError.value = err instanceof Error ? err.message : '初始化 noVNC 客户端失败'
    if (isStarting.value) {
      scheduleAutoRetry()
    }
    return
  }

  client.background = '#020617'
  client.clipViewport = false
  client.resizeSession = false
  client.scaleViewport = true
  client.focusOnClick = true
  client.showDotCursor = true
  client.viewOnly = props.instance.status !== 3

  let securityFailureMessage: string | null = null

  const onConnect = () => {
    if (unmounted || epoch !== rfbEpoch) return
    clearRetryTimer()
    retryAttempt.value = 0
    connState.value = 'connected'
    connError.value = null
    client.viewOnly = props.instance.status !== 3
    refreshViewportScale()
    if (props.visible) {
      focusDesktop()
    }
  }

  const onDisconnect = (ev: Event) => {
    if (unmounted || epoch !== rfbEpoch) return
    detachListeners(client)
    rfb = null

    const clean = (ev as CustomEvent<{ clean?: boolean }>).detail?.clean === true
    if (isError.value) {
      connState.value = 'error'
      connError.value = props.instance.lastError || '实例已进入 Error 状态，VNC 会话已断开。'
      return
    }

    if (securityFailureMessage) {
      connState.value = 'error'
      connError.value = securityFailureMessage
      return
    }

    if (isStarting.value) {
      connState.value = 'disconnected'
      connError.value = clean
        ? 'VNC 连接已关闭，实例仍在启动引导中，正在等待重试...'
        : 'VNC 端口尚未就绪或连接中断，正在自动重试...'
      scheduleAutoRetry()
      return
    }

    connState.value = clean ? 'disconnected' : 'error'
    connError.value = clean
      ? 'VNC 桌面会话已断开。'
      : '无法建立或维持 VNC 连接，请确认实例已运行且可访问后点击“重连桌面”。'
  }

  const onCredentialsRequired = () => {
    if (unmounted || epoch !== rfbEpoch) return
    securityFailureMessage = 'VNC 服务要求额外认证凭据，当前暂未配置桌面 VNC 密码。'
    connState.value = 'error'
    connError.value = securityFailureMessage
    clearRetryTimer()
    try {
      client.disconnect()
    } catch {
      // ignore
    }
  }

  const onSecurityFailure = (ev: Event) => {
    if (unmounted || epoch !== rfbEpoch) return
    const detail = (ev as CustomEvent<{ status?: number; reason?: string }>).detail
    securityFailureMessage = detail?.reason
      ? `VNC 安全握手失败：${detail.reason}`
      : `VNC 安全握手失败（状态码 ${detail?.status ?? '未知'}）`
  }

  const onDesktopName = (ev: Event) => {
    if (unmounted || epoch !== rfbEpoch) return
    const name = (ev as CustomEvent<{ name?: string }>).detail?.name
    if (typeof name === 'string') {
      desktopName.value = name
    }
  }

  activeListeners = {
    onConnect,
    onDisconnect,
    onCredentialsRequired,
    onSecurityFailure,
    onDesktopName
  }

  client.addEventListener('connect', onConnect)
  client.addEventListener('disconnect', onDisconnect)
  client.addEventListener('credentialsrequired', onCredentialsRequired)
  client.addEventListener('securityfailure', onSecurityFailure)
  client.addEventListener('desktopname', onDesktopName)

  rfb = client
}

function handleReconnect() {
  if (!canConnectStatus.value) return
  connect(props.instance.id, false)
}

function handleCtrlAltDel() {
  if (!rfb || !canInteract.value) return
  rfb.sendCtrlAltDel()
  focusDesktop()
}

function syncFullscreenState() {
  isFullscreen.value = document.fullscreenElement !== null && document.fullscreenElement === document.documentElement
  void nextTick(() => {
    window.requestAnimationFrame(() => {
      refreshViewportScale()
    })
  })
}

async function toggleFullscreen() {
  try {
    if (document.fullscreenElement) {
      await document.exitFullscreen()
    } else if (document.documentElement.requestFullscreen) {
      // 必须对 documentElement 请求全屏：noVNC 在触屏设备上会用挂在 document.body 下的
      // fixed canvas 绘制虚拟光标，若只让桌面容器进入全屏，该 canvas 不在全屏元素子树内，
      // 浏览器不会渲染它，表现为全屏后鼠标移到桌面上看不到光标。
      await document.documentElement.requestFullscreen()
    }
  } catch {
    // 浏览器策略阻止全屏时静默忽略，避免产生未处理 Promise 拒绝
  }
}

function scrollSerialToBottom() {
  const el = serialContainerRef.value
  if (!el) return
  isProgrammaticSerialScroll = true
  el.scrollTop = el.scrollHeight
  window.requestAnimationFrame(() => {
    isProgrammaticSerialScroll = false
  })
}

function handleSerialScroll() {
  if (isProgrammaticSerialScroll) return
  const el = serialContainerRef.value
  if (!el) return
  const distanceToBottom = el.scrollHeight - el.scrollTop - el.clientHeight
  if (distanceToBottom > 28) {
    serialAutoScroll.value = false
  } else if (distanceToBottom <= 12) {
    serialAutoScroll.value = true
  }
}

function toggleSerialPanel() {
  serialOpen.value = !serialOpen.value
  if (serialOpen.value && serialAutoScroll.value) {
    void nextTick(scrollSerialToBottom)
  }
  void nextTick(() => {
    window.requestAnimationFrame(() => {
      refreshViewportScale()
    })
  })
}

function serialLineClass(line: string): string {
  if (line.startsWith('[QDock][qemu-runner]')) return 'text-sky-300'
  if (line.includes('UEFI') || line.includes('BdsDxe') || line.includes('EFI')) return 'text-indigo-300'
  if (line.toLowerCase().includes('error') || line.toLowerCase().includes('panic')) return 'text-rose-300'
  return 'text-slate-300'
}

function errorText(err: unknown): string {
  return err instanceof Error ? err.message : String(err)
}

function formatSnapshotTime(value: string): string {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  return date.toLocaleString('zh-CN', { hour12: false })
}

function resetSnapshotUiState(clearList = false) {
  activePanel.value = 'none'
  snapshotNameInput.value = ''
  snapshotDescInput.value = ''
  createSnapshotError.value = null
  rollbackTargetName.value = null
  rollbackError.value = null
  resetError.value = null
  creatingSnapshot.value = false
  rollingBackName.value = null
  resettingOverlay.value = false
  if (clearList) {
    snapshots.value = []
    snapshotsError.value = null
    loadingSnapshots.value = false
  }
}

async function loadSnapshots(instanceId = props.instance.id) {
  const seq = ++snapshotLoadSeq
  loadingSnapshots.value = true
  snapshotsError.value = null
  try {
    const list = await api.getSnapshots(instanceId)
    if (unmounted || seq !== snapshotLoadSeq || props.instance.id !== instanceId) {
      return
    }
    snapshots.value = list
  } catch (err) {
    if (unmounted || seq !== snapshotLoadSeq || props.instance.id !== instanceId) {
      return
    }
    snapshotsError.value = errorText(err)
  } finally {
    if (!unmounted && seq === snapshotLoadSeq) {
      loadingSnapshots.value = false
    }
  }
}

function openCreateSnapshotPanel() {
  if (!canCreateSnapshot.value) return
  if (activePanel.value === 'create') {
    activePanel.value = 'none'
    return
  }
  createSnapshotError.value = null
  rollbackTargetName.value = null
  rollbackError.value = null
  resetError.value = null
  activePanel.value = 'create'
}

function toggleSnapshotsPanel() {
  if (activePanel.value === 'list') {
    if (!isSnapshotBusy.value) {
      activePanel.value = 'none'
      rollbackTargetName.value = null
    }
    return
  }
  createSnapshotError.value = null
  rollbackTargetName.value = null
  rollbackError.value = null
  resetError.value = null
  activePanel.value = 'list'
  void loadSnapshots(props.instance.id)
}

function openResetPanel() {
  if (!canResetOverlay.value) return
  if (activePanel.value === 'reset') {
    activePanel.value = 'none'
    return
  }
  createSnapshotError.value = null
  rollbackTargetName.value = null
  rollbackError.value = null
  resetError.value = null
  activePanel.value = 'reset'
  void loadSnapshots(props.instance.id)
}

function closeActivePanel() {
  if (isSnapshotBusy.value) return
  activePanel.value = 'none'
  rollbackTargetName.value = null
  createSnapshotError.value = null
  rollbackError.value = null
  resetError.value = null
}

function handleDocumentKeydown(ev: KeyboardEvent) {
  if (ev.key === 'Escape' && activePanel.value !== 'none' && !isSnapshotBusy.value) {
    closeActivePanel()
  }
}

async function handleCreateSnapshot() {
  if (!canSubmitSnapshot.value) return
  const instanceId = props.instance.id
  const snapshotName = snapshotNameInput.value
  const description = snapshotDescInput.value.trim() || undefined
  const epoch = snapshotOpEpoch

  creatingSnapshot.value = true
  createSnapshotError.value = null
  try {
    await api.createSnapshot(instanceId, { snapshotName, description })
    if (unmounted || epoch !== snapshotOpEpoch || props.instance.id !== instanceId) {
      return
    }
    snapshotNameInput.value = ''
    snapshotDescInput.value = ''
    activePanel.value = 'list'
    emit('notify', 'success', `快照已创建：${snapshotName}`, `实例 ${props.instance.name}`)
    await loadSnapshots(instanceId)
  } catch (err) {
    if (unmounted || epoch !== snapshotOpEpoch || props.instance.id !== instanceId) {
      return
    }
    const message = errorText(err)
    createSnapshotError.value = message
    emit('notify', 'error', `创建快照失败：${snapshotName}`, message)
  } finally {
    if (!unmounted && epoch === snapshotOpEpoch) {
      creatingSnapshot.value = false
    }
  }
}

async function handleConfirmRollback(name: string) {
  if (!isRunning.value || isSnapshotBusy.value) return
  const instanceId = props.instance.id
  const epoch = snapshotOpEpoch

  rollingBackName.value = name
  rollbackError.value = null
  try {
    const res = await api.rollbackSnapshot(instanceId, name)
    if (unmounted || epoch !== snapshotOpEpoch || props.instance.id !== instanceId) {
      return
    }
    rollbackTargetName.value = null
    emit('instance-updated', res.instance)
    emit(
      'notify',
      res.paused ? 'warning' : 'success',
      res.paused ? `快照已回滚（虚拟机当前暂停）：${name}` : `已回滚至快照：${name}`,
      res.message
    )
    if (props.visible) {
      focusDesktop()
    }
  } catch (err) {
    if (unmounted || epoch !== snapshotOpEpoch || props.instance.id !== instanceId) {
      return
    }
    const message = errorText(err)
    rollbackError.value = message
    emit('notify', 'error', `回滚快照失败：${name}`, message)
  } finally {
    if (!unmounted && epoch === snapshotOpEpoch) {
      rollingBackName.value = null
    }
  }
}

async function handleConfirmResetOverlay() {
  if (!canResetOverlay.value) return
  const instanceId = props.instance.id
  const epoch = snapshotOpEpoch

  resettingOverlay.value = true
  resetError.value = null
  try {
    const res = await api.resetInstance(instanceId)
    if (unmounted || epoch !== snapshotOpEpoch || props.instance.id !== instanceId) {
      return
    }
    snapshots.value = []
    snapshotsError.value = null
    activePanel.value = 'none'
    emit('instance-updated', res.instance)
    emit(
      'notify',
      res.canRestart ? 'success' : 'warning',
      `已重置差分盘：${props.instance.name}`,
      res.message
    )
  } catch (err) {
    if (unmounted || epoch !== snapshotOpEpoch || props.instance.id !== instanceId) {
      return
    }
    const message = errorText(err)
    resetError.value = message
    emit('notify', 'error', `重置差分盘失败：${props.instance.name}`, message)
  } finally {
    if (!unmounted && epoch === snapshotOpEpoch) {
      resettingOverlay.value = false
    }
  }
}

watch(
  () => props.instance.id,
  (newId) => {
    snapshotOpEpoch += 1
    snapshotLoadSeq += 1
    resetSnapshotUiState(true)
    void loadSnapshots(newId)

    clearRetryTimer()
    retryAttempt.value = 0
    connError.value = null
    desktopName.value = ''
    serialOpen.value = props.instance.status === 2
    serialAutoScroll.value = true
    if (canConnectStatus.value) {
      connect(newId, false)
    } else {
      disposeRfb(true)
      connState.value = isError.value ? 'error' : 'disconnected'
      connError.value = isError.value ? props.instance.lastError || '实例启动或运行失败。' : null
    }
  }
)

watch(
  () => props.instance.status,
  (newStatus, oldStatus) => {
    if (newStatus !== 3 && !isSnapshotBusy.value) {
      if (activePanel.value === 'create') {
        activePanel.value = 'none'
        createSnapshotError.value = null
      }
      rollbackTargetName.value = null
    }
    if (newStatus !== 5 && newStatus !== 7 && !isSnapshotBusy.value && activePanel.value === 'reset') {
      activePanel.value = 'none'
      resetError.value = null
    }

    if (newStatus === 3) {
      // 切到 Running：停止 Starting 阶段的自动重试，解锁交互，并自动折叠串口日志。
      clearRetryTimer()
      retryAttempt.value = 0
      if (oldStatus === 2) {
        serialOpen.value = false
      }
      if (rfb) {
        rfb.viewOnly = false
        refreshViewportScale()
        if (props.visible && connState.value === 'connected') {
          focusDesktop()
        }
      } else {
        connect(props.instance.id, false)
      }
      return
    }

    if (newStatus === 2) {
      serialOpen.value = true
      if (rfb) {
        rfb.viewOnly = true
      } else if (oldStatus !== 2) {
        connect(props.instance.id, false)
      }
      return
    }

    // Error / Stopped / Stopping / Destroyed 等状态：停止重试并断开连接。
    clearRetryTimer()
    disposeRfb(true)
    connState.value = newStatus === 7 ? 'error' : 'disconnected'
    connError.value =
      newStatus === 7
        ? props.instance.lastError || '实例已进入 Error 状态，桌面连接已断开。'
        : null
  }
)

watch(
  () => props.visible,
  (isVisible) => {
    if (!isVisible) return
    void nextTick(() => {
      window.requestAnimationFrame(() => {
        refreshViewportScale()
        focusDesktop()
      })
    })
  }
)

watch(
  () => props.serialLines.length,
  () => {
    if (serialOpen.value && serialAutoScroll.value) {
      void nextTick(scrollSerialToBottom)
    }
  }
)

onMounted(() => {
  unmounted = false
  document.addEventListener('fullscreenchange', syncFullscreenState)
  document.addEventListener('keydown', handleDocumentKeydown)

  if (viewportRef.value) {
    resizeObserver = new ResizeObserver(() => {
      scheduleViewportScale()
    })
    resizeObserver.observe(viewportRef.value)
  }

  if (canConnectStatus.value) {
    connect(props.instance.id, false)
  } else {
    connState.value = isError.value ? 'error' : 'disconnected'
    connError.value = isError.value ? props.instance.lastError || '实例启动或运行失败。' : null
  }

  if (serialOpen.value && props.serialLines.length > 0) {
    void nextTick(scrollSerialToBottom)
  }

  void loadSnapshots(props.instance.id)
})

onBeforeUnmount(() => {
  unmounted = true
  snapshotOpEpoch += 1
  snapshotLoadSeq += 1
  clearRetryTimer()
  clearResizeTimer()
  document.removeEventListener('fullscreenchange', syncFullscreenState)
  document.removeEventListener('keydown', handleDocumentKeydown)
  if (document.fullscreenElement) {
    void document.exitFullscreen().catch(() => {})
  }
  resizeObserver?.disconnect()
  resizeObserver = null
  disposeRfb(true)
})
</script>

<template>
  <div
    ref="desktopRootRef"
    class="flex flex-col bg-slate-950"
    :class="isFullscreen ? 'fixed inset-0 z-[100]' : 'min-h-0 flex-1'"
  >
    <!-- Toolbar -->
    <div class="flex shrink-0 flex-wrap items-center justify-between gap-2 border-b border-slate-800 bg-slate-900/70 px-3 py-1.5 text-xs">
      <div class="flex min-w-0 flex-wrap items-center gap-2">
        <span class="inline-block h-2 w-2 shrink-0 rounded-full" :class="connDotClass" />
        <span class="font-mono text-[11px] text-slate-300">/ws/vnc/{{ instance.id }}</span>
        <span class="text-[11px] text-slate-400">{{ connLabel }}</span>
        <span
          class="inline-flex items-center gap-1.5 rounded-full border px-2 py-0.5 text-[10px] font-medium"
          :class="statusBadge.pillClass"
        >
          <span class="h-1.5 w-1.5 rounded-full" :class="statusBadge.dotClass" />
          <span>{{ statusBadge.label }}</span>
        </span>
        <span
          v-if="desktopName"
          class="max-w-48 truncate rounded bg-slate-800 px-1.5 py-0.5 font-mono text-[10px] text-slate-300"
          :title="desktopName"
        >
          {{ desktopName }}
        </span>
      </div>

      <div class="flex flex-wrap items-center gap-1.5 text-[11px]">
        <button
          type="button"
          class="rounded border px-2 py-0.5 transition disabled:cursor-not-allowed disabled:opacity-45"
          :class="
            activePanel === 'create'
              ? 'border-sky-500/40 bg-sky-500/15 text-sky-300'
              : 'border-slate-700 bg-slate-800 text-slate-200 hover:bg-slate-700'
          "
          :disabled="!canCreateSnapshot"
          :title="createSnapshotTitle"
          @click="openCreateSnapshotPanel"
        >
          {{ creatingSnapshot ? '创建中...' : '创建快照' }}
        </button>
        <button
          type="button"
          class="rounded border px-2 py-0.5 transition"
          :class="
            activePanel === 'list'
              ? 'border-sky-500/40 bg-sky-500/15 text-sky-300'
              : 'border-slate-700 bg-slate-800 text-slate-200 hover:bg-slate-700'
          "
          title="查看快照列表并回滚"
          @click="toggleSnapshotsPanel"
        >
          快照 ({{ snapshots.length }})
        </button>
        <button
          type="button"
          class="rounded border px-2 py-0.5 transition disabled:cursor-not-allowed disabled:opacity-45"
          :class="
            activePanel === 'reset'
              ? 'border-rose-500/45 bg-rose-500/20 text-rose-200'
              : 'border-rose-500/30 bg-rose-500/10 text-rose-300 hover:bg-rose-500/20'
          "
          :disabled="!canResetOverlay"
          :title="resetButtonTitle"
          @click="openResetPanel"
        >
          {{ resettingOverlay ? '重置中...' : '重置差分盘' }}
        </button>
        <span class="mx-0.5 h-3.5 w-px bg-slate-700/80" />
        <button
          type="button"
          class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-slate-200 transition hover:bg-slate-700 disabled:cursor-not-allowed disabled:opacity-45"
          :disabled="!canInteract"
          title="向虚拟机发送 Ctrl+Alt+Del 组合键"
          @click="handleCtrlAltDel"
        >
          Ctrl+Alt+Del
        </button>
        <button
          type="button"
          class="rounded border px-2 py-0.5 transition"
          :class="
            serialOpen
              ? 'border-sky-500/40 bg-sky-500/15 text-sky-300'
              : 'border-slate-700 bg-slate-800 text-slate-200 hover:bg-slate-700'
          "
          @click="toggleSerialPanel"
        >
          {{ serialOpen ? '折叠串口日志' : `串口日志 (${serialLines.length})` }}
        </button>
        <button
          type="button"
          class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-slate-200 transition hover:bg-slate-700 disabled:cursor-not-allowed disabled:opacity-45"
          :disabled="!canConnectStatus"
          @click="handleReconnect"
        >
          重连桌面
        </button>
        <button
          type="button"
          class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-slate-200 transition hover:bg-slate-700"
          @click="toggleFullscreen"
        >
          {{ isFullscreen ? '退出全屏' : '全屏' }}
        </button>
      </div>
    </div>

    <!-- Snapshot / Rollback / Reset In-Progress Banner -->
    <div
      v-if="activeBusyNotice"
      class="flex shrink-0 items-center gap-2 border-b border-sky-500/30 bg-sky-950/40 px-3 py-1.5 text-[11px] text-sky-200"
    >
      <span class="h-1.5 w-1.5 shrink-0 rounded-full bg-sky-400 animate-pulse" />
      <span>{{ activeBusyNotice }}</span>
    </div>

    <!-- Create Snapshot Panel -->
    <div
      v-if="activePanel === 'create'"
      class="shrink-0 border-b border-slate-800 bg-slate-900/95 px-3 py-2.5 text-xs"
    >
      <div class="mb-2 flex items-center justify-between gap-2">
        <span class="font-medium text-slate-200">创建在线快照（QMP savevm）</span>
        <button
          type="button"
          class="rounded border border-slate-700 bg-slate-800 px-1.5 py-0.5 text-[10px] text-slate-300 hover:bg-slate-700 disabled:opacity-45"
          :disabled="isSnapshotBusy"
          @click="closeActivePanel"
        >
          关闭
        </button>
      </div>
      <form class="flex flex-col gap-2 sm:flex-row sm:items-start" @submit.prevent="handleCreateSnapshot">
        <div class="min-w-0 flex-1">
          <input
            v-model="snapshotNameInput"
            type="text"
            maxlength="64"
            placeholder="快照名称（如 clean-v1）"
            class="w-full rounded border bg-slate-950 px-2.5 py-1 font-mono text-xs text-slate-100 placeholder-slate-500 focus:outline-none"
            :class="
              snapshotNameInput.length > 0 && !isSnapshotNameValid
                ? 'border-rose-500/60 focus:border-rose-500'
                : 'border-slate-700 focus:border-sky-500'
            "
            :disabled="isSnapshotBusy"
          />
          <p
            class="mt-1 text-[10px]"
            :class="snapshotNameInput.length > 0 && !isSnapshotNameValid ? 'text-rose-300' : 'text-slate-400'"
          >
            1–64 位 ASCII 字符（字母、数字、点、下划线、连字符），须以字母或数字开头
          </p>
        </div>
        <div class="min-w-0 flex-1">
          <input
            v-model="snapshotDescInput"
            type="text"
            :maxlength="MAX_SNAPSHOT_DESC_LENGTH"
            placeholder="备注描述（可选，最多 500 字）"
            class="w-full rounded border border-slate-700 bg-slate-950 px-2.5 py-1 text-xs text-slate-100 placeholder-slate-500 focus:border-sky-500 focus:outline-none"
            :disabled="isSnapshotBusy"
          />
        </div>
        <div class="flex shrink-0 items-center gap-1.5">
          <button
            type="submit"
            class="rounded border border-sky-500/40 bg-sky-600 px-3 py-1 text-xs font-medium text-white transition hover:bg-sky-500 disabled:cursor-not-allowed disabled:opacity-45"
            :disabled="!canSubmitSnapshot"
          >
            {{ creatingSnapshot ? '创建中...' : '确认创建' }}
          </button>
          <button
            type="button"
            class="rounded border border-slate-700 bg-slate-800 px-2.5 py-1 text-xs text-slate-300 hover:bg-slate-700 disabled:opacity-45"
            :disabled="isSnapshotBusy"
            @click="closeActivePanel"
          >
            取消
          </button>
        </div>
      </form>
      <div
        v-if="createSnapshotError"
        class="mt-2 rounded border border-rose-500/35 bg-rose-950/50 px-2.5 py-1.5 text-[11px] leading-relaxed text-rose-200 break-words"
      >
        {{ createSnapshotError }}
      </div>
    </div>

    <!-- Snapshots List & Rollback Panel -->
    <div
      v-else-if="activePanel === 'list'"
      class="shrink-0 border-b border-slate-800 bg-slate-900/95 px-3 py-2.5 text-xs"
    >
      <div class="mb-2 flex items-center justify-between gap-2">
        <div class="flex items-center gap-2">
          <span class="font-medium text-slate-200">实例快照列表 ({{ snapshots.length }})</span>
          <span v-if="!isRunning" class="text-[10px] text-amber-300">
            仅 Running 状态可执行回滚
          </span>
        </div>
        <div class="flex items-center gap-1.5">
          <button
            type="button"
            class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-[10px] text-slate-300 hover:bg-slate-700 disabled:opacity-45"
            :disabled="loadingSnapshots || isSnapshotBusy"
            @click="loadSnapshots(instance.id)"
          >
            {{ loadingSnapshots ? '刷新中...' : '刷新' }}
          </button>
          <button
            type="button"
            class="rounded border border-slate-700 bg-slate-800 px-1.5 py-0.5 text-[10px] text-slate-300 hover:bg-slate-700 disabled:opacity-45"
            :disabled="isSnapshotBusy"
            @click="closeActivePanel"
          >
            关闭
          </button>
        </div>
      </div>

      <div
        v-if="snapshotsError"
        class="mb-2 rounded border border-rose-500/35 bg-rose-950/50 px-2.5 py-1.5 text-[11px] text-rose-200 break-words"
      >
        {{ snapshotsError }}
      </div>
      <div
        v-if="rollbackError"
        class="mb-2 rounded border border-rose-500/35 bg-rose-950/50 px-2.5 py-1.5 text-[11px] text-rose-200 break-words"
      >
        {{ rollbackError }}
      </div>

      <div
        v-if="loadingSnapshots && snapshots.length === 0"
        class="rounded border border-slate-800 bg-slate-950/60 px-3 py-3 text-center text-[11px] text-slate-400"
      >
        正在加载快照列表...
      </div>
      <div
        v-else-if="snapshots.length === 0"
        class="rounded border border-dashed border-slate-800 bg-slate-950/50 px-3 py-3 text-center text-[11px] text-slate-500"
      >
        暂无快照记录，实例运行中可点击工具栏“创建快照”保存当前状态。
      </div>
      <div v-else class="max-h-48 space-y-1.5 overflow-y-auto pr-1">
        <div
          v-for="snap in snapshots"
          :key="snap.id"
          class="flex flex-wrap items-center justify-between gap-2 rounded border border-slate-800 bg-slate-950/70 px-2.5 py-2"
        >
          <div class="min-w-0 flex-1">
            <div class="flex flex-wrap items-center gap-2">
              <span class="font-mono text-xs font-medium text-slate-100">{{ snap.snapshotName }}</span>
              <span class="font-mono text-[10px] text-slate-500">{{ formatSnapshotTime(snap.createdAt) }}</span>
            </div>
            <div v-if="snap.description" class="mt-0.5 break-words text-[11px] text-slate-400">
              {{ snap.description }}
            </div>
          </div>
          <div class="flex shrink-0 items-center gap-1.5">
            <template v-if="rollbackTargetName === snap.snapshotName">
              <span class="text-[10px] text-amber-300">将丢失当前未保存状态，确认？</span>
              <button
                type="button"
                class="rounded border border-amber-500/45 bg-amber-600/80 px-2 py-0.5 text-[11px] font-medium text-white hover:bg-amber-500 disabled:cursor-not-allowed disabled:opacity-45"
                :disabled="!isRunning || isSnapshotBusy"
                @click="handleConfirmRollback(snap.snapshotName)"
              >
                {{ rollingBackName === snap.snapshotName ? '回滚中...' : '确认回滚' }}
              </button>
              <button
                type="button"
                class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-[11px] text-slate-300 hover:bg-slate-700 disabled:opacity-45"
                :disabled="isSnapshotBusy"
                @click="rollbackTargetName = null"
              >
                取消
              </button>
            </template>
            <button
              v-else
              type="button"
              class="rounded border border-amber-500/35 bg-amber-500/10 px-2 py-0.5 text-[11px] text-amber-200 transition hover:bg-amber-500/20 disabled:cursor-not-allowed disabled:opacity-45"
              :disabled="!isRunning || isSnapshotBusy"
              :title="isRunning ? `回滚至快照 ${snap.snapshotName}` : '仅 Running 状态可执行回滚'"
              @click="
                rollbackError = null;
                rollbackTargetName = snap.snapshotName
              "
            >
              回滚
            </button>
          </div>
        </div>
      </div>
    </div>

    <!-- Reset Overlay Confirmation Panel -->
    <div
      v-else-if="activePanel === 'reset'"
      class="shrink-0 border-b border-rose-500/30 bg-rose-950/35 px-3 py-2.5 text-xs"
    >
      <div class="mb-1.5 flex items-center justify-between gap-2">
        <span class="font-medium text-rose-200">确认一键重置差分盘</span>
        <button
          type="button"
          class="rounded border border-slate-700 bg-slate-800 px-1.5 py-0.5 text-[10px] text-slate-300 hover:bg-slate-700 disabled:opacity-45"
          :disabled="isSnapshotBusy"
          @click="closeActivePanel"
        >
          关闭
        </button>
      </div>
      <p class="mb-2 text-[11px] leading-relaxed text-slate-200">
        此操作将删除当前差分盘并重新基于只读基础盘派生干净系统盘，清空虚拟机内的所有系统盘改动，同时删除该实例所有已记录的历史快照（当前共
        <span class="font-mono font-semibold text-rose-200">{{ snapshots.length }}</span>
        条）。基础盘目录与产物目录不会被删除或修改。
      </p>
      <p
        v-if="isError"
        class="mb-2 rounded border border-amber-500/30 bg-amber-950/40 px-2.5 py-1.5 text-[11px] text-amber-200"
      >
        当前实例处于 Error 状态，重置后状态将保持 Error（状态机仅允许 Error → Destroyed，不可直接重启），如需重新运行请销毁后新建实例。
      </p>
      <div
        v-if="resetError"
        class="mb-2 rounded border border-rose-500/40 bg-rose-950/60 px-2.5 py-1.5 text-[11px] text-rose-200 break-words"
      >
        {{ resetError }}
      </div>
      <div class="flex items-center gap-2">
        <button
          type="button"
          class="rounded border border-rose-500/50 bg-rose-600 px-3 py-1 text-xs font-medium text-white transition hover:bg-rose-500 disabled:cursor-not-allowed disabled:opacity-45"
          :disabled="!canResetOverlay"
          @click="handleConfirmResetOverlay"
        >
          {{ resettingOverlay ? '重置中...' : '确认重置' }}
        </button>
        <button
          type="button"
          class="rounded border border-slate-700 bg-slate-800 px-2.5 py-1 text-xs text-slate-200 hover:bg-slate-700 disabled:opacity-45"
          :disabled="isSnapshotBusy"
          @click="closeActivePanel"
        >
          取消
        </button>
      </div>
    </div>

    <!-- Starting Progress Banner -->
    <div
      v-if="isStarting"
      class="flex shrink-0 items-center justify-between gap-3 border-b border-amber-500/25 bg-amber-950/35 px-3 py-1.5 text-[11px] text-amber-200"
    >
      <div class="flex min-w-0 items-center gap-2">
        <span class="h-1.5 w-1.5 shrink-0 rounded-full bg-amber-400 animate-pulse" />
        <span class="truncate">
          正在引导虚拟机内核与桌面环境，当前已开放 VNC 开机画面预览（只读）；检测到 SSH Banner 后自动解锁键盘鼠标交互。
        </span>
      </div>
      <span v-if="retryAttempt > 0" class="shrink-0 font-mono text-[10px] text-amber-300">
        重试 {{ retryAttempt }}/{{ MAX_AUTO_RETRIES }}
      </span>
    </div>

    <!-- Error / Status Notice -->
    <div
      v-else-if="isError"
      class="flex shrink-0 items-center justify-between gap-3 border-b border-rose-500/30 bg-rose-950/50 px-3 py-2 text-xs text-rose-200"
    >
      <span class="break-words">{{ instance.lastError || connError || '实例启动或运行失败，已停止自动重连。' }}</span>
    </div>

    <div
      v-if="connError && !isError"
      class="flex shrink-0 items-center justify-between gap-3 border-b border-slate-800 bg-slate-900/90 px-3 py-1.5 text-[11px]"
      :class="connState === 'error' ? 'text-rose-300' : 'text-amber-200'"
    >
      <span class="break-words">{{ connError }}</span>
      <button
        v-if="canConnectStatus"
        type="button"
        class="shrink-0 rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-[11px] text-slate-200 hover:bg-slate-700"
        @click="handleReconnect"
      >
        立即重试
      </button>
    </div>

    <!-- Canvas Viewport -->
    <div
      ref="viewportRef"
      class="relative min-h-0 flex-1 overflow-hidden bg-slate-950"
    >
      <div
        ref="screenRef"
        class="h-full w-full"
        @mousedown="focusDesktop"
      />

      <!-- Connecting / Unavailable Overlay -->
      <div
        v-if="connState !== 'connected'"
        class="pointer-events-none absolute inset-0 flex flex-col items-center justify-center bg-slate-950/75 p-6 text-center"
      >
        <div
          class="mb-2 text-sm font-medium"
          :class="isError ? 'text-rose-300' : 'text-slate-200'"
        >
          {{
            isError
              ? '虚拟机已停止或启动失败'
              : !canConnectStatus
                ? `实例当前状态：${statusLabel(instance.status)}`
                : connState === 'connecting'
                  ? '正在连接 VNC 画面...'
                  : '等待 VNC 服务就绪...'
          }}
        </div>
        <p class="max-w-md text-xs text-slate-400">
          {{
            isError
              ? instance.lastError || '请检查串口引导日志或宿主机基础盘配置，必要时销毁实例后重试。'
              : !canConnectStatus
                ? '启动系统级实例后，此处将显示实时远程桌面画面。'
                : isStarting
                  ? 'QEMU 启动初期尚未监听 5900 端口属正常现象，连接将自动重试并实时展示串口日志。'
                  : '可点击工具栏“重连桌面”重新建立 VNC 会话。'
          }}
        </p>
      </div>
    </div>

    <!-- Collapsible Serial Boot Log Drawer -->
    <div
      v-if="serialOpen"
      class="flex h-48 shrink-0 flex-col border-t border-slate-800 bg-slate-950"
    >
      <div class="flex shrink-0 items-center justify-between border-b border-slate-800 bg-slate-900/70 px-3 py-1 text-[11px]">
        <div class="flex items-center gap-2">
          <span class="font-medium text-slate-300">串口引导日志 (-serial stdio)</span>
          <span class="font-mono text-[10px] text-slate-500">{{ serialLines.length }} 行</span>
          <span
            v-if="serialTruncated || serialHiddenCount > 0"
            class="rounded bg-amber-500/15 px-1.5 py-0.2 text-[10px] text-amber-300"
          >
            仅展示最近 {{ renderedSerialLines.length }} 行
          </span>
        </div>
        <div class="flex items-center gap-1.5">
          <button
            type="button"
            class="rounded border px-1.5 py-0.5 text-[10px] transition"
            :class="
              serialAutoScroll
                ? 'border-sky-500/40 bg-sky-500/15 text-sky-300'
                : 'border-slate-700 bg-slate-800 text-slate-400 hover:text-slate-200'
            "
            @click="
              serialAutoScroll = !serialAutoScroll;
              if (serialAutoScroll) scrollSerialToBottom()
            "
          >
            自动滚动: {{ serialAutoScroll ? '开' : '关' }}
          </button>
          <button
            type="button"
            class="rounded border border-slate-700 bg-slate-800 px-1.5 py-0.5 text-[10px] text-slate-300 hover:bg-slate-700"
            @click="toggleSerialPanel"
          >
            收起
          </button>
        </div>
      </div>
      <div
        ref="serialContainerRef"
        class="min-h-0 flex-1 overflow-y-auto px-3 py-2 font-mono text-[11px] leading-4"
        @scroll="handleSerialScroll"
      >
        <div v-if="renderedSerialLines.length === 0" class="text-slate-500">
          {{ isStarting ? '已订阅实时串口日志，等待 QEMU 输出引导信息...' : '暂无串口引导日志（仅实时推送引导期间输出）。' }}
        </div>
        <div v-else class="space-y-0.5">
          <div
            v-for="(line, idx) in renderedSerialLines"
            :key="idx"
            class="whitespace-pre-wrap break-all"
            :class="serialLineClass(line)"
          >
            {{ stripAnsi(line) || ' ' }}
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
