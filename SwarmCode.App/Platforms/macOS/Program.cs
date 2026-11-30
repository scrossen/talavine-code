using AppKit;
using Foundation;

namespace SwarmCode.App;

internal static class Program
{
    private static Platforms.macOS.AppDelegate? _delegate;

    private static int Main(string[] args)
    {
        // The artifact gate exercises the actual native runtime without opening
        // windows, starting workers, reading a profile or contacting providers.
        if (args is ["--verify-runtime-startup"])
        {
            Console.WriteLine("PASS: native runtime started.");
            return 0;
        }
        if (args is ["--supervisor-import", var importProfile, var manifest])
        {
            try
            {
                if (!Path.IsPathFullyQualified(importProfile) || !File.Exists(Path.Combine(importProfile, "goals", "objectives.json"))) return 2;
                SwarmCode.Hosting.Supervision.SupervisionHandoffImporter.ImportAsync(SwarmCode.Hosting.SwarmCodeDataPaths.OpenExisting(importProfile), manifest).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("Supervisor import held: " + ex.GetType().Name); return 2; }
        }
#if DEBUG
        if (args is ["--verify-supervisor-startup", var supervisorReport])
            return Task.Run(() => Platforms.macOS.MacSupervisorVerification.RunAsync(Path.GetFullPath(supervisorReport))).GetAwaiter().GetResult();
#endif
        if (args.Any(a => a.StartsWith("--supervisor-", StringComparison.Ordinal))) return 2;
        if (Environment.GetEnvironmentVariable("SWARMCODE_SUPERVISOR_RESTART") is { } generation)
        {
            try
            {
                var home = Environment.GetEnvironmentVariable(SwarmCode.Hosting.SwarmCodeDataPaths.HomeEnvironmentVariable);
                if (home is null || !SwarmCode.Hosting.Supervision.SupervisorWatchdog.AuthorizeRestartAsync(home, generation,
                    Environment.GetEnvironmentVariable("SWARMCODE_SUPERVISOR_TOKEN")).GetAwaiter().GetResult()) return 2;
                Environment.SetEnvironmentVariable("SWARMCODE_SUPERVISOR_RESTART", null);
                Environment.SetEnvironmentVariable("SWARMCODE_SUPERVISOR_TOKEN", null);
            }
            catch (Exception ex) { Console.Error.WriteLine("Supervisor startup held: " + ex.GetType().Name); return 2; }
        }
        if (args is ["--configure-macos-authorization-from-stdin"])
            return Task.Run(() => Platforms.macOS.Services.MacAuthorizationCredentialInput.RunAsync(
                new SwarmCode.Hosting.SwarmCodeDataPaths(), DesktopHost.MacKeychainServiceName)).GetAwaiter().GetResult();
        NSApplication.Init();
        if (args is [SwarmCode.Hosting.Secrets.MacAuthorizationProbeCommand.Mode, var authorizationChallenge])
            return SwarmCode.Hosting.Secrets.MacAuthorizationProbeCommand.RunNativeMode(authorizationChallenge);
        // Apple bundles put Content in Resources, separate from the managed
        // assemblies in MonoBundle where Playwright normally looks for it.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH")))
            Environment.SetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH", NSBundle.MainBundle.ResourcePath);

        // Exercise the signed app's driver discovery without opening a browser,
        // composing a workspace, or reading a user profile.
        if (args is ["--verify-playwright-driver"])
        {
            try
            {
                using var playwright = Microsoft.Playwright.Playwright.CreateAsync().GetAwaiter().GetResult();
                Console.WriteLine("PASS: bundled Playwright driver started.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
#if DEBUG
        if (args is ["--verify-managed-browser", var browserReport])
            return Task.Run(() => SwarmCode.Hosting.Diagnostics.ManagedBrowserVerification.RunAsync(browserReport)).GetAwaiter().GetResult();
        if (args is ["--verify-secret-dispatch", var secretReport])
            return Platforms.macOS.Services.MacSecretDispatchVerification.Run(Path.GetFullPath(secretReport));
        if (args is ["--verify-desktop-ui-mutations", var reportPath])
            return Platforms.macOS.MacDesktopMutationVerification.Run(Path.GetFullPath(reportPath));
        if (args is ["--verify-local-profile"])
            return Task.Run(() => Platforms.macOS.MacProfileVerification.RunAsync()).GetAwaiter().GetResult();
        if (args is ["--verify-credential-receipt", var receipt])
            return Task.Run(() => Platforms.macOS.MacProfileVerification.RunAsync(receipt)).GetAwaiter().GetResult();
#endif
        _delegate = new Platforms.macOS.AppDelegate();
        NSApplication.SharedApplication.Delegate = _delegate;
        NSApplication.Main(args);
        return 0;
    }
}
