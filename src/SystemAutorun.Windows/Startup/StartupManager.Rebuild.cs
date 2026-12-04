using SystemAutorun.Core.Models;
using SystemAutorun.Core.Services;

namespace SystemAutorun.Windows.Startup;

public sealed partial class StartupManager : IStartupMutator
{
    public async Task<StartupRebuildResult> RebuildAsync(
        string backupId,
        string target,
        string? arguments,
        string? workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);
        var normalizedId = StripBackupPrefix(backupId);
        var preview = StartupRebuildInputPolicy.Preview(new StartupRebuildInput(target, arguments, workingDirectory));
        var normalizedInput = preview.Input;

        using var lease = await StartupMutationLease.AcquireAsync(_paths, cancellationToken).ConfigureAwait(false);
        EnsureNoUnresolvedTransaction();
        var backups = (await ReadBackupsAsync(cancellationToken).ConfigureAwait(false)).ToList();
        var matches = backups.Where(item => item is not null && string.Equals(item.Id, normalizedId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1) { throw new InvalidOperationException("The selected startup backup ID is ambiguous."); }
        var record = matches.FirstOrDefault() ?? throw new KeyNotFoundException($"Startup backup not found: {normalizedId}");
        if (record.EffectiveDisposition != "disabled")
        { throw new InvalidOperationException($"Startup backup is already {record.EffectiveDisposition}: {normalizedId}"); }
        if (!IsShortcutSource(record.Source))
        { throw new InvalidOperationException($"Only shortcut startup backups can be rebuilt; '{record.Source}' is a registry source."); }

        using var slot = await StartupMutationLease.AcquireSlotAsync(record.Source, record.Name, cancellationToken).ConfigureAwait(false);
        EnsureCanModify(record.Source);

        var originDirectory = _native.GetShortcutDirectory(record.Source);
        var originPath = Path.GetFullPath(record.Origin);
        var expectedOrigin = Path.GetFullPath(Path.Combine(originDirectory, record.Name + ".lnk"));
        if (!string.Equals(originPath, expectedOrigin, StringComparison.OrdinalIgnoreCase))
        { throw new InvalidOperationException("Startup shortcut origin does not match its expected startup folder location."); }

        Directory.CreateDirectory(originDirectory);
        if (File.Exists(originPath))
        { throw new IOException($"Startup shortcut already exists at origin: {originPath}"); }

        var rebuiltRecord = record with
        {
            Disposition = "rebuilt",
            RestoredAt = null,
            RebuiltAt = DateTimeOffset.Now,
            Rebuild = new StartupRebuildAudit(normalizedInput.Target, normalizedInput.Arguments, normalizedInput.WorkingDirectory),
        };
        var candidate = backups.Select(item => item.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase) ? rebuiltRecord : item).ToArray();
        var ledgerBytes = StartupBackupLedger.Write(candidate);

        CreateRebuiltShortcut(originPath, normalizedInput);
        var ledgerProgress = new PublicationProgress();
        try
        {
            await WriteBytesAtomicallyAsync(_paths.StartupBackupPath, ledgerBytes,
                StartupMutationOperation.LedgerPublication, ledgerProgress, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (!ledgerProgress.Started)
            {
                try { if (File.Exists(originPath)) { File.Delete(originPath); } }
                catch { /* Preserve original write error. */ }
            }
            throw;
        }

        return new StartupRebuildResult(true, record.Id, record.Source, record.Name, originPath, normalizedInput.Target);
    }

    public static string StripBackupPrefix(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("backup:", StringComparison.OrdinalIgnoreCase) ? trimmed["backup:".Length..] : trimmed;
    }

    private static void CreateRebuiltShortcut(string linkPath, StartupRebuildInput input)
    {
        dynamic shell = CreateWshShell();
        dynamic? shortcut = null;
        try
        {
            shortcut = shell.CreateShortcut(linkPath);
            shortcut.TargetPath = input.Target;
            shortcut.Arguments = input.Arguments ?? string.Empty;
            shortcut.WorkingDirectory = input.WorkingDirectory ?? Path.GetDirectoryName(input.Target) ?? string.Empty;
            shortcut.Save();
        }
        finally
        {
            KeepComObjectAlive(shortcut);
            KeepComObjectAlive(shell);
        }
    }
}
