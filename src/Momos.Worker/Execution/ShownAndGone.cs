using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Momos.Worker.Execution;

/// <summary>
/// Remembers in every page what appeared and went away again within seconds, such as a message that something was saved.
/// An agent looks at a page seconds after it acted, when such a message is gone, and reported that the application said nothing.
/// </summary>
internal static class ShownAndGone
{
    /// <summary>Added to every page before its own scripts.</summary>
    public const string Script =
        """
        (() => {
          const KEEP = 15000, MOST = 200;
          const since = new WeakMap(), gone = [];
          const text = n => n.nodeType === 3 ? n.data
            : n.nodeType !== 1 && n.nodeType !== 11 || /^(STYLE|SCRIPT|TEMPLATE)$/.test(n.nodeName) ? ''
            : [n.shadowRoot, ...n.childNodes].map(c => c ? text(c) : '').join(' ');
          const watch = new MutationObserver(changes => {
            for (const change of changes) {
              for (const n of change.addedNodes) since.set(n, performance.now());
              for (const n of change.removedNodes) {
                const stood = performance.now() - since.get(n);
                if (n.isConnected || !(stood < KEEP)) continue;
                const said = text(n).replace(/\s+/g, ' ').trim();
                if (said) gone.push([said.slice(0, MOST), Math.round(stood / 100) / 10]);
                if (gone.length > 50) gone.shift();
              }
            }
          });
          const all = { childList: true, subtree: true };
          watch.observe(document, all);
          const attach = Element.prototype.attachShadow;
          Element.prototype.attachShadow = function (init) { const root = attach.call(this, init); watch.observe(root, all); return root; };
          Object.defineProperty(window, '__shownAndGone', { value: () => {
            const now = text(document.documentElement).replace(/\s+/g, ' ');
            return [...new Map(gone.splice(0).filter(g => !now.includes(g[0])))].slice(-5);
          } });
        })();
        """;

    private const double Readable = 0.5;
    private const string Read = "() => window.__shownAndGone?.() ?? []";

    /// <summary>What to put before the answer of a call that looks at the page; null when nothing came and went.</summary>
    public static async Task<string?> SinceLastLookAsync(AIFunction evaluate, CancellationToken cancellationToken)
    {
        try
        {
            var answer = TracedBrowserTool.Text(await evaluate.InvokeAsync(new AIFunctionArguments { ["function"] = Read }, cancellationToken));
            var (from, to) = (answer.IndexOf('['), answer.LastIndexOf(']'));
            if (!answer.StartsWith("### Result", StringComparison.Ordinal) || from < 0 || to < from)
            {
                return null;
            }

            using var texts = JsonDocument.Parse(answer[from..(to + 1)]);
            var shown = texts.RootElement.EnumerateArray().ToList();
            var lines = shown
                .Select(t => string.Create(CultureInfo.InvariantCulture, $"- \"{t[0].GetString()}\" (for {t[1].GetDouble():0.0} s)")).ToList();
            // That a list said "no data" for a tenth of a second, before the data came, was reported.
            var blink = shown.Exists(t => t[1].GetDouble() < Readable) ? "What stood for less than half a second is no defect by itself, only if the user needed it to stay.\n" : string.Empty;
            return lines.Count == 0 ? null : $"The page showed this and took it away again before this call:\n{string.Join('\n', lines)}\n{blink}\n";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // It is an addition to an answer that is there already.
            return null;
        }
    }
}
