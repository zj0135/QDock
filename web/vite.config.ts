import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { defineConfig, type ProxyOptions } from 'vite'
import vue from '@vitejs/plugin-vue'
import tailwindcss from '@tailwindcss/vite'

const apiTarget = process.env.VITE_API_TARGET || 'http://127.0.0.1:5000'

function resolveDataRoot(): string {
  const configured = process.env.QDock__DataRoot || process.env.QDOCK_DATA_ROOT
  if (configured) return configured
  if (process.platform === 'win32') {
    const localAppData = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local')
    return path.join(localAppData, 'QDock')
  }
  const xdgDataHome = process.env.XDG_DATA_HOME || path.join(os.homedir(), '.local', 'share')
  return path.join(xdgDataHome, 'QDock')
}

function readSessionToken(): string | null {
  const envToken = process.env.VITE_QDOCK_TOKEN
  if (envToken) return envToken
  try {
    const token = fs.readFileSync(path.join(resolveDataRoot(), 'runtime', 'session-token'), 'utf8').trim()
    return token || null
  } catch {
    return null
  }
}

// The backend always requires a session token (configured or generated at startup and written to
// DATA_ROOT/runtime/session-token). The dev proxy injects it on every proxied request, including
// WebSocket upgrades, so the browser dev flow works without exposing the token to the page.
function withSessionToken(options: ProxyOptions): ProxyOptions {
  return {
    ...options,
    configure: (proxy) => {
      proxy.on('proxyReq', (proxyReq) => {
        const token = readSessionToken()
        if (token) proxyReq.setHeader('X-QDock-Token', token)
      })
      proxy.on('proxyReqWs', (proxyReq) => {
        const token = readSessionToken()
        if (token) proxyReq.setHeader('X-QDock-Token', token)
      })
    }
  }
}

export default defineConfig({
  plugins: [vue(), tailwindcss()],
  build: {
    // @novnc/novnc 1.7 uses top-level await (supported natively since ES2022).
    target: 'es2022'
  },
  optimizeDeps: {
    esbuildOptions: {
      target: 'es2022'
    }
  },
  server: {
    host: '127.0.0.1',
    port: 5173,
    proxy: {
      '/api': withSessionToken({
        target: apiTarget,
        changeOrigin: true
      }),
      '/ws': withSessionToken({
        target: apiTarget,
        ws: true,
        changeOrigin: true
      }),
      '/hubs': withSessionToken({
        target: apiTarget,
        ws: true,
        changeOrigin: true
      })
    }
  }
})
