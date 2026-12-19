import type { CreateInstanceRequest, HealthResponse, ImageTemplate, InstanceItem } from './types'

async function request<T>(url: string, init?: RequestInit): Promise<T> {
  const res = await fetch(url, {
    headers: {
      'Content-Type': 'application/json',
      ...(init?.headers ?? {})
    },
    ...init
  })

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
  getInstances: () => request<InstanceItem[]>('/api/instances'),
  createInstance: (payload: CreateInstanceRequest) =>
    request<InstanceItem>('/api/instances', {
      method: 'POST',
      body: JSON.stringify(payload)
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
  return `${protocol}//${window.location.host}/ws/tty/${encodeURIComponent(instanceId)}`
}
