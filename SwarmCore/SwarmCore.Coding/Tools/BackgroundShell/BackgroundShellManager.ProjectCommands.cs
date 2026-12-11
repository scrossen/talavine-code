using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Native;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Services;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Tools.BackgroundShell;

public sealed partial class BackgroundShellManager
{
    public async Task<BackgroundShellInfo> WaitForProjectAsync(string owner, string id, Guid invocation, CancellationToken ct)
    {
        var shell = Find(owner, id, allKinds: true);
        if (shell.ProjectInvocation != invocation || shell.ProjectFinished is not { } finished)
            throw new InvalidOperationException("The reviewed command run is unavailable.");
        try { await finished.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await Task.Run(() => shell.StopProject()).ConfigureAwait(false);
            throw;
        }
        return shell.Info();
    }

    /// <summary>Runs a saved definition under its bound checkout. The host rechecks authority and the saved revision.</summary>
    public async Task<BackgroundShellInfo> StartProjectAsync(TaskCommandBinding binding, TaskProjectCommandRevision reviewed,
        Func<CancellationToken, Task> validateOwnerAndRevision, Action<Action> resumeWhileOwned,
        Action<CodingAcceptanceCheck> publishReport, ICodingTestReportArtifacts? artifacts, string scratchRoot, CancellationToken ct,
        Guid? invocation = null)
    {
        RequireOwner(binding.TaskId);
        reviewed.RequireRunnable();
        BackgroundShellOwnership.RequireProcessTreeContainment(BackgroundShellOwnership.IsProcessTreeContainmentSupported);
        if (MissionPrimitiveFence.IsMission) throw new InvalidOperationException("Mission work cannot run a user command.");
        var definition = reviewed.Definition with
        {
            Arguments = reviewed.Definition.Arguments?.ToArray()!,
            EnvironmentReferences = reviewed.Definition.EnvironmentReferences?.ToArray()!,
        };
        var discovery = new ProjectCommandDiscovery();
        var (candidate, workingDirectory) = await ValidateLaunchAsync(ct).ConfigureAwait(false);
        var command = definition.Check(candidate.DisplayName);
        string[] hostOnly = ["SWARMCODE_SUPERVISOR_TOKEN", "SWARMCODE_SUPERVISOR_RESTART",
            HostToolBridgeBroker.AttemptEnvironmentVariable, HostToolBridgeBroker.PipeEnvironmentVariable, NativeLaneSupport.ConversationEnvironmentVariable];
        if (definition.EnvironmentReferences.Any(name => hostOnly.Contains(name, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("This environment name is reserved by the host.");
        using var admission = _work is null ? null : await _work.EnterAsync(ct).ConfigureAwait(false);
        var options = Options;
        var shell = new Shell(this, NewId(16), binding.TaskId, BackgroundShellKind.ProjectCommand, command.Name, command.FileName, workingDirectory, options);
        shell.ProjectInvocation = invocation ?? Guid.NewGuid();
        var started = new TaskCompletionSource<BackgroundShellInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? launchFailure = null;
        Reserve(shell, options);
        _ = RunAndSettleAsync();
        return await started.Task.ConfigureAwait(false);

        async Task<(ProjectCommandCandidate Candidate, string Directory)> ValidateLaunchAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await validateOwnerAndRevision(token).ConfigureAwait(false);
            var current = await discovery.RequireCurrentCandidateAsync(binding.WorkingDirectory, reviewed.Candidate, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return (current, reviewed.RequireCurrentDirectory(binding));
        }

        async Task RunAndSettleAsync()
        {
            var token = shell.ProjectStop!.Token;
            int? exitCode = null;
            CodingAcceptanceCheck? report = null;
            var summary = "The command could not finish.";
            try
            {
                if (command.ReportKind is { } kind)
                {
                    report = await CodingCommandAcceptanceVerifier.VerifyReportAsync(binding.TaskId, binding.WorkingDirectory, command,
                        kind, workingDirectory, LaunchAsync, artifacts, scratchRoot, token, shell.ProjectInvocation).ConfigureAwait(false);
                    exitCode = report.ExitCode;
                    summary = report.Passed ? "Test report ready." : report.Evidence;
                }
                else
                {
                    var result = await LaunchAsync(new() { FileName = command.FileName, ArgumentList = command.Arguments }, token).ConfigureAwait(false);
                    exitCode = result.ExitCode;
                    summary = result.TimedOut ? "The command timed out." : exitCode != 0 ? $"Command exited with code {exitCode}." :
                        candidate.Purpose switch
                        {
                            ProjectCommandPurpose.Build => "Build exited successfully.",
                            ProjectCommandPurpose.Test => "Command exited successfully. Test results are unchecked because no report was requested.",
                            _ => "Command exited successfully.",
                        };
                }
            }
            catch (OperationCanceledException ex) { launchFailure ??= ex; summary = "Command stopped."; }
            catch (Exception ex) { launchFailure ??= ex; }
            finally
            {
                // No report may appear after a successor has acquired this task. Shutdown joins ProjectFinished.
                try { if (report?.TestEvidence is not null && !token.IsCancellationRequested && started.Task.IsCompletedSuccessfully) publishReport(report); }
                finally
                {
                    shell.CompleteProject(exitCode, summary, report?.TestEvidence);
                    if (!started.Task.IsCompletedSuccessfully)
                    {
                        lock (_gate) _shells.Remove(shell.Id);
                        Raise(new(binding.TaskId, shell.Id, BackgroundShellChangeKind.Removed));
                        if (launchFailure is OperationCanceledException) started.TrySetCanceled();
                        else started.TrySetException(launchFailure ?? new InvalidOperationException(summary));
                    }
                    else Raise(new(binding.TaskId, shell.Id, BackgroundShellChangeKind.Exited));
                }
            }
        }

        async Task<ShellExecTool.Output> LaunchAsync(ShellExecTool.Input input, CancellationToken token)
        {
            try { return await LaunchOwnedAsync(input, token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                // The report verifier intentionally generalizes failures for agent receipts. The private task
                // launcher preserves the safe preflight error for the person who can correct this definition.
                launchFailure = ex;
                throw;
            }
        }

        async Task<ShellExecTool.Output> LaunchOwnedAsync(ShellExecTool.Input input, CancellationToken token)
        {
            using var startToken = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
            await ValidateLaunchAsync(startToken.Token).ConfigureAwait(false);
            var start = new ProcessStartInfo(input.FileName!) { WorkingDirectory = workingDirectory };
            foreach (var variable in hostOnly) start.Environment.Remove(variable);
            var secrets = new ShellSecretReferences(_credentials());
            var sensitiveLines = new List<string>();
            foreach (var name in definition.EnvironmentReferences)
            {
                var value = await secrets.ExpandAsync("{{secret:" + name + "}}", startToken.Token).ConfigureAwait(false);
                await secrets.ThrowIfMissingAsync(startToken.Token).ConfigureAwait(false);
                if (value is null || value.Contains('\0')) throw new InvalidOperationException("The selected credential cannot be passed to a process.");
                start.Environment[name] = value;
                sensitiveLines.AddRange(value.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries));
            }
            ConfigureProjectExecutable(start, input.ArgumentList ?? []);
            var identity = ShellExecTool.DescribeHostProcess(start, secrets, sensitiveLines);
            await ValidateLaunchAsync(startToken.Token).ConfigureAwait(false);
            using var child = ContainedRedirectedCommand.Create(start, _ownership?.Key(binding.TaskId) ?? "coding-background-shell", _logger);
            var drain = Task.Run(() => shell.DrainProject(child.Output, identity.Scrub));
            bool timedOut = false;
            int code = -1;
            try
            {
                await validateOwnerAndRevision(startToken.Token).ConfigureAwait(false);
                // Check again after acquiring the host's owner lock. Both checks must finish
                // before the suspended worker can start, so perform the owned callback off the dispatcher.
                await Task.Run(() => resumeWhileOwned(() =>
                {
                    startToken.Token.ThrowIfCancellationRequested();
                    discovery.RequireCurrentCandidateAsync(binding.WorkingDirectory, reviewed.Candidate, startToken.Token)
                        .GetAwaiter().GetResult();
                    reviewed.RequireCurrentDirectory(binding);
                    startToken.Token.ThrowIfCancellationRequested();
                    child.Resume();
                }), startToken.Token).ConfigureAwait(false);
                started.TrySetResult(shell.Info());
                Raise(new(binding.TaskId, shell.Id, BackgroundShellChangeKind.Started));
                Prune(binding.TaskId, options.RetainFinishedPerConversation);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
                try { await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false); code = child.ExitCode; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { timedOut = true; }
            }
            finally
            {
                // The job can outlive its original parent. Retain the ownership entry until the job is empty.
                while (true)
                {
                    try { child.StopTree(); break; }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
                    {
                        shell.MarkProjectCleanupPending();
                        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    }
                }
                await drain.ConfigureAwait(false);
            }
            return new() { ExitCode = code, TimedOut = timedOut, HostEvidence = identity, Stdout = shell.ProjectOutput(), Stderr = "" };
        }
    }

    internal static void ConfigureProjectExecutable(ProcessStartInfo start, IReadOnlyList<string> arguments)
    {
        var resolved = ResolveProjectExecutable(start);
        if (WindowsBatchLaunch.IsBatchFile(resolved)) WindowsBatchLaunch.Configure(start, resolved, arguments);
        else
        {
            start.FileName = resolved;
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
        }
    }

    internal static string ResolveProjectExecutable(ProcessStartInfo start)
    {
        PlatformShell.RemoveParentSdkOverrides(start);
        var file = start.FileName;
        if (file.IndexOfAny(['/', '\\']) >= 0 && !Path.IsPathFullyQualified(file))
            file = BackgroundShellTools.ResolveUnder(start.WorkingDirectory, PhysicalPathIdentity.Resolve(Path.GetFullPath(file, start.WorkingDirectory)));
        start.Environment.TryGetValue("PATH", out var path);
        start.Environment.TryGetValue("PATHEXT", out var extensions);
        var search = EditorEnvironment.Current() with { PathVariable = path, PathExt = extensions };
        var resolved = EditorCommandResolver.FindOnPath(file, search);
        if (resolved is null && (OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst()) && file.IndexOfAny(['/', '\\']) < 0)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var macPaths = new List<string>();
            if (!string.IsNullOrWhiteSpace(home)) macPaths.Add(Path.Combine(home, ".dotnet"));
            macPaths.Add("/usr/local/share/dotnet");
            macPaths.Add("/opt/homebrew/bin");
            macPaths.Add("/usr/local/bin");
            var expandedPath = string.IsNullOrWhiteSpace(path)
                ? string.Join(Path.PathSeparator, macPaths)
                : path + Path.PathSeparator + string.Join(Path.PathSeparator, macPaths);
            resolved = EditorCommandResolver.FindOnPath(file, search with { PathVariable = expandedPath });
            if (resolved is not null && Path.GetDirectoryName(resolved) is { Length: > 0 } dir)
            {
                start.Environment["PATH"] = string.IsNullOrWhiteSpace(path)
                    ? dir
                    : dir + Path.PathSeparator + path;
            }
        }
        if (resolved is null || !Path.IsPathFullyQualified(resolved)) throw new InvalidOperationException("The configured executable was not found.");
        return resolved;
    }

    private sealed partial class Shell
    {
        public Guid? ProjectInvocation;
        public readonly CancellationTokenSource? ProjectStop = kind == BackgroundShellKind.ProjectCommand ? new() : null;
        public readonly TaskCompletionSource? ProjectFinished = kind == BackgroundShellKind.ProjectCommand ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        public string? ProjectResult;
        public CodingTestEvidence? ProjectEvidence;

        public void MarkProjectCleanupPending()
        {
            lock (Gate)
            {
                if (_status != BackgroundShellStatus.Running) return;
                _status = BackgroundShellStatus.CleanupPending;
                Pulse();
            }
            manager.Raise(new(Owner, Id, BackgroundShellChangeKind.CleanupPending));
        }

        public bool StopProject(bool waitForCleanup = true)
        {
            lock (Gate)
            {
                if (ProjectFinished!.Task.IsCompleted) return false;
                ProjectStop!.Cancel();
            }
            if (waitForCleanup) ProjectFinished.Task.GetAwaiter().GetResult();
            else if (!ProjectFinished.Task.Wait(TimeSpan.FromSeconds(2))) MarkProjectCleanupPending();
            return true;
        }

        public void CompleteProject(int? code, string summary, CodingTestEvidence? evidence)
        {
            lock (Gate)
            {
                _status = ProjectStop!.IsCancellationRequested ? BackgroundShellStatus.Stopped : BackgroundShellStatus.Exited;
                _exitCode = code;
                _ended = DateTime.UtcNow;
                ProjectResult = summary;
                ProjectEvidence = evidence;
                Pulse();
                ProjectFinished!.TrySetResult();
                ProjectStop.Dispose();
            }
        }

        public string ProjectOutput() { lock (Gate) return Buffer.Read(0, 12_000, out _); }

        public void DrainProject(Stream output, Func<string, string> scrub)
        {
            using var reader = new StreamReader(output, Encoding.UTF8, true, 4096, leaveOpen: true);
            var chars = new char[4096];
            var line = new StringBuilder();
            bool oversized = false;
            int length;
            while ((length = reader.Read(chars, 0, chars.Length)) > 0)
                for (var i = 0; i < length; i++)
                {
                    var ch = chars[i];
                    if (ch == '\n') { Flush(); continue; }
                    if (line.Length >= 32768) oversized = true;
                    else line.Append(ch);
                }
            if (line.Length > 0) Flush();
            void Flush()
            {
                // Redact complete lines before publishing. Splitting a secret at a buffer boundary can expose it.
                var safe = oversized ? "[Long output line omitted]" : scrub(line.ToString().TrimEnd('\r'));
                lock (Gate) { Buffer.Append(safe + "\n"); Pulse(); }
                NotifyOutput();
                line.Clear();
                oversized = false;
            }
        }
    }
}
