namespace Snowcloak.Interop.Ipc;

public sealed class CommonSyncUnsupportedException(string message) : InvalidOperationException(message);
