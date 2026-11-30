using System.Net;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace AppRuntimeFixture;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args[0] == "task-budget-dispatch")
        {
            var catalog = new SwarmCode.Hosting.WorkspaceSessionCatalog(SwarmCode.Hosting.SwarmCodeDataPaths.OpenExisting(args[1]));
            var charge = await catalog.AdmitChargeAsync(args[2], Guid.NewGuid(), new("fixture", "worker", "test-rate", 1), default);
            Console.WriteLine(charge!.Attempt.ToString("N"));
            await Console.Out.FlushAsync();
            await Console.In.ReadLineAsync();
            return 0;
        }
        if (args[0] == "task-owner") return await OwnerWorker.RunAsync(args[1], args[2]);
        if (args[0] == "terminal-owner") return await OwnerWorker.RunTerminalAsync(args[1], args[2]);
        if (args[0] == "terminal-descendant")
        {
            using var grandchild = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "sleep") { UseShellExecute = false })!;
            var retained = Environment.GetEnvironmentVariable("TERMINAL_TEST_DEVELOPER");
            var privateCapability = Environment.GetEnvironmentVariable("SWARMCODE_HOST_TOOLS_ATTEMPT");
            if (retained == "keep")
                await File.WriteAllTextAsync("environment-check.txt", privateCapability is null ? "filtered" : "leaked");
            await File.WriteAllTextAsync("descendants.tmp", Environment.ProcessId + " " + grandchild.Id);
            File.Move("descendants.tmp", "descendants.pid");
            await Task.Delay(TimeSpan.FromMinutes(3));
            return 0;
        }
        if (args[0] == "terminal-probe")
        {
            Console.InputEncoding = Console.OutputEncoding = Encoding.UTF8;
            var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; interrupted.TrySetResult(); };
            Console.WriteLine($"TTY={!Console.IsInputRedirected && !Console.IsOutputRedirected};READY");
            if (args.Length > 1 && args[1] == "flood")
            {
                var random = new Random(37);
                var bytes = new byte[48];
                for (var line = 0; line < 5000; line++)
                {
                    random.NextBytes(bytes);
                    Console.WriteLine(Convert.ToHexString(bytes));
                }
                Console.WriteLine("FLOOD-DONE");
                return 0;
            }
            var text = Console.ReadLine();
            Console.WriteLine($"FRAME={Console.WindowWidth}x{Console.WindowHeight};TEXT={text};✓");
            await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(45));
            Console.WriteLine("INTERRUPTED-OK");
            return 0;
        }
        if (args[0] == "exit") return int.Parse(args[1]);
        if (args[0] == "sleep") { await Task.Delay(TimeSpan.FromMinutes(5)); return 0; }
        if (args[0] == "supervise")
        {
            var start = new ProcessStartInfo(args[1]) { UseShellExecute = false };
            foreach (var argument in args.Skip(2)) start.ArgumentList.Add(argument);
            using var child = Process.Start(start)!;
            await Task.Delay(TimeSpan.FromMinutes(5));
            return 0;
        }
        if (args[0] == "write") { await File.WriteAllTextAsync(args[1], args[2]); return 0; }
        if (args[0] == "project-report")
        {
            await File.AppendAllTextAsync(args[1], "ran\n");
            await File.WriteAllTextAsync(args[2], "<testsuite tests=\"1\" failures=\"0\" errors=\"0\" skipped=\"0\"><testcase name=\"fixture\"/></testsuite>");
            Console.WriteLine("One owned test process.");
            foreach (var variable in args.Skip(3)) Console.WriteLine(variable + "=" + Environment.GetEnvironmentVariable(variable));
            return 0;
        }
        if (args[0] != "http") return 2;
        await Task.Delay(int.Parse(args[2]));
        var listener = new TcpListener(IPAddress.Loopback, int.Parse(args[1]));
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var bytes = new byte[8192];
            try
            {
                // A loopback client can preconnect and leave its socket idle. It must not reserve
                // this fixture's only request reader and block later readiness or browser reads.
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
                var count = await stream.ReadAsync(bytes, timeout.Token);
                if (count == 0) continue;
                var target = Encoding.ASCII.GetString(bytes, 0, count).Split(' ').ElementAtOrDefault(1);
                if (target == "/jump" && args.Length > 4)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {args[4]}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                    continue;
                }
                if (target?.Split('?', 2)[0] == "/fixture-unavailable")
                {
                    await stream.WriteAsync("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                    continue;
                }
                var worker = target == "/sw.js" && File.Exists("sw.js");
                var media = worker ? "application/javascript" : "text/html";
                var body = worker ? await File.ReadAllTextAsync("sw.js") : args.Length > 3 ? await File.ReadAllTextAsync(args[3])
                    : "<!doctype html><h1>SwarmCode app fixture</h1>\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {media}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}"));
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }
    }
}
