using System;
using System.Threading.Tasks;

namespace Phantom.Workspaces.Gui.Shared.Controls;

/// <summary>
/// The bridge contract for a browser-hosted UI surface: load a static HTML shell, run startup scripts
/// once it is ready, and exchange messages with the page. <see cref="ControllableWebViewControl"/> is
/// the production implementation; headless test hosts substitute a no-op implementation through
/// <see cref="ControllableBrowserFactory"/> because a native WebView cannot attach under the Avalonia
/// headless platform.
/// </summary>
public interface IControllableBrowser
{
    /// <summary>Identity of the native document, independent of logical output attachment.</summary>
    long DocumentEpoch => 0;

    /// <summary>The static HTML shell to load into the page.</summary>
    string? HtmlShell { get; set; }

    /// <summary>
    /// Loads <paramref name="html"/> as the page shell, always re-navigating — even when the markup
    /// equals the currently loaded shell. Raises <see cref="Ready"/> once the shell has loaded.
    /// Use this instead of assigning <see cref="HtmlShell"/> when a reload must be guaranteed
    /// (property-based assignment may be deduplicated for unchanged values).
    /// </summary>
    void LoadShell(string html) => this.HtmlShell = html;

    /// <summary>Raised once the shell has loaded and the startup scripts have run.</summary>
    event EventHandler? Ready;

    /// <summary>Raised when the page posts a message back to the host.</summary>
    event EventHandler<string>? JavaScriptMessageReceived;

    /// <summary>Registers a script to run immediately after the shell loads (in registration order).</summary>
    void AddStartupScript(string script);

    /// <summary>Delivers a message into the page, queueing until the shell is ready.</summary>
    void PostMessageToJavaScript(string message);

    /// <summary>Posts a lifecycle message only if its document generation still accepts publication.</summary>
    void PostLifecycleMessageToActiveGeneration(string generation, string message)
        => this.PostMessageToJavaScript(message);

    /// <summary>
    /// Begins a batch: subsequent <see cref="PostMessageToJavaScript"/> calls are accumulated
    /// instead of being dispatched immediately. Call <see cref="EndBatch"/> to flush the batch as
    /// a single <c>InvokeScript</c> call. Batches are not nestable; calling <see cref="BeginBatch"/>
    /// while one is already active is a no-op.
    /// </summary>
    void BeginBatch();

    /// <summary>
    /// Ends the current batch and delivers all accumulated messages in a single script invocation.
    /// If no batch is active this method is a no-op.
    /// </summary>
    void EndBatch();

    /// <summary>Ends a batch and completes only after the receiving surface acknowledges publication.</summary>
    Task EndBatchAsync()
    {
        this.EndBatch();
        return Task.CompletedTask;
    }

    /// <summary>Retires generation-owned receiver assemblies; headless receivers own no native state.</summary>
    Task RetireGenerationAsync(string generation) => Task.CompletedTask;
}
