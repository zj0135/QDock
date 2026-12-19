namespace QDock.Core.Domain;

public enum RuntimeMode
{
    UserModeBuild = 0,
    SystemModeDesktop = 1
}

public enum InstanceStatus
{
    Pending = 0,
    Provisioning = 1,
    Starting = 2,
    Running = 3,
    Stopping = 4,
    Stopped = 5,
    Destroyed = 6,
    Error = 7
}

public enum BuildJobStatus
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Cancelled = 4
}
