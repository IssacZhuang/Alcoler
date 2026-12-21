using System.Security.Cryptography;
using System.Text;
using Alcoler.Contracts.Identifiers;

namespace Alcoler.Adapters.Storage;

public sealed partial class SqliteSessionStore
{
    public IDisposable? AcquireSessionLease(SessionId sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_databasePath == ":memory:")
            return null;
        var directory = _databasePath + ".leases";
        Directory.CreateDirectory(directory);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId.Value)));
        var path = Path.Combine(directory, key + ".lock");
        try
        {
            // Leave the inode in place. Unlinking it could give concurrent owners different locks.
            return File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11 or 35)
        {
            throw new InvalidOperationException(
                $"Session {sessionId.Value} is in use by another runtime. Close or unload it before retrying.", ex);
        }
    }

    private sealed class MaintenanceLeases(SqliteSessionStore store) : IDisposable
    {
        private readonly List<IDisposable> _leases = [];

        public void Acquire(SessionId id)
        {
            if (store.AcquireSessionLease(id) is { } lease)
                _leases.Add(lease);
        }

        public bool TryAcquire(SessionId id)
        {
            try
            {
                Acquire(id);
                return true;
            }
            catch (InvalidOperationException ex) when (ex.InnerException is IOException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            foreach (var lease in _leases)
                lease.Dispose();
        }
    }
}
