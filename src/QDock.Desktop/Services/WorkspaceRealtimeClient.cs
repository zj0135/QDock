using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using QDock.Desktop.Models;

namespace QDock.Desktop.Services;

public sealed class WorkspaceRealtimeClient : IAsyncDisposable
{
    private HubConnection? _connection;

    public event Action<RealtimeConnectionState>? ConnectionStateChanged;
    public event Action<InstanceStatusChangedEvent>? InstanceStatusChanged;
    public event Action<TemplatePullProgressEvent>? TemplatePullProgress;
    public event Action<BuildLogReceivedEvent>? BuildLogReceived;
    public event Action<BuildJobStatusChangedEvent>? BuildJobStatusChanged;
    public event Action<SerialLogReceivedEvent>? SerialLogReceived;
    public event Action<HostMetricsUpdatedEvent>? HostMetricsUpdated;

    public async Task ConnectAsync(string baseUrl, string sessionToken, CancellationToken ct = default)
    {
        await DisconnectAsync().ConfigureAwait(false);

        var connection = new HubConnectionBuilder()
            .WithUrl($"{baseUrl.TrimEnd('/')}/hubs/workspace", options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(sessionToken);
            })
            .WithAutomaticReconnect()
            .Build();

        connection.On<InstanceStatusChangedEvent>("InstanceStatusChanged", ev => InstanceStatusChanged?.Invoke(ev));
        connection.On<TemplatePullProgressEvent>("TemplatePullProgress", ev => TemplatePullProgress?.Invoke(ev));
        connection.On<BuildLogReceivedEvent>("BuildLogReceived", ev => BuildLogReceived?.Invoke(ev));
        connection.On<BuildJobStatusChangedEvent>("BuildJobStatusChanged", ev => BuildJobStatusChanged?.Invoke(ev));
        connection.On<SerialLogReceivedEvent>("SerialLogReceived", ev => SerialLogReceived?.Invoke(ev));
        connection.On<HostMetricsUpdatedEvent>("HostMetricsUpdated", ev => HostMetricsUpdated?.Invoke(ev));

        connection.Reconnecting += _ =>
        {
            ConnectionStateChanged?.Invoke(RealtimeConnectionState.Reconnecting);
            return Task.CompletedTask;
        };
        connection.Reconnected += _ =>
        {
            ConnectionStateChanged?.Invoke(RealtimeConnectionState.Connected);
            return Task.CompletedTask;
        };
        connection.Closed += _ =>
        {
            ConnectionStateChanged?.Invoke(RealtimeConnectionState.Disconnected);
            return Task.CompletedTask;
        };

        _connection = connection;
        try
        {
            await connection.StartAsync(ct).ConfigureAwait(false);
            ConnectionStateChanged?.Invoke(RealtimeConnectionState.Connected);
        }
        catch
        {
            ConnectionStateChanged?.Invoke(RealtimeConnectionState.Disconnected);
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        var current = _connection;
        _connection = null;
        if (current is not null)
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }
        ConnectionStateChanged?.Invoke(RealtimeConnectionState.Disconnected);
    }

    public ValueTask DisposeAsync() => new(DisconnectAsync());
}
