import type {
  ArtifactItem,
  BuildJobItem,
  BuildJobStatus,
  BuildLogsResponse,
  CreateBuildJobRequest,
  CreateInstanceRequest,
  HealthResponse,
  ImageTemplate,
  InstanceItem,
  InstanceSnapshotItem,
  CreateSnapshotRequest,
  RollbackSnapshotResponse,
  ResetInstanceResponse,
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

export class ApiError extends Error {
  readonly status: number

  constructor(status: number, message: string) {
    super(message)
    this.name = 'ApiError'
    this.status = status
  }
}

export function setSessionToken(token: string): void {
  const trimmed = token.trim()
  if (!trimmed) {
    clearSessionToken()
    return
  }
  sessionStorage.setItem(TOKEN_STORAGE_KEY, trimmed)
  cachedToken = trimmed
}

export function clearSessionToken(): void {
  sessionStorage.removeItem(TOKEN_STORAGE_KEY)
  cachedToken = null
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
    throw new ApiError(res.status, message)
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
    }),
  getSnapshots: (id: string) =>
    request<InstanceSnapshotItem[]>(`/api/instances/${encodeURIComponent(id)}/snapshots`),
  createSnapshot: (id: string, payload: CreateSnapshotRequest) =>
    request<InstanceSnapshotItem>(`/api/instances/${encodeURIComponent(id)}/snapshots`, {
      method: 'POST',
      body: JSON.stringify(payload)
    }),
  rollbackSnapshot: (id: string, name: string) =>
    request<RollbackSnapshotResponse>(
      `/api/instances/${encodeURIComponent(id)}/snapshots/${encodeURIComponent(name)}/rollback`,
      { method: 'POST' }
    ),
  resetInstance: (id: string) =>
    request<ResetInstanceResponse>(`/api/instances/${encodeURIComponent(id)}/reset`, {
      method: 'POST'
    }),
  getBuilds: (status?: BuildJobStatus) => {
    const query = status !== undefined ? `?status=${encodeURIComponent(String(status))}` : ''
    return request<BuildJobItem[]>(`/api/builds${query}`)
  },
  getBuild: (id: string) =>
    request<BuildJobItem>(`/api/builds/${encodeURIComponent(id)}`),
  createBuild: (payload: CreateBuildJobRequest) =>
    request<BuildJobItem>('/api/builds', {
      method: 'POST',
      body: JSON.stringify(payload)
    }),
  getBuildLogs: (id: string, tail = 2000) =>
    request<BuildLogsResponse>(
      `/api/builds/${encodeURIComponent(id)}/logs?tail=${encodeURIComponent(String(tail))}`
    ),
  cancelBuild: (id: string) =>
    request<{ id: string; message: string }>(`/api/builds/${encodeURIComponent(id)}/cancel`, {
      method: 'POST'
    }),
  getArtifacts: (params?: { arch?: string; buildJobId?: string }) => {
    const search = new URLSearchParams()
    if (params?.arch?.trim()) {
      search.set('arch', params.arch.trim())
    }
    if (params?.buildJobId?.trim()) {
      search.set('buildJobId', params.buildJobId.trim())
    }
    const query = search.toString()
    return request<ArtifactItem[]>(`/api/artifacts${query ? `?${query}` : ''}`)
  }
}

export function buildArtifactDownloadUrl(id: string): string {
  const path = `/api/artifacts/${encodeURIComponent(id)}/download`
  const token = getSessionToken()
  if (!token) return path
  return `${path}?token=${encodeURIComponent(token)}`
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

export function buildVncWsUrl(instanceId: string): string {
  const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:'
  const url = new URL(`${protocol}//${window.location.host}/ws/vnc/${encodeURIComponent(instanceId)}`)
  const token = getSessionToken()
  if (token) {
    url.searchParams.set('token', token)
  }
  return url.toString()
}
