using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using SystemAutorun.Agent;
using SystemAutorun.Cli;
using SystemAutorun.Core.Configuration;
using SystemAutorun.Core.Ipc;
using SystemAutorun.Core.Models;
using SystemAutorun.Core.Services;
using SystemAutorun.Windows.Startup;

namespace SystemAutorun.IntegrationTests;

public sealed class CliFullParityTests
{
    [Fact]
    public async Task TaskUpdateReorderAutomationAndStartOnAppLaunchRoundTripThroughRealPipe()
    {
        await using var server = new ConfigurationControlPlaneTests.ServerFixture();
        var cli = new CliApplication();

        var initial = await RunJsonAsync(cli, ["--root", server.Root, "config", "show", "--json"]);
        var rev = initial.GetProperty("revision").GetString()!;

        var addA = """{"name":"alpha","type":"windows","executable":"C:\\Windows\\System32\\notepad.exe","arguments":[],"healthType":"process","healthPattern":"notepad.exe","expectedRunning":true}""";
        var resA = await RunJsonAsync(cli, ["--root", server.Root, "task", "add", "--file", "-", "--expected-revision", rev, "--json"], addA);
        Assert.True(resA.GetProperty("ok").GetBoolean());
        rev = resA.GetProperty("revision").GetString()!;

        var addB = """{"name":"beta","type":"windows","executable":"C:\\Windows\\System32\\cmd.exe","arguments":["/c","echo"],"healthType":"process","healthPattern":"cmd.exe","expectedRunning":false}""";
        var resB = await RunJsonAsync(cli, ["--root", server.Root, "task", "add", "--file", "-", "--expected-revision", rev, "--json"], addB);
        Assert.True(resB.GetProperty("ok").GetBoolean());
        rev = resB.GetProperty("revision").GetString()!;

        // task update (edit & rename alpha -> alpha-v2)
        var updateJson = """{"originalName":"alpha","task":{"name":"alpha-v2","type":"windows","executable":"C:\\Windows\\System32\\notepad.exe","arguments":["--serve"],"healthType":"process","healthPattern":"notepad.exe","expectedRunning":true}}""";
        var updated = await RunJsonAsync(cli, ["--root", server.Root, "task", "update", "--file", "-", "--expected-revision", rev, "--json"], updateJson);
        Assert.True(updated.GetProperty("ok").GetBoolean());
        rev = updated.GetProperty("revision").GetString()!;

        // task reorder (beta before alpha-v2)
        var reordered = await RunJsonAsync(cli, ["--root", server.Root, "task", "reorder", "--file", "-", "--expected-revision", rev, "--json"], """{"orderedNames":["beta","alpha-v2"]}""");
        Assert.True(reordered.GetProperty("ok").GetBoolean());
        rev = reordered.GetProperty("revision").GetString()!;

        // task automation (per-task startOnAppLaunch & autoRecover)
        var automated = await RunJsonAsync(cli, ["--root", server.Root, "task", "automation", "alpha-v2", "--file", "-", "--expected-revision", rev, "--json"], """{"startOnAppLaunch":true,"autoRecover":false}""");
        Assert.True(automated.GetProperty("ok").GetBoolean());

        var cfg = await RunJsonAsync(cli, ["--root", server.Root, "config", "show", "--json"]);
        var tasks = cfg.GetProperty("data").GetProperty("configuration").GetProperty("tasks");
        Assert.Equal("beta", tasks[0].GetProperty("name").GetString());
        Assert.Equal("alpha-v2", tasks[1].GetProperty("name").GetString());
        Assert.True(tasks[1].GetProperty("startOnAppLaunch").GetBoolean());
        Assert.False(tasks[1].GetProperty("autoRecover").GetBoolean());

        // task start-on-app-launch reaches Agent RPC
        var launchRes = await RunAsync(cli, ["--root", server.Root, "task", "start-on-app-launch", "--json"]);
        using var launchDoc = JsonDocument.Parse(launchRes.Output);
        Assert.True(launchDoc.RootElement.TryGetProperty("data", out _));
        Assert.True(launchRes.ExitCode is 0 or 1);
    }

