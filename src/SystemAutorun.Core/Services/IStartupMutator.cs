using SystemAutorun.Core.Models;

namespace SystemAutorun.Core.Services;

public interface IStartupMutator
{
    Task<StartupMutationResult> DisableAsync(
        string source,
        string name,
        string? origin,
        CancellationToken cancellationToken = default);

    Task<StartupMutationResult> RestoreAsync(
        string backupId,
        CancellationToken cancellationToken = default);

    Task<StartupRebuildResult> RebuildAsync(
        string backupId,
        string target,
        string? arguments,
        string? workingDirectory,
        CancellationToken cancellationToken = default);
}
