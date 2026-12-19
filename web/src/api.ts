import type {
  CreateInstanceRequest,
  HealthResponse,
  ImageTemplate,
  InstanceItem,
  TemplatePullAcceptedResponse,
  TemplateStatusResponse
} from './types'

const TOKEN_STORAGE_KEY = 'qdock.sessionToken'

function readTokenFromUrl(): string | null {
  const url = new URL(window.location.href)
  const token = url.searchParams.get('token')?.trim()
  if (!token) return null
  sessionStorage.setItem(TOKEN_STORAGE_KEY, token)
  url.searchParams.delete('token')
  window.history.replaceState(null, '', `${url.pathname}${url.search}${url.hash}`)
  return token
}

let cachedToken: string | null | undefined

export function getSessionToken(): string | null {
  if (cachedToken !== undefined) return cachedToken

  const urlToken = readTokenFromUrl()
  if (urlToken) {
    cachedToken = urlToken
    return cachedToken
  }

  const stored = sessionStorage.getItem(TOKEN_STORAGE_KEY)?.trim()
  if (stored) {
    cachedToken = stored
    return cachedToken
  }

  const envToken = typeof import.meta.env.VITE_QDOCK_TOKEN === 'string'
    ? import.meta.env.VITE_QDOCK_TOKEN.trim()
    : ''
  cachedToken = envToken.length > 0 ? envToken : null
  return cachedToken
}

async function request<T>(url: string, init?: RequestInit): Promise<T> {
  const headers = new Headers(init?.headers)
  if (!headers.has('Content-Type')) {
    headers.set('Content-Type', 'application/json')
  }
  const token = getSessionToken()
  if (token) {
    headers.set('X-QDock-Token', token)
  }

  const res = await fetch(url, { ...init, headers })

  if (!res.ok) {
    let message = `HTTP ${res.status}`
    try {
      const data = await res.json()
      message = data.detail || data.error || data.title || message
    } catch {
      // ignore non-json error body
    }
    throw new Error(message)
  }

  if (res.status === 204) {
    return undefined as T
  }

  return res.json() as Promise<T>
}

export const api = {
  getHealth: () => request<HealthResponse>('/api/health'),
  getTemplates: (arch?: string) => {
    const query = arch ? `?arch=${encodeURIComponent(arch)}` : ''
    return request<ImageTemplate[]>(`/api/templates${query}`)
  },
  getTemplateStatus: (id: string) =>
    request<TemplateStatusResponse>(`/api/templates/${encodeURIComponent(id)}/status`),
  pullTemplateImage: (id: string) =>
    request<TemplatePullAcceptedResponse>(
      `/api/templates/${encodeURIComponent(id)}/pull`,
      { method: 'POST' }
    ),
  getInstances: () => request<InstanceItem[]>('/api/instances'),
  createInstance: (payload: CreateInstanceRequest) =>
    request<InstanceItem>('/api/instances', {
      method: 'POST',
      body: JSON.stringify(payload)
    }),
  startInstance: (id: string) =>
    request<InstanceItem>(`/api/instances/${encodeURIComponent(id)}/start`, {
      method: 'POST'
    }),
  stopInstance: (id: string, force = false) =>
    request<InstanceItem>(`/api/instances/${encodeURIComponent(id)}/stop?force=${force}`, {
      method: 'POST'
    }),
  destroyInstance: (id: string) =>
    request<void>(`/api/instances/${encodeURIComponent(id)}`, {
      method: 'DELETE'
    })
}

export function buildTtyWsUrl(instanceId: string): string {
  const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:'
  const url = new URL(`${protocol}//${window.location.host}/ws/tty/${encodeURIComponent(instanceId)}`)
  const token = getSessionToken()
  if (token) {
    url.searchParams.set('token', token)
  }
  return url.toString()
}
