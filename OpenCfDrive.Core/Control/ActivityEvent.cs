namespace OpenCfDrive.Core.Control;

public enum ActivityKind
{
    Upload, Download, RemoteAdd, LocalAdd, LocalDelete, RemoteDelete, Move, Rename, Release, Pin, Unpin,
    Adopt, Conflict, Pause, Retry, Block, Review, Recovery, Detach
}

// Acknowledged records a reply without independent proof of the resulting object.
public enum ActivityState { Queued, Running, Succeeded, Failed, Cancelled, Unknown, Waiting, Blocked, Acknowledged }
public enum ActivitySource { User, Engine, Remote, Recovery }

public sealed record ActivityEvent(long EventId, string OperationId, string Backend, string Scope,
    ActivityKind Kind, ActivityState State, string Path, string? Target, DateTimeOffset Time, long? Size,
    long? Transferred, long? Released, ActivitySource Source, string? Reason, string? Related);
