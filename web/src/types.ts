export type RuntimeMode = 0 | 1 // 0: UserModeBuild, 1: SystemModeDesktop

export type InstanceStatus =
  | 0 // Pending
  | 1 // Provisioning
  | 2 // Starting
  | 3 // Running
  | 4 // Stopping
  | 5 // Stopped
  | 6 // Destroyed
  | 7 // Error

export interface ImageTemplate {
  id: string
  name: string
  arch: string
  osName: string
  osVersion: string
  libcType?: string | null
  libcVersion?: string | null
  mode: RuntimeMode
  imageRef: string
  shellPath: string
  supportsGui: boolean
  defaultCpu: number
  defaultMemoryMb: number
  defaultEntryCmd?: string | null
  isEnabled: boolean
}

export type TemplatePullStatus = 'idle' | 'pulling' | 'succeeded' | 'failed'

export interface TemplateStatusResponse {
  templateId: string
  mode: RuntimeMode
  imageRef: string
  ready: boolean
  detail?: string | null
  error?: string
  pullStatus?: TemplatePullStatus
  pullProgress?: number
  pullMessage?: string | null
  pullError?: string | null
}

export interface TemplatePullAcceptedResponse {
  templateId: string
  imageRef: string
  status: TemplatePullStatus
  progress: number
  message?: string | null
  error?: string | null
}

export interface InstanceStatusChangedEvent {
  instanceId: string
  status: InstanceStatus
  message?: string | null
}

export interface TemplatePullProgressEvent {
  templateId: string
  status: TemplatePullStatus
  progress: number
  message?: string | null
}

export interface BuildLogReceivedEvent {
  jobId: string
  line: string
}

export interface HostMetricsUpdatedEvent {
  cpuUsage: number
  memUsedMb: number
  memTotalMb: number
}

export interface InstanceItem {
  id: string
  name: string
  templateId: string
  mode: RuntimeMode
  arch: string
  status: InstanceStatus
  containerId?: string | null
  sshHostPort?: number | null
  vncHostPort?: number | null
  qmpHostPort?: number | null
  cpuCores: number
  memoryMb: number
  lastActiveAt: string
  lastError?: string | null
  createdAt: string
  artifactHostPath?: string
  template?: ImageTemplate | null
}

export interface HealthResponse {
  status: string
  dataRoot: string
  docker: {
    connected: boolean
    endpoint: string
    version?: string
    apiVersion?: string
    os?: string
    arch?: string
    error?: string
  }
}

export interface CreateInstanceRequest {
  templateId: string
  name?: string
  cpuCores?: number
  memoryMb?: number
  sourceHostPath?: string
}

export function statusLabel(status: InstanceStatus): string {
  switch (status) {
    case 0: return 'Pending'
    case 1: return 'Provisioning'
    case 2: return 'Starting'
    case 3: return 'Running'
    case 4: return 'Stopping'
    case 5: return 'Stopped'
    case 6: return 'Destroyed'
    case 7: return 'Error'
    default: return 'Unknown'
  }
}