    [Fact]
    public async Task AlertsGetSetHostAndTaskOverridesPersistAcrossReads()
    {
        await using var server = new ConfigurationControlPlaneTests.ServerFixture();
        var cli = new CliApplication();

        var initial = await RunJsonAsync(cli, ["--root", server.Root, "config", "show", "--json"]);
        var rev = initial.GetProperty("revision").GetString()!;

        var addTask = """{"name":"svc-alert","type":"windows","executable":"C:\\Windows\\System32\\notepad.exe","arguments":[],"healthType":"process","healthPattern":"notepad.exe"}""";
        rev = (await RunJsonAsync(cli, ["--root", server.Root, "task", "add", "--file", "-", "--expected-revision", rev, "--json"], addTask)).GetProperty("revision").GetString()!;

        // alerts set (global)
        var globalJson = """{"enabled":true,"cpu_sustain_seconds":45,"notification_cooldown_minutes":5,"host_cpu_percent":88,"host_memory_percent":82,"host_storage_percent":91,"process_cpu_percent":75,"process_memory_percent":20,"process_memory_mb":1024,"host_overrides":{},"task_overrides":{}}""";
        var setRes = await RunJsonAsync(cli, ["--root", server.Root, "alerts", "set", "--file", "-", "--expected-revision", rev, "--json"], globalJson);
        Assert.True(setRes.GetProperty("ok").GetBoolean());
        rev = setRes.GetProperty("revision").GetString()!;

        // alerts host set local
        var hostSet = await RunJsonAsync(cli, ["--root", server.Root, "alerts", "host", "set", "local", "--file", "-", "--expected-revision", rev, "--json"], """{"cpu_percent":93,"storage_percent":96}""");
        Assert.True(hostSet.GetProperty("ok").GetBoolean());
        rev = hostSet.GetProperty("revision").GetString()!;

        // alerts task set svc-alert
        var taskSet = await RunJsonAsync(cli, ["--root", server.Root, "alerts", "task", "set", "svc-alert", "--file", "-", "--expected-revision", rev, "--json"], """{"memory_mb":4096}""");
        Assert.True(taskSet.GetProperty("ok").GetBoolean());
        rev = taskSet.GetProperty("revision").GetString()!;

        // alerts get --host local returns effective merged values
        var hostView = await RunJsonAsync(cli, ["--root", server.Root, "alerts", "get", "--host", "local", "--json"]);
        Assert.Equal(93.0, hostView.GetProperty("data").GetProperty("effective").GetProperty("cpuPercent").GetDouble());
        Assert.Equal(82.0, hostView.GetProperty("data").GetProperty("effective").GetProperty("memoryPercent").GetDouble());
        Assert.Equal(96.0, hostView.GetProperty("data").GetProperty("effective").GetProperty("storagePercent").GetDouble());

        // alerts get --task svc-alert returns effective merged values
        var taskView = await RunJsonAsync(cli, ["--root", server.Root, "alerts", "get", "--task", "svc-alert", "--json"]);
        Assert.Equal(4096L * 1024 * 1024, taskView.GetProperty("data").GetProperty("effective").GetProperty("memoryBytes").GetInt64());

        // clear host & task overrides
        rev = (await RunJsonAsync(cli, ["--root", server.Root, "alerts", "host", "clear", "local", "--expected-revision", rev, "--yes", "--json"])).GetProperty("revision").GetString()!;
        _ = await RunJsonAsync(cli, ["--root", server.Root, "alerts", "task", "clear", "svc-alert", "--expected-revision", rev, "--yes", "--json"]);

        var afterClear = await RunJsonAsync(cli, ["--root", server.Root, "alerts", "get", "--host", "local", "--json"]);
        Assert.Equal(JsonValueKind.Null, afterClear.GetProperty("data").GetProperty("override").ValueKind);
        Assert.Equal(88.0, afterClear.GetProperty("data").GetProperty("effective").GetProperty("cpuPercent").GetDouble());
    }

