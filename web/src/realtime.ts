import * as signalR from '@microsoft/signalr'
import { getSessionToken } from './api'

export function createWorkspaceConnection(): signalR.HubConnection {
  return new signalR.HubConnectionBuilder()
    .withUrl('/hubs/workspace', {
      accessTokenFactory: () => getSessionToken() ?? ''
    })
    .withAutomaticReconnect()
    .build()
}
