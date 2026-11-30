using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using SwarmCore.Coding.Computer;

namespace SwarmCore.Coding.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ChromeTabConnectionDisposalCollection
{
    public const string Name = "Chrome tab connection disposal";
}

[Collection(ChromeTabConnectionDisposalCollection.Name)]
public sealed class ChromeTabConnectionDisposalTests
{
    [Fact]
    public async Task DisposingBeforeAConnectionArrivesDoesNotLeaveAnUnobservedFault()
    {
        // Drain faults from previous tests before watching this connection's shutdown.
        Collect();
        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            foreach (var error in e.Exception.Flatten().InnerExceptions)
            {
                if (error is HttpListenerException || error is ObjectDisposedException
                    { ObjectName: "System.Net.HttpListener" or "HttpListener" })
                {
                    unobserved.Enqueue(error);
                    e.SetObserved();
                }
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            // No client ever connects; dispose right away, which is exactly when the listener's pending
            // GetContextAsync() is torn down from underneath it.
            var connection = CreateAndDisposeConnection();

            for (var i = 0; i < 20 && unobserved.IsEmpty; i++)
            {
                await Task.Delay(50);
                Collect();
            }

            Assert.False(connection.IsAlive, "The disposed connection must finish shutdown and become collectible.");
        }
        finally { TaskScheduler.UnobservedTaskException -= OnUnobserved; }

        Assert.Empty(unobserved);
    }

    // Keep the disposed connection out of the test's async state machine and JIT live locals.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndDisposeConnection()
    {
        using var browser = new ChromeDevToolsConnection();
        using var connection = new ChromeTabConnection(browser, "target-1");
        return new WeakReference(connection);
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
