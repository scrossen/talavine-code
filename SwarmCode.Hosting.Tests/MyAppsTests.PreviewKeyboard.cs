using System.Collections.Concurrent;
using System.Net;
using SwarmCode.Hosting.Projects;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Coding.Projects;

namespace SwarmCode.Hosting.Tests;

public sealed partial class MyAppsTests
{
    [InstalledPreviewChromeFact]
    public async Task Human_preview_click_type_and_Enter_submit_the_focused_form_once()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var app = App();
        using var receiver = new HttpListener();
        var endpoint = $"http://127.0.0.1:{Port()}/";
        receiver.Prefixes.Add(endpoint);
        receiver.Start();
        var states = new ConcurrentQueue<(string? Active, string? Value, string? Submits, string? Submitted)>();
        using var shutdown = new CancellationTokenSource();
        async Task ReceiveAsync()
        {
            try
            {
                while (receiver.IsListening)
                {
                    var hit = await receiver.GetContextAsync().WaitAsync(ct);
                    if (hit.Request.Url?.AbsolutePath == "/form-state")
                    {
                        var data = hit.Request.QueryString;
                        states.Enqueue((data["active"], data["value"], data["submits"], data["submitted"]));
                    }
                    hit.Response.Headers["Access-Control-Allow-Origin"] = "*";
                    hit.Response.StatusCode = 204;
                    hit.Response.Close();
                }
            }
            catch (Exception ex) when (shutdown.IsCancellationRequested && (ex is HttpListenerException or ObjectDisposedException)
                || ex is OperationCanceledException && ct.IsCancellationRequested) { }
        }
        File.WriteAllText(Path.Combine(app.Root, "page.html"), $$"""
            <!doctype html><html lang="en"><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <style>
              html { font:16px system-ui } body { margin:0 } header { height:152px }
              main { position:relative;height:850px } form { position:absolute;top:112px;left:35px }
              #human-input { display:block;width:310px;height:35px;box-sizing:border-box }
            </style>
            <header>Owned interactive checkout</header><main>
              <form id="preview-form"><label for="human-input">Human preview input</label><input id="human-input" autocomplete="off" spellcheck="false">
                <button type="submit">Submit locally</button></form>
            </main><script>
              const input = document.getElementById('human-input');
              let submissions = 0, submittedValue = '';
              function record() {
                const data = new URLSearchParams({active:document.activeElement.id,value:input.value,submits:submissions,submitted:submittedValue});
                const xhr = new XMLHttpRequest();
                xhr.open('GET', '{{endpoint}}form-state?' + data, false);
                xhr.send();
              }
              document.addEventListener('focusin', record);
              document.addEventListener('focusout', record);
              input.addEventListener('input', record);
              document.getElementById('preview-form').addEventListener('submit', event => {
                event.preventDefault();
                submissions++;
                submittedValue = input.value;
                record();
              });
            </script></html>
            """);
        var port = Port();
        Manifest(app, Worker("http", port.ToString(), "0", "page.html") with { Url = $"http://127.0.0.1:{port}/" });
        var sessions = new WorkspaceSessionCatalog(Paths);
        var task = await sessions.CreateAsync(app.Root);
        await using var runtime = Runtime();
        await using var preview = new TaskPreviewService(runtime, sessions, Paths, () => true);
        var plan = await preview.ReviewAsync(task.Id, app.Root, ct);
        var run = await preview.OpenAsync(plan, _ => Task.CompletedTask, ct);
        ITaskPreviewControl control = preview;
        var initial = await control.StateAsync(run, ct);
        var human = await control.TakeAsync(run, initial.Epoch, ct);
        Assert.Equal(TaskPreviewOwner.Human, human.Owner);
        var frame = await control.ObserveHumanAsync(run, human.Epoch, TaskPreviewViewport.Desktop, ct);

        async Task ActAndCheck(ComputerAction action, string value, int submits, string submitted)
        {
            var previous = frame;
            var receipt = await control.ActHumanAsync(run, human.Epoch, previous.ObservationId, [action], ct);
            Assert.True(receipt.Succeeded, receipt.Error);
            Assert.False(receipt.OutcomeUncertain);
            Assert.Equal(1, receipt.CompletedActions);
            frame = await control.ObserveHumanAsync(run, human.Epoch, TaskPreviewViewport.Desktop, ct);
            Assert.Equal((previous.SessionId, previous.SurfaceId), (frame.SessionId, frame.SurfaceId));
            Assert.NotEqual(previous.ObservationId, frame.ObservationId);
            Assert.Equal(("human-input", value, submits.ToString(), submitted), states.Last());
        }

        const string text = "R07 human input only";
        var receiving = ReceiveAsync();
        try
        {
            await ActAndCheck(new("click") { X = 205, Y = 285 }, "", 0, "");
            await ActAndCheck(new("type") { Text = text }, text, 0, "");
            await ActAndCheck(new("keypress") { Keys = ["Enter"] }, text, 1, text);
        }
        finally
        {
            shutdown.Cancel();
            receiver.Stop();
            await receiving;
        }
    }
}
