using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using SystemAutorun.Core.Infrastructure;

namespace SystemAutorun.Windows.Startup;

// Same-physical-root backup/transaction exclusion, NOT a global Windows startup lock.
// A file handle can be released after await on another thread and is closed on process exit.
// Keep this separate from RootWriteLease: legacy native scanning may block inside OS/COM calls.
internal static class StartupMutationLease
{
    internal const string FileName = ".autorun.startup.mutation.lock";

    // Order: root mutation lease -> native slot -> configuration root write lease.
    // A created event owns the slot until its last handle closes, even if the process exits.
    // It coordinates participating Vigil writers, not Task Manager or other accounts.
    internal static async Task<IDisposable> AcquireWriterAsync(ProjectPaths paths, string source, string name,
        CancellationToken token)
    {
        var root = await AcquireAsync(paths, token).ConfigureAwait(false);
        try { return new WriterLease(root, await AcquireSlotAsync(source, name, token).ConfigureAwait(false)); }
        catch { root.Dispose(); throw; }
    }

    private sealed class WriterLease(IDisposable root, IDisposable slot) : IDisposable
    {
        public void Dispose() { try { slot.Dispose(); } finally { root.Dispose(); } }
    }

    internal static async Task<IDisposable> AcquireSlotAsync(string source, string name,
        CancellationToken token, TimeSpan? timeout = null)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new UnauthorizedAccessException("No Windows user SID.");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(source + "\0" + name.ToUpperInvariant())));
        var objectName = $"Vigil.StartupSlot.{sid}.{digest}";
        var options = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false };
        var elapsed = Stopwatch.StartNew();
        var limit = timeout ?? TimeSpan.FromSeconds(15);
        while (elapsed.Elapsed < limit)
        {
            token.ThrowIfCancellationRequested();
            var handle = new EventWaitHandle(false, EventResetMode.ManualReset, objectName, options, out var created);
            if (created) { return handle; }
            handle.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(25), token).ConfigureAwait(false);
        }
        throw new TimeoutException("Another Vigil operation is using this Windows startup entry.");
    }

    internal static async Task<IDisposable> AcquireAsync(ProjectPaths paths,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        var root = PhysicalDirectory.Resolve(paths.RootDirectory);
        var limit = timeout ?? TimeSpan.FromSeconds(15);
        if (limit <= TimeSpan.Zero) { throw new ArgumentOutOfRangeException(nameof(timeout)); }
        var elapsed = Stopwatch.StartNew();
        IOException? contention = null;
        while (elapsed.Elapsed < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // No DELETE_ON_CLOSE: avoid delete-pending ACCESS_DENIED between contenders.
                return new FileStream(Path.Combine(root, FileName), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous);
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
            {
                contention = exception;
                var remaining = limit - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero) { break; }
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(25)
                    ? remaining : TimeSpan.FromMilliseconds(25), cancellationToken).ConfigureAwait(false);
            }
        }
        throw new TimeoutException("Another startup-item operation is still running for this configuration root.", contention);
    }
}
