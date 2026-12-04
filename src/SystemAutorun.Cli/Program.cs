using System.Text;
using System.Security.Principal;
using SystemAutorun.Core.Configuration;
using SystemAutorun.Core.Infrastructure;
using SystemAutorun.Windows.Scheduling;
using SystemAutorun.Cli;

Console.InputEncoding = new UTF8Encoding(false, true);
Console.OutputEncoding = new UTF8Encoding(false);
using var stopped = new CancellationTokenSource();
ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; stopped.Cancel(); };
Console.CancelKeyPress += cancel;
try
{
    return await new CliApplication(
        uninstallBoot: UninstallBoot,
        installBoot: InstallBootAsync,
        startBoot: StartBoot,
        maintenanceStatus: GetMaintenanceStatus,
        installMaintenance: InstallMaintenance,
        uninstallMaintenance: UninstallMaintenance)
        .RunAsync(args, Console.In, Console.Out, Console.Error, stopped.Token);
}
finally { Console.CancelKeyPress -= cancel; }

static void EnsureElevated(string action)
{
    using var identity = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
    { throw new UnauthorizedAccessException($"Use an elevated console to {action}."); }
}

static bool UninstallBoot()
{
    EnsureElevated("remove the Vigil Boot task");
    return new BootTaskScheduler().Uninstall();
}

static async Task<object> InstallBootAsync(ProjectPaths paths, CancellationToken token)
{
    EnsureElevated("install the Vigil Boot task");
    var trustedAgentPath = BootConfigurationStore.ResolveTrustedAgentPath();
    var bootPaths = await new BootConfigurationStore(new ConfigurationLoader()).PrepareAsync(paths, token).ConfigureAwait(false);
    return new BootTaskScheduler().Install(trustedAgentPath, bootPaths.RootDirectory);
}

static void StartBoot()
{
    EnsureElevated("trigger the Vigil Boot task");
    new BootTaskScheduler().Run();
}

static object GetMaintenanceStatus(ProjectPaths paths) =>
    new MaintenanceTaskScheduler().GetStatus(paths.RootDirectory);

static object InstallMaintenance(ProjectPaths paths)
{
    EnsureElevated("install the Vigil Maintenance task");
    using var identity = WindowsIdentity.GetCurrent();
    var sid = identity.User?.Value ?? throw new InvalidOperationException("Unable to determine current Windows user SID.");
    var elevatedExe = ResolveElevatedExecutablePath(paths);
    return new MaintenanceTaskScheduler().Install(elevatedExe, paths.RootDirectory, sid);
}

static bool UninstallMaintenance()
{
    EnsureElevated("remove the Vigil Maintenance task");
    return new MaintenanceTaskScheduler().Uninstall();
}

static string ResolveElevatedExecutablePath(ProjectPaths paths)
{
    var configured = Environment.GetEnvironmentVariable("VIGIL_ELEVATED_PATH");
    var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
    var parentDir = Path.GetDirectoryName(baseDir);
    var candidates = new List<string?>
    {
        configured,
        parentDir is null ? null : Path.Combine(parentDir, "runtime", "Vigil.Elevated.exe"),
        Path.Combine(baseDir, "runtime", "Vigil.Elevated.exe"),
        Path.Combine(baseDir, "Vigil.Elevated.exe"),
    };
    var developmentRoot = Path.Combine(paths.RootDirectory, "src", "SystemAutorun.Elevated", "bin");
    if (Directory.Exists(developmentRoot))
    {
        candidates.AddRange(Directory
            .EnumerateFiles(developmentRoot, "Vigil.Elevated.exe", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc));
    }

    return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
        ?? throw new FileNotFoundException("Vigil.Elevated.exe was not found; set VIGIL_ELEVATED_PATH if running from a custom layout.");
}
