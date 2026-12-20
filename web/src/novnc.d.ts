declare module '@novnc/novnc' {
  export interface RFBOptions {
    shared?: boolean
    credentials?: {
      username?: string
      password?: string
      target?: string
    }
    repeaterID?: string
    wsProtocols?: string[]
  }

  export interface RFBDisconnectDetail {
    clean: boolean
  }

  export interface RFBSecurityFailureDetail {
    status: number
    reason?: string
  }

  export interface RFBCredentialsRequiredDetail {
    types: string[]
  }

  export interface RFBDesktopNameDetail {
    name: string
  }

  export interface RFBEventMap {
    connect: CustomEvent<void>
    disconnect: CustomEvent<RFBDisconnectDetail>
    credentialsrequired: CustomEvent<RFBCredentialsRequiredDetail>
    securityfailure: CustomEvent<RFBSecurityFailureDetail>
    desktopname: CustomEvent<RFBDesktopNameDetail>
    clipboard: CustomEvent<{ text: string }>
  }

  export default class RFB extends EventTarget {
    constructor(target: HTMLElement, urlOrChannel: string | WebSocket | RTCDataChannel, options?: RFBOptions)

    background: string
    clipViewport: boolean
    readonly clippingViewport: boolean
    compressionLevel: number
    dragViewport: boolean
    focusOnClick: boolean
    qualityLevel: number
    resizeSession: boolean
    scaleViewport: boolean
    showDotCursor: boolean
    viewOnly: boolean

    disconnect(): void
    focus(options?: FocusOptions): void
    blur(): void
    clipboardPasteFrom(text: string): void
    sendCredentials(credentials: { username?: string; password?: string; target?: string }): void
    sendCtrlAltDel(): void
    sendKey(keysym: number, code: string | null, down?: boolean): void

    addEventListener<K extends keyof RFBEventMap>(
      type: K,
      listener: (ev: RFBEventMap[K]) => void,
      options?: boolean | AddEventListenerOptions
    ): void
    addEventListener(
      type: string,
      listener: EventListenerOrEventListenerObject | null,
      options?: boolean | AddEventListenerOptions
    ): void
    removeEventListener<K extends keyof RFBEventMap>(
      type: K,
      listener: (ev: RFBEventMap[K]) => void,
      options?: boolean | EventListenerOptions
    ): void
    removeEventListener(
      type: string,
      listener: EventListenerOrEventListenerObject | null,
      options?: boolean | EventListenerOptions
    ): void
  }
}
