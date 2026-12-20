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

export interface SerialLogReceivedEvent {
  instanceId: string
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

export type BuildJobStatus =
  | 0 // Pending
  | 1 // Running
  | 2 // Succeeded
  | 3 // Failed
  | 4 // Cancelled

export type RealtimeConnectionState = 'connected' | 'reconnecting' | 'disconnected'

export type ToastKind = 'success' | 'warning' | 'error' | 'info'

export interface ToastItem {
  id: number
  kind: ToastKind
  title: string
  detail?: string
}

export interface ArtifactItem {
  id: string
  buildJobId: string
  arch: string
  fileName: string
  relativePath: string
  sizeBytes: number
  sha256: string
  createdAt: string
  downloadUrl: string
}

export interface BuildJobItem {
  id: string
  instanceId?: string | null
  templateId: string
  arch: string
  sourcePath: string
  command: string
  status: BuildJobStatus
  exitCode?: number | null
  logFilePath?: string | null
  startedAt: string
  finishedAt?: string | null
  artifactCount: number
  template?: ImageTemplate | null
  artifacts?: ArtifactItem[] | null
}

export interface CreateBuildJobRequest {
  templateId: string
  command: string
  sourcePath?: string
  cpuCores?: number
  memoryMb?: number
}

export interface BuildLogsResponse {
  jobId: string
  status: BuildJobStatus
  lines: string[]
  truncated: boolean
}

export interface BuildJobStatusChangedEvent {
  jobId: string
  status: BuildJobStatus
  exitCode?: number | null
  artifactCount: number
  message?: string | null
}

export interface CreateInstanceRequest {
  templateId: string
  name?: string
  cpuCores?: number
  memoryMb?: number
  sourceHostPath?: string
  artifactJobId?: string
}

export interface InstanceSnapshotItem {
  id: string
  instanceId: string
  snapshotName: string
  description?: string | null
  createdAt: string
}

export interface CreateSnapshotRequest {
  snapshotName: string
  description?: string
}

export interface RollbackSnapshotResponse {
  instance: InstanceItem
  snapshot: InstanceSnapshotItem
  vmStatus?: string | null
  paused: boolean
  message: string
}

export interface ResetInstanceResponse {
  instance: InstanceItem
  clearedSnapshots: number
  canRestart: boolean
  message: string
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

export function buildStatusLabel(status: BuildJobStatus): string {
  switch (status) {
    case 0: return 'Pending'
    case 1: return 'Running'
    case 2: return 'Succeeded'
    case 3: return 'Failed'
    case 4: return 'Cancelled'
    default: return 'Unknown'
  }
}

export function isBuildJobActive(status: BuildJobStatus): boolean {
  return status === 0 || status === 1
}
