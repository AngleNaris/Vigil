using System.Text;
using System.Security.Principal;
using SystemAutorun.Windows.Scheduling;
using SystemAutorun.Cli;

Console.InputEncoding = new UTF8Encoding(false, true);
Console.OutputEncoding = new UTF8Encoding(false);
using var stopped = new CancellationTokenSource();
ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; stopped.Cancel(); };
Console.CancelKeyPress += cancel;
try { return await new CliApplication(uninstallBoot: UninstallBoot).RunAsync(args, Console.In, Console.Out, Console.Error, stopped.Token); }
finally { Console.CancelKeyPress -= cancel; }

static bool UninstallBoot()
{
    using var identity = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
    { throw new UnauthorizedAccessException("Use an elevated console to remove the Vigil Boot task."); }
    return new BootTaskScheduler().Uninstall();
}
