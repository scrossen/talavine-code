using Microsoft.Playwright;
using SwarmCore.Coding.Projects;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Computer;

public sealed partial class ChromeComputerSession : ITaskPreviewCheckBrowser
{
    async Task<TaskPreviewCheckObservation> ITaskPreviewCheckBrowser.AssertAsync(TaskPreviewRun run,
        TaskPreviewCheckDefinition assertion, Func<CancellationToken, Task> authorize, CancellationToken ct)
    {
        if (!Enum.TryParse<AriaRole>(assertion.Role, true, out var role) || !Enum.IsDefined(role)
            || !string.Equals(role.ToString(), assertion.Role, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Enter a recognized accessibility role such as heading, button or link.");
        var (width, height) = assertion.Viewport switch
        {
            TaskPreviewViewport.Desktop => (1280, 800), TaskPreviewViewport.Mobile => (390, 844),
            _ => throw new ArgumentOutOfRangeException(nameof(assertion))
        };
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var page = PreviewTab(run.TargetId, run.Origin).Page;
            await authorize(ct).ConfigureAwait(false);
            await page.SetViewportSizeAsync(width, height).WaitAsync(readTimeout, ct).ConfigureAwait(false);
            var document = Volatile.Read(ref _previewDocument);
            var location = page.Url;
            var match = page.GetByRole(role, new() { Name = assertion.Name, Exact = true });
            var outcome = await readLifetime!.RunAsync(BrowserReadPhase.Layout, async () =>
            {
                // Keep the actual element in a browser-owned handle. The second lookup recomputes accessibility
                // and uniqueness after asynchronous geometry delivery, including labels outside the target.
                await using var witness = await page.EvaluateHandleAsync("() => ({element:null})").ConfigureAwait(false);
                var sampled = await match.EvaluateAllAsync<string>(CheckElement,
                    new { expected = assertion.ExactText, width, height, witness, confirm = false }).ConfigureAwait(false);
                return sampled == "match"
                    ? await match.EvaluateAllAsync<string>(CheckElement,
                        new { expected = assertion.ExactText, width, height, witness, confirm = true }).ConfigureAwait(false)
                    : sampled;
            }, readTimeout, ct).ConfigureAwait(false);
            _ = PreviewTab(run.TargetId, run.Origin);
            if (document != Volatile.Read(ref _previewDocument) || location != page.Url) throw StalePoint();
            await authorize(ct).ConfigureAwait(false);
            return new(outcome == "match", outcome switch
            {
                "match" => "The visible element matched.",
                "missing" => "No element matched that role and exact name.",
                "ambiguous" => "Multiple elements matched that role and exact name.",
                "outside" => "The matching element is outside the viewport.",
                "text" => "The visible text differs.",
                "private" => "This check cannot inspect private or editable text.",
                "changed" => "The page changed while checking the element. Run the check again.",
                _ => "The element could not be verified in this viewport."
            }, document, PlaywrightComputerSurface.SafeUrl(location), TaskPreviewCheckProcedure.Hash(new Uri(location).AbsolutePath),
                assertion.Viewport, width, height, DateTimeOffset.UtcNow);
        }
        finally { gate.Release(); }
    }

    private const string CheckElement = """
        async (elements, {expected,width,height,witness,confirm}) => {
          if (window.innerWidth !== width || window.innerHeight !== height) return 'viewport';
          const privateElement = e => {
            for (let ancestor = e; ancestor; ancestor = ancestor.assignedSlot || ancestor.parentElement || ancestor.getRootNode().host)
              if (ancestor.hasAttribute('data-private')) return true;
            return !!e.querySelector('[data-private]');
          };
          const publicMatches = elements.filter(e => !privateElement(e));
          if (!publicMatches.length) return 'missing';
          if (publicMatches.length !== 1) return 'ambiguous';
          const e = publicMatches[0];
          if (confirm && witness.element !== e) return 'changed';
          if (!confirm) {
            witness.element = e;
            // IntersectionObserver includes clipping ancestors. Its result arrives on a later frame.
            // Hold on DOM mutations across that frame, including inside an enclosing shadow tree.
            let changed = false;
            const mutations = new MutationObserver(() => { changed = true; });
            try {
              for (let root = e.getRootNode(); root; root = root.host?.getRootNode())
                mutations.observe(root, {attributes:true, childList:true, characterData:true, subtree:true});
              const visible = await new Promise(resolve => {
                const observer = new IntersectionObserver(([entry]) => {
                  observer.disconnect();
                  resolve(entry.isIntersecting && entry.intersectionRect.width > 0 && entry.intersectionRect.height > 0);
                });
                observer.observe(e);
              });
              if (changed || mutations.takeRecords().length) return 'changed';
              if (!visible) return 'outside';
            } finally { mutations.disconnect(); }
          }
          if (!e.isConnected || privateElement(e)) return 'missing';
          if (!e.checkVisibility({opacityProperty:true, visibilityProperty:true})) return 'outside';
          if (expected !== null && expected !== undefined) {
            const privateFields = 'input,textarea,select,[contenteditable]';
            if (e.closest(privateFields) || e.querySelector(privateFields)) return 'private';
            if (typeof e.innerText !== 'string' || e.innerText !== expected) return 'text';
          }
          return 'match';
        }
        """;

    async Task ITaskPreviewCheckBrowser.ValidateDocumentAsync(TaskPreviewRun run, TaskPreviewCheckObservation observation, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var page = PreviewTab(run.TargetId, run.Origin).Page;
            if (observation.Document != Volatile.Read(ref _previewDocument)
                || PlaywrightComputerSurface.SafeUrl(page.Url) != observation.Location
                || page.ViewportSize?.Width != observation.Width || page.ViewportSize?.Height != observation.Height)
                throw new InvalidOperationException("The page or viewport changed during the check. Run it again.");
        }
        finally { gate.Release(); }
    }
}