    [Fact]
    public async Task AutoRestartRulesGlobalTogglePresetsAndMaintenanceLifecycleWork()
    {
        await using var server = new ConfigurationControlPlaneTests.ServerFixture();
        var maintInstalled = false;
        var cli = new CliApplication(
            maintenanceStatus: paths => new { installed = maintInstalled, matchesRoot = maintInstalled, root = paths.RootDirectory },
            installMaintenance: paths => { maintInstalled = true; return new { installed = true, matchesRoot = true, root = paths.RootDirectory }; },
            uninstallMaintenance: () => { var was = maintInstalled; maintInstalled = false; return was; });

        // presets are local
        var presets = await RunJsonAsync(cli, ["autorestart", "presets", "--json"]);
        Assert.True(presets.GetProperty("data").GetProperty("presets").GetArrayLength() >= 3);

        // maintenance status / install / uninstall
        Assert.False((await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "maintenance", "status", "--json"])).GetProperty("data").GetProperty("installed").GetBoolean());
        Assert.Equal(4, (await RunAsync(cli, ["--root", server.Root, "autorestart", "maintenance", "install", "--json"])).ExitCode);
        Assert.True((await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "maintenance", "install", "--yes", "--json"])).GetProperty("data").GetProperty("installed").GetBoolean());
        Assert.True((await RunJsonAsync(cli, ["autorestart", "maintenance", "uninstall", "--yes", "--json"])).GetProperty("data").GetProperty("removed").GetBoolean());

        // rules CRUD + global enable/disable + per-rule enable/disable
        var rev = (await RunJsonAsync(cli, ["--root", server.Root, "config", "show", "--json"])).GetProperty("revision").GetString()!;
        rev = (await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "enable", "--expected-revision", rev, "--json"])).GetProperty("revision").GetString()!;

        var ruleJson = """{"id":"notepad-watch","name":"Notepad Watch","enabled":false,"target_kind":"process","process_name":"notepad","action_mode":"terminate_only","schedule_kind":"interval","interval_minutes":60,"sustain_seconds":30,"cooldown_minutes":15}""";
        rev = (await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "add", "--file", "-", "--expected-revision", rev, "--json"], ruleJson)).GetProperty("revision").GetString()!;

        // duplicate add rejected
        var dup = await RunAsync(cli, ["--root", server.Root, "autorestart", "add", "--file", "-", "--expected-revision", rev, "--json"], ruleJson);
        Assert.Equal(2, dup.ExitCode);

        // rule enable
        rev = (await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "rule", "enable", "notepad-watch", "--expected-revision", rev, "--json"])).GetProperty("revision").GetString()!;

        // list & show
        var list = await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "list", "--json"]);
        Assert.True(list.GetProperty("data").GetProperty("enabled").GetBoolean());
        Assert.Equal("notepad-watch", list.GetProperty("data").GetProperty("rules")[0].GetProperty("id").GetString());
        var shown = await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "show", "notepad-watch", "--json"]);
        Assert.True(shown.GetProperty("data").GetProperty("enabled").GetBoolean());

        // update & upsert
        var updatedJson = """{"id":"notepad-watch","name":"Notepad Watch Updated","enabled":true,"target_kind":"process","process_name":"notepad","action_mode":"terminate_only","schedule_kind":"daily","daily_time":"03:30","sustain_seconds":30,"cooldown_minutes":20}""";
        rev = (await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "update", "--file", "-", "--expected-revision", rev, "--json"], updatedJson)).GetProperty("revision").GetString()!;
        Assert.Equal("Notepad Watch Updated", (await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "show", "notepad-watch", "--json"])).GetProperty("data").GetProperty("name").GetString());

        // remove & global disable
        rev = (await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "remove", "notepad-watch", "--expected-revision", rev, "--yes", "--json"])).GetProperty("revision").GetString()!;
        _ = await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "disable", "--expected-revision", rev, "--json"]);
        var after = await RunJsonAsync(cli, ["--root", server.Root, "autorestart", "list", "--json"]);
        Assert.False(after.GetProperty("data").GetProperty("enabled").GetBoolean());
        Assert.Equal(0, after.GetProperty("data").GetProperty("rules").GetArrayLength());
    }

    [Fact]
    public async Task MonitorProcessesAndResourcesRoutesDispatchAndValidateArguments()
    {
        using var root = new TempWorkspace();
        var captured = new List<CliRequest>();
        var transport = new FuncTransport(req =>
        {
            captured.Add(req);
            if (req.Command == "configuration")
            {
                var snap = new ConfigurationWorkspaceSnapshot(new string('a', 64), DateTimeOffset.UtcNow,
                    new AutorunConfiguration(1, new AutorunSettings("logs", "backups", 5),
                        [new AutorunTask("svc", AutorunTaskType.Windows, true, "", @"C:\Apps\Svc.exe", [], null, null, null, null, [], 0,
                            new HealthCheckDefinition(HealthCheckType.Process, "Svc.exe", null, null, 30, null, null),
                            new LaunchOptions(RunAsMode.CurrentUser, LaunchTrigger.Logon, WindowMode.Hidden, ProcessLifecycle.Tracked), true)],
                        root.Path),
                    new ApplicationSettings());
                return new AgentResponse("req", true, snap, Revision: snap.Revision);
            }
            if (req.Command == "process-monitor")
            {
                return new AgentResponse("req", true, Array.Empty<object>());
            }
            return new AgentResponse("req", true, new { schemaVersion = 1, points = Array.Empty<object>() });
        });

        var cli = new CliApplication(_ => transport);

        Assert.Equal(0, (await RunAsync(cli, ["--root", root.Path, "monitor", "processes", "--json"])).ExitCode);
        Assert.Equal("process-monitor", captured.Last().Command);

        Assert.Equal(0, (await RunAsync(cli, ["--root", root.Path, "monitor", "resources", "--task", "svc", "--window", "15m", "--buckets", "60", "--json"])).ExitCode);
        Assert.Equal("resource-history", captured.Last().Command);
        var query = Assert.IsType<ResourceHistoryQuery>(captured.Last().Payload);
        Assert.Equal("svc", query.TaskName);
        Assert.Equal(60, query.BucketCount);

        Assert.Equal(0, (await RunAsync(cli, ["--root", root.Path, "monitor", "resources", "--host", "nas-1", "--source", "durable", "--window", "7d", "--recent-v2", "--json"])).ExitCode);
        Assert.Equal("recent-resources-v2", captured.Last().Command);
        var hostQuery = Assert.IsType<ResourceHistoryQuery>(captured.Last().Payload);
        Assert.Equal("nas-1", hostQuery.RemoteHostId);
        Assert.Equal(ResourceHistorySource.Durable, hostQuery.Source);

        foreach (var window in new[] { "15d", "360h" })
        {
            Assert.Equal(0, (await RunAsync(cli, ["--root", root.Path, "monitor", "resources", "--source", "durable", "--window", window, "--json"])).ExitCode);
            Assert.Equal("resource-history", captured.Last().Command);
            var longQuery = Assert.IsType<ResourceHistoryQuery>(captured.Last().Payload);
            Assert.Equal(ResourceHistorySource.Durable, longQuery.Source);
            Assert.Equal(TimeSpan.FromDays(15), longQuery.To - longQuery.From);
        }

        // mutually exclusive --task and --host rejected
        Assert.Equal(2, (await RunAsync(cli, ["--root", root.Path, "monitor", "resources", "--task", "svc", "--host", "nas-1", "--json"])).ExitCode);
    }

    [Fact]
    public async Task StartupDisableRestoreRebuildSelfToggleAndBootCommandsWorkEndToEnd()
    {
        var mutator = new RecordingStartupMutator();
        var selfState = false;
        var bootInstalled = false;
        var bootStarted = false;
        var reader = new StartupGuiControlPlaneTests.Reader();
        await using var server = new ConfigurationControlPlaneTests.ServerFixture(
            startupReader: reader,
            startupMutator: mutator,
            selfToggle: (enabled, root) => { selfState = enabled; return new { enabled, registered = enabled, executable = @"C:\Vigil\Vigil.exe", root }; });

        var cli = new CliApplication(
            uninstallBoot: () => { var was = bootInstalled; bootInstalled = false; return was; },
            installBoot: (paths, _) => { bootInstalled = true; return Task.FromResult<object>(new { installed = true, verified = true, displayName = @"\Vigil\Boot", root = paths.RootDirectory }); },
            startBoot: () => { bootStarted = true; });

        // startup disable by entry ID
        var disById = await RunJsonAsync(cli, ["--root", server.Root, "startup", "disable", StartupGuiControlPlaneTests.Entry.Id, "--yes", "--json"]);
        Assert.True(disById.GetProperty("ok").GetBoolean());
        Assert.Equal("bk-1", disById.GetProperty("data").GetProperty("backupId").GetString());

        // startup disable by JSON file/stdin
        var disByJson = await RunJsonAsync(cli, ["--root", server.Root, "startup", "disable", "--file", "-", "--yes", "--json"],
            """{"source":"HKCU","name":"CustomApp"}""");
        Assert.True(disByJson.GetProperty("ok").GetBoolean());
        Assert.Equal("CustomApp", mutator.LastDisabledName);

        // startup restore (supports backup: prefix)
        var restored = await RunJsonAsync(cli, ["--root", server.Root, "startup", "restore", "backup:bk-1", "--yes", "--json"]);
        Assert.True(restored.GetProperty("ok").GetBoolean());
        Assert.Equal("bk-1", mutator.LastRestoredBackupId);

        // startup rebuild
        var rebuilt = await RunJsonAsync(cli, ["--root", server.Root, "startup", "rebuild", "backup:bk-2", "--file", "-", "--yes", "--json"],
            """{"target":"C:\\Apps\\Tool.exe","arguments":"--quiet","workingDirectory":"C:\\Apps"}""");
        Assert.True(rebuilt.GetProperty("ok").GetBoolean());
        Assert.Equal("bk-2", mutator.LastRebuiltBackupId);
        Assert.Equal(@"C:\Apps\Tool.exe", mutator.LastRebuiltTarget);

        // startup self enable / disable
        var selfOn = await RunJsonAsync(cli, ["--root", server.Root, "startup", "self", "enable", "--yes", "--json"]);
        Assert.True(selfOn.GetProperty("data").GetProperty("enabled").GetBoolean());
        Assert.True(selfState);
        var selfOff = await RunJsonAsync(cli, ["--root", server.Root, "startup", "self", "disable", "--yes", "--json"]);
        Assert.False(selfOff.GetProperty("data").GetProperty("enabled").GetBoolean());
        Assert.False(selfState);

        // startup boot install / start / uninstall
        Assert.Equal(4, (await RunAsync(cli, ["--root", server.Root, "startup", "boot", "install", "--json"])).ExitCode);
        Assert.True((await RunJsonAsync(cli, ["--root", server.Root, "startup", "boot", "install", "--yes", "--json"])).GetProperty("data").GetProperty("installed").GetBoolean());
        Assert.True(bootInstalled);
        Assert.True((await RunJsonAsync(cli, ["startup", "boot", "start", "--yes", "--json"])).GetProperty("data").GetProperty("started").GetBoolean());
        Assert.True(bootStarted);
        Assert.True((await RunJsonAsync(cli, ["startup", "boot", "uninstall", "--yes", "--json"])).GetProperty("data").GetProperty("removed").GetBoolean());
        Assert.False(bootInstalled);
    }

    [Fact]
    public async Task RealCliExecutableEmitsCompleteMachineReadableSchemaAndPresetsOffline()
    {
        var executable = typeof(CliFullParityTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(item => item.Key == "CliExecutablePath").Value!;

        var schemaOut = await RunProcessAsync(executable, ["schema", "--json"]);
        Assert.Equal(0, schemaOut.ExitCode);
        Assert.Empty(schemaOut.Error);
        using var schemaDoc = JsonDocument.Parse(schemaOut.Output);
        Assert.True(schemaDoc.RootElement.GetProperty("ok").GetBoolean());
        var commands = schemaDoc.RootElement.GetProperty("data").GetProperty("commands")
            .EnumerateArray().Select(item => item.GetProperty("command").GetString()!).ToHashSet(StringComparer.Ordinal);
        foreach (var route in CliArguments.Routes)
        {
            Assert.Contains(route.Key, commands);
        }

        var presetsOut = await RunProcessAsync(executable, ["autorestart", "presets", "--json"]);
        Assert.Equal(0, presetsOut.ExitCode);
        Assert.Empty(presetsOut.Error);
        using var presetsDoc = JsonDocument.Parse(presetsOut.Output);
        Assert.True(presetsDoc.RootElement.GetProperty("ok").GetBoolean());
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(CliApplication cli, string[] args, string stdin = "")
    {
        using var input = new StringReader(stdin);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await cli.RunAsync(args, input, output, error);
        return (code, output.ToString(), error.ToString());
    }

    private static async Task<JsonElement> RunJsonAsync(CliApplication cli, string[] args, string stdin = "")
    {
        var result = await RunAsync(cli, args, stdin);
        Assert.Equal(0, result.ExitCode);
        using var doc = JsonDocument.Parse(result.Output);
        return doc.RootElement.Clone();
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunProcessAsync(string executable, string[] args)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) { start.ArgumentList.Add(arg); }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        return (process.ExitCode, await output, await error);
    }

    private sealed class FuncTransport(Func<CliRequest, AgentResponse> handler) : ICliTransport
    {
        public Task<AgentResponse> SendAsync(CliRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class RecordingStartupMutator : IStartupMutator
    {
        public string? LastDisabledName { get; private set; }
        public string? LastRestoredBackupId { get; private set; }
        public string? LastRebuiltBackupId { get; private set; }
        public string? LastRebuiltTarget { get; private set; }

        public Task<StartupMutationResult> DisableAsync(string source, string name, string? origin, CancellationToken cancellationToken = default)
        {
            LastDisabledName = name;
            return Task.FromResult(new StartupMutationResult(true, "disable", source, name, "bk-1"));
        }

        public Task<StartupMutationResult> RestoreAsync(string backupId, CancellationToken cancellationToken = default)
        {
            LastRestoredBackupId = backupId;
            return Task.FromResult(new StartupMutationResult(true, "restore", "HKCU", "Restored", backupId));
        }

        public Task<StartupRebuildResult> RebuildAsync(string backupId, string target, string? arguments, string? workingDirectory, CancellationToken cancellationToken = default)
        {
            LastRebuiltBackupId = backupId;
            LastRebuiltTarget = target;
            return Task.FromResult(new StartupRebuildResult(true, backupId, "Startup", "Rebuilt", @"C:\Startup\Rebuilt.lnk", target));
        }
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("SystemAutorun-parity-").FullName;
        public TempWorkspace() => File.WriteAllText(System.IO.Path.Combine(Path, "autorun.yaml"), "version: 1\ntasks: []\n");
        public void Dispose() { if (Directory.Exists(Path)) { Directory.Delete(Path, recursive: true); } }
    }
}

public sealed partial class StartupMutationAdapterTests
{
    [Fact]
    public async Task ShortcutRebuildCreatesRealLinkInIsolatedDirectoryAndRecordsRebuiltLedger()
    {
        using var fixture = new Fixture();
        var origin = await fixture.CreateLinkAsync("Startup");
        using var manager = fixture.Manager();
        var entry = Assert.Single((await manager.GetSnapshotAsync()).Entries);
        var disabled = await manager.DisableAsync("Startup", entry.Name, entry.Origin);
        Assert.True(disabled.Succeeded);
        Assert.False(File.Exists(origin));

        var rebuilt = await manager.RebuildAsync(disabled.BackupId, @"C:\Windows\System32\notepad.exe", "--test", @"C:\Windows\System32");
        Assert.True(rebuilt.Succeeded);
        Assert.True(File.Exists(origin));

        var ledger = StartupBackupLedger.Read(await File.ReadAllBytesAsync(fixture.Paths.StartupBackupPath), requireComplete: true);
        var record = Assert.Single(ledger.Records);
        Assert.Equal("rebuilt", record.EffectiveDisposition);
        Assert.Equal(@"C:\Windows\System32\notepad.exe", record.Rebuild?.Target);
        Assert.NotNull(record.RebuiltAt);
        Assert.Null(record.RestoredAt);
        fixture.AssertNoTransactionOrTemps();
    }
}
