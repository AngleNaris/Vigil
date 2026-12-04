using SystemAutorun.Core.Ipc;
using SystemAutorun.Core.Models;

namespace SystemAutorun.Agent;

internal sealed partial class AgentStartupService
{
    internal async Task<StartupMutationResult> DisableAsync(
        string? entryId,
        StartupDisableRequest? request,
        CancellationToken cancellationToken)
    {
        string source;
        string name;
        string? origin;
        if (request is not null)
        {
            if (!StartupListQuery.KnownSource(request.Source) || string.IsNullOrWhiteSpace(request.Name))
            { throw new ArgumentException("Startup disable requires a valid source and name."); }
            source = request.Source;
            name = request.Name;
            origin = request.Origin;
        }
        else if (!string.IsNullOrWhiteSpace(entryId))
        {
            var snapshot = await ReadAsync(new StartupListQuery(State: "active", Limit: 200), cancellationToken).ConfigureAwait(false);
            if (!snapshot.Available)
            {
                throw new AgentCommandException(
                    snapshot.Reason == "permission_denied" ? "permission_denied" : "startup_unavailable",
                    $"Startup inventory unavailable ({snapshot.Reason ?? "startup_unavailable"}).");
            }
            var entry = snapshot.Entries.FirstOrDefault(item => string.Equals(item.Id, entryId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"Active startup entry not found: {entryId}");
            if (!string.IsNullOrEmpty(entry.Error))
            { throw new InvalidOperationException($"Startup entry cannot be disabled because it is unreadable: {entry.Error}"); }
            source = entry.Source;
            name = entry.Name;
            origin = entry.Origin;
        }
        else
        {
            throw new ArgumentException("Startup disable requires either an entry ID or a {source, name} payload.");
        }

        return await _mutator.DisableAsync(source, name, origin, cancellationToken).ConfigureAwait(false);
    }

    internal Task<StartupMutationResult> RestoreAsync(string backupId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);
        var normalized = StripBackupPrefix(backupId);
        return _mutator.RestoreAsync(normalized, cancellationToken);
    }

    internal Task<StartupRebuildResult> RebuildAsync(
        string backupId,
        StartupRebuildInput input,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupId);
        ArgumentNullException.ThrowIfNull(input);
        var normalized = StripBackupPrefix(backupId);
        return _mutator.RebuildAsync(normalized, input.Target, input.Arguments, input.WorkingDirectory, cancellationToken);
    }

    private static string StripBackupPrefix(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("backup:", StringComparison.OrdinalIgnoreCase) ? trimmed["backup:".Length..] : trimmed;
    }
}
