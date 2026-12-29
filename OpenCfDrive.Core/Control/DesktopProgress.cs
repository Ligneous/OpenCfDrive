namespace OpenCfDrive.Core.Control;

// Live projection for the synthetic worker. Only committed receipts enter history.
public sealed record DesktopProgress(string Status, string Path = "", bool Upload = false,
    long Done = 0, long Size = 0, long Speed = 0, int Remaining = 0, long RemainingBytes = 0,
    bool Active = false, bool Paused = false, bool Blocked = false, int TotalFiles = 0, long TotalBytes = 0,
    string OperationId = "", int? RecoverySlots = null, long? RecoveryBytes = null);
