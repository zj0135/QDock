<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { Terminal } from '@xterm/xterm'
import { FitAddon } from '@xterm/addon-fit'
import { WebLinksAddon } from '@xterm/addon-web-links'
import { buildTtyWsUrl } from '../api'

const props = defineProps<{
  instanceId: string
}>()

const containerRef = ref<HTMLDivElement | null>(null)
const connState = ref<'connecting' | 'connected' | 'disconnected'>('disconnected')

let term: Terminal | null = null
let fitAddon: FitAddon | null = null
let ws: WebSocket | null = null
let resizeObserver: ResizeObserver | null = null
let resizeTimer: number | null = null
let lastSentCols = 0
let lastSentRows = 0
const encoder = new TextEncoder()

function sendResize(force = false) {
  if (!term || !fitAddon || !containerRef.value) return
  if (containerRef.value.clientWidth === 0 || containerRef.value.clientHeight === 0) return
  fitAddon.fit()
  if (!ws || ws.readyState !== WebSocket.OPEN) return
  if (!force && term.cols === lastSentCols && term.rows === lastSentRows) return
  lastSentCols = term.cols
  lastSentRows = term.rows
  ws.send(JSON.stringify({ type: 'resize', cols: term.cols, rows: term.rows }))
}

function scheduleResize() {
  if (resizeTimer !== null) return
  resizeTimer = window.setTimeout(() => {
    resizeTimer = null
    sendResize()
  }, 100)
}

function disconnect() {
  if (ws) {
    ws.onopen = null
    ws.onmessage = null
    ws.onclose = null
    ws.onerror = null
    if (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING) {
      ws.close()
    }
    ws = null
  }
  connState.value = 'disconnected'
}

function connect(instanceId: string) {
  disconnect()
  if (!term) return

  term.reset()
  lastSentCols = 0
  lastSentRows = 0
  connState.value = 'connecting'
  const socket = new WebSocket(buildTtyWsUrl(instanceId))
  socket.binaryType = 'arraybuffer'
  ws = socket

  socket.onopen = () => {
    connState.value = 'connected'
    sendResize(true)
    term?.focus()
  }

  socket.onmessage = (event) => {
    if (!term) return
    if (event.data instanceof ArrayBuffer) {
      term.write(new Uint8Array(event.data))
    } else if (typeof event.data === 'string') {
      try {
        const msg = JSON.parse(event.data)
        if (msg.type === 'pong') return
      } catch {
        term.write(event.data)
      }
    }
  }

  socket.onclose = () => {
    connState.value = 'disconnected'
    term?.writeln('\r\n\x1b[33m[QDock] Terminal session disconnected.\x1b[0m')
  }

  socket.onerror = () => {
    connState.value = 'disconnected'
  }
}

onMounted(() => {
  if (!containerRef.value) return

  term = new Terminal({
    cursorBlink: true,
    fontSize: 13,
    fontFamily: "'Cascadia Code', 'JetBrains Mono', Consolas, monospace",
    theme: {
      background: '#020617',
      foreground: '#e2e8f0',
      cursor: '#38bdf8',
      selectionBackground: '#0ea5e955'
    }
  })

  fitAddon = new FitAddon()
  term.loadAddon(fitAddon)
  term.loadAddon(new WebLinksAddon())
  term.open(containerRef.value)
  fitAddon.fit()

  term.onData((data) => {
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(encoder.encode(data))
    }
  })

  resizeObserver = new ResizeObserver(() => {
    scheduleResize()
  })
  resizeObserver.observe(containerRef.value)

  connect(props.instanceId)
})

watch(
  () => props.instanceId,
  (newId) => {
    if (newId) {
      connect(newId)
    }
  }
)

onBeforeUnmount(() => {
  if (resizeTimer !== null) {
    window.clearTimeout(resizeTimer)
    resizeTimer = null
  }
  disconnect()
  resizeObserver?.disconnect()
  term?.dispose()
  term = null
  fitAddon = null
})
</script>

<template>
  <div class="flex min-h-0 flex-1 flex-col bg-slate-950">
    <div class="flex items-center justify-between border-b border-slate-800 bg-slate-900/60 px-3 py-1.5 text-xs">
      <div class="flex items-center gap-2">
        <span
          class="inline-block h-2 w-2 rounded-full"
          :class="{
            'bg-emerald-400': connState === 'connected',
            'bg-amber-400 animate-pulse': connState === 'connecting',
            'bg-rose-500': connState === 'disconnected'
          }"
        />
        <span class="font-mono text-slate-300">/ws/tty/{{ instanceId }}</span>
      </div>
      <button
        type="button"
        class="rounded border border-slate-700 bg-slate-800 px-2 py-0.5 text-slate-200 hover:bg-slate-700"
        @click="connect(instanceId)"
      >
        重连终端
      </button>
    </div>
    <div ref="containerRef" class="min-h-0 flex-1 overflow-hidden p-2" />
  </div>
</template>
