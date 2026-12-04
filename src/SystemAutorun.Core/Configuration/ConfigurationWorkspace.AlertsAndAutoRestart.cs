using SystemAutorun.Core.Models;

namespace SystemAutorun.Core.Configuration;

public sealed partial class ConfigurationWorkspace
{
    public Task<WorkspaceMutation<ApplicationSettings>> SaveAlertSettingsAsync(
        ResourceAlertSettings alertSettings, string expectedRevision, CancellationToken cancellationToken = default) =>
        MutateAsync(expectedRevision, async token =>
        {
            ArgumentNullException.ThrowIfNull(alertSettings);
            var normalized = alertSettings.CloneNormalized();
            ResourceAlertSettingsValidator.Validate(normalized);
            var current = await _settings.LoadAsync(token).ConfigureAwait(false);
            return await SaveSettingsCoreAsync(current with { AlertSettings = normalized }, token).ConfigureAwait(false);
        }, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> SetHostAlertOverrideAsync(
        string hostId, HostAlertOverride rule, string expectedRevision, CancellationToken cancellationToken = default) =>
        MutateAsync(expectedRevision, async token =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
            ArgumentNullException.ThrowIfNull(rule);
            var key = hostId.Trim();
            var current = await _settings.LoadAsync(token).ConfigureAwait(false);
            if (!string.Equals(key, "local", StringComparison.OrdinalIgnoreCase)
                && !current.RemoteHosts.Any(host => string.Equals(host.Id, key, StringComparison.OrdinalIgnoreCase)))
            {
                throw new KeyNotFoundException($"Host '{key}' does not exist; use 'local' or a configured remote host ID.");
            }

            var alerts = (current.AlertSettings ?? new ResourceAlertSettings()).CloneNormalized();
            var overrides = new Dictionary<string, HostAlertOverride>(alerts.HostOverrides, StringComparer.OrdinalIgnoreCase);
            if (rule.IsDefault) { overrides.Remove(key); }
            else { overrides[key] = rule; }
            var next = (alerts with { HostOverrides = overrides }).CloneNormalized();
            ResourceAlertSettingsValidator.Validate(next);
            return await SaveSettingsCoreAsync(current with { AlertSettings = next }, token).ConfigureAwait(false);
        }, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> ClearHostAlertOverrideAsync(
        string hostId, string expectedRevision, CancellationToken cancellationToken = default) =>
        MutateAsync(expectedRevision, async token =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
            var key = hostId.Trim();
            var current = await _settings.LoadAsync(token).ConfigureAwait(false);
            var alerts = (current.AlertSettings ?? new ResourceAlertSettings()).CloneNormalized();
            var overrides = new Dictionary<string, HostAlertOverride>(alerts.HostOverrides, StringComparer.OrdinalIgnoreCase);
            if (!overrides.Remove(key))
            {
                throw new KeyNotFoundException($"Host alert override not found: {key}");
            }

            var next = (alerts with { HostOverrides = overrides }).CloneNormalized();
            return await SaveSettingsCoreAsync(current with { AlertSettings = next }, token).ConfigureAwait(false);
        }, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> SetTaskAlertOverrideAsync(
        string taskName, TaskAlertOverride rule, string expectedRevision, CancellationToken cancellationToken = default) =>
        MutateAsync(expectedRevision, async token =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
            ArgumentNullException.ThrowIfNull(rule);
            var configuration = await _loader.LoadAsync(_paths.RootDirectory, token).ConfigureAwait(false);
            var task = configuration.GetTask(taskName.Trim());
            var current = await _settings.LoadAsync(token).ConfigureAwait(false);
            var alerts = (current.AlertSettings ?? new ResourceAlertSettings()).CloneNormalized();
            var overrides = new Dictionary<string, TaskAlertOverride>(alerts.TaskOverrides, StringComparer.OrdinalIgnoreCase);
            if (rule.IsDefault) { overrides.Remove(task.Name); }
            else { overrides[task.Name] = rule; }
            var next = (alerts with { TaskOverrides = overrides }).CloneNormalized();
            ResourceAlertSettingsValidator.Validate(next);
            return await SaveSettingsCoreAsync(current with { AlertSettings = next }, token).ConfigureAwait(false);
        }, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> ClearTaskAlertOverrideAsync(
        string taskName, string expectedRevision, CancellationToken cancellationToken = default) =>
        MutateAsync(expectedRevision, async token =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
            var key = taskName.Trim();
            var current = await _settings.LoadAsync(token).ConfigureAwait(false);
            var alerts = (current.AlertSettings ?? new ResourceAlertSettings()).CloneNormalized();
            var overrides = new Dictionary<string, TaskAlertOverride>(alerts.TaskOverrides, StringComparer.OrdinalIgnoreCase);
            if (!overrides.Remove(key))
            {
                throw new KeyNotFoundException($"Task alert override not found: {key}");
            }

            var next = (alerts with { TaskOverrides = overrides }).CloneNormalized();
            return await SaveSettingsCoreAsync(current with { AlertSettings = next }, token).ConfigureAwait(false);
        }, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> SetAutoRestartEnabledAsync(
        bool enabled, string expectedRevision, CancellationToken cancellationToken = default) =>
        MutateAsync(expectedRevision, async token =>
        {
            var current = await _settings.LoadAsync(token).ConfigureAwait(false);
            var autoRestart = (current.AutoRestartSettings ?? new AutoRestartSettings()).CloneNormalized() with { Enabled = enabled };
            AutoRestartSettingsValidator.Validate(autoRestart);
            return await SaveSettingsCoreAsync(current with { AutoRestartSettings = autoRestart }, token).ConfigureAwait(false);
        }, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> AddAutoRestartRuleAsync(
        AutoRestartRule rule, string expectedRevision, CancellationToken cancellationToken = default) =>
        WriteAutoRestartRuleAsync(rule, expectedRevision, create: true, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> UpdateAutoRestartRuleAsync(
        AutoRestartRule rule, string expectedRevision, CancellationToken cancellationToken = default) =>
        WriteAutoRestartRuleAsync(rule, expectedRevision, create: false, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> UpsertAutoRestartRuleAsync(
        AutoRestartRule rule, string expectedRevision, CancellationToken cancellationToken = default) =>
        WriteAutoRestartRuleAsync(rule, expectedRevision, create: null, cancellationToken);

    private Task<WorkspaceMutation<ApplicationSettings>> WriteAutoRestartRuleAsync(
        AutoRestartRule rule, string expectedRevision, bool? create, CancellationToken cancellationToken) =>
        MutateAsync(expectedRevision, async token =>
        {
            ArgumentNullException.ThrowIfNull(rule);
            var normalized = rule.Normalize();
            AutoRestartSettingsValidator.ValidateRule(normalized);
            if (normalized.TargetKind == AutoRestartTargetKind.ManagedTask)
            {
                var configuration = await _loader.LoadAsync(_paths.RootDirectory, token).ConfigureAwait(false);
                _ = configuration.GetTask(normalized.TaskName!);
            }

            var current = await _settings.LoadAsync(token).ConfigureAwait(false);
            var autoRestart = (current.AutoRestartSettings ?? new AutoRestartSettings()).CloneNormalized();
            var rules = autoRestart.Rules.ToList();
            var index = rules.FindIndex(existing => string.Equals(existing.Id, normalized.Id, StringComparison.OrdinalIgnoreCase));
            if (create == true && index >= 0) { throw new ArgumentException($"Auto-restart rule ID '{normalized.Id}' already exists; use autorestart update."); }
            if (create == false && index < 0) { throw new KeyNotFoundException($"Auto-restart rule ID '{normalized.Id}' does not exist; use autorestart add."); }
            if (index < 0) { rules.Add(normalized); }
            else { rules[index] = normalized; }

            var next = (autoRestart with { Rules = rules }).CloneNormalized();
            AutoRestartSettingsValidator.Validate(next);
            return await SaveSettingsCoreAsync(current with { AutoRestartSettings = next }, token).ConfigureAwait(false);
        }, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> RemoveAutoRestartRuleAsync(
        string ruleId, string expectedRevision, CancellationToken cancellationToken = default) =>
        MutateAsync(expectedRevision, async token =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
            var key = ruleId.Trim();
            var current = await _settings.LoadAsync(token).ConfigureAwait(false);
            var autoRestart = (current.AutoRestartSettings ?? new AutoRestartSettings()).CloneNormalized();
            var rules = autoRestart.Rules.Where(rule => !string.Equals(rule.Id, key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (rules.Length == autoRestart.Rules.Count)
            {
                throw new KeyNotFoundException($"Auto-restart rule not found: {key}");
            }

            return await SaveSettingsCoreAsync(
                current with { AutoRestartSettings = autoRestart with { Rules = rules } },
                token).ConfigureAwait(false);
        }, cancellationToken);

    public Task<WorkspaceMutation<ApplicationSettings>> SetAutoRestartRuleEnabledAsync(
        string ruleId, bool enabled, string expectedRevision, CancellationToken cancellationToken = default) =>
        MutateAsync(expectedRevision, async token =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
            var key = ruleId.Trim();
            var current = await _settings.LoadAsync(token).ConfigureAwait(false);
            var autoRestart = (current.AutoRestartSettings ?? new AutoRestartSettings()).CloneNormalized();
            var rules = autoRestart.Rules.ToList();
            var index = rules.FindIndex(rule => string.Equals(rule.Id, key, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new KeyNotFoundException($"Auto-restart rule not found: {key}");
            }

            rules[index] = rules[index] with { Enabled = enabled };
            return await SaveSettingsCoreAsync(
                current with { AutoRestartSettings = autoRestart with { Rules = rules } },
                token).ConfigureAwait(false);
        }, cancellationToken);
}
