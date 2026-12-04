using System.Reflection;
using System.Text;
using System.Text.Json;

namespace SystemAutorun.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (TryHandleShadowProbe(args, out var exitCode))
        {
            return exitCode;
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static bool TryHandleShadowProbe(string[] args, out int exitCode)
    {
        var isVersion = args.Any(a => string.Equals(a, "--shadow-version", StringComparison.Ordinal));
        var isSelfTest = args.Any(a => string.Equals(a, "--shadow-self-test", StringComparison.Ordinal));
        if (!isVersion && !isSelfTest)
        {
            exitCode = 0;
            return false;
        }

        var version = ResolveVersion();
        if (isVersion && !isSelfTest)
        {
            var payload = new
            {
                schemaVersion = 1,
                productId = "vigil",
                version,
                ok = true,
                checks = new[] { new { id = "version", ok = true } },
            };
            EmitProbeJson(JsonSerializer.Serialize(payload));
            exitCode = 0;
            return true;
        }

        var baseDir = AppContext.BaseDirectory;
        var agentOk = File.Exists(Path.Combine(baseDir, "runtime", "Vigil.Agent.exe"));
        var elevatedOk = File.Exists(Path.Combine(baseDir, "runtime", "Vigil.Elevated.exe"));
        var cliOk = File.Exists(Path.Combine(baseDir, "cli", "vigil.exe"));
        var manifestOk = File.Exists(Path.Combine(baseDir, "publish-manifest.json"));
        var workspaceOk = CanEnsureStandardWorkspace();
        var allOk = agentOk && elevatedOk && cliOk && manifestOk && workspaceOk;

        var report = new
        {
            schemaVersion = 1,
            productId = "vigil",
            version,
            ok = allOk,
            checks = new[]
            {
                new { id = "agent", ok = agentOk },
                new { id = "elevated", ok = elevatedOk },
                new { id = "cli", ok = cliOk },
                new { id = "publish-manifest", ok = manifestOk },
                new { id = "workspace", ok = workspaceOk },
            },
        };
        EmitProbeJson(JsonSerializer.Serialize(report));
        exitCode = allOk ? 0 : 1;
        return true;
    }

    private static void EmitProbeJson(string json)
    {
        var reportFile = Environment.GetEnvironmentVariable("SHADOW_PROBE_REPORT_FILE");
        if (!string.IsNullOrWhiteSpace(reportFile))
        {
            try
            {
                File.WriteAllText(reportFile, json + "\n", new UTF8Encoding(false));
            }
            catch
            {
                // Ignore fallback file write errors
            }
        }
        try
        {
            Console.Out.WriteLine(json);
            Console.Out.Flush();
        }
        catch
        {
            // WinExe without attached console may fail stdout writes
        }
    }

    private static string ResolveVersion()
    {
        var info = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            return plusIdx > 0 ? info[..plusIdx] : info;
        }
        return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.1.3";
    }

    private static bool CanEnsureStandardWorkspace()
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                return false;
            }
            var dir = Path.Combine(localAppData, "THE SHADOW", "Vigil", "workspace");
            Directory.CreateDirectory(dir);
            return Directory.Exists(dir);
        }
        catch
        {
            return false;
        }
    }
}
