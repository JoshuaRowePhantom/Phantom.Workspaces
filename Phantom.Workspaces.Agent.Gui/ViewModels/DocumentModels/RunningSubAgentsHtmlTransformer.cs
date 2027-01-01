using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text;
using Phantom.Workspaces.Agent.Gui.ViewModels.Collections;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

/// <summary>
/// Maintains the sub-agent panel. The panel's inner node (<c>#subagent-panel-inner</c>) is rebuilt
/// inside the persistent <c>#subagent-panel-sentinel</c> shell region whenever sub-agent state
/// changes: the old inner node is removed and, while at least one entry in the sub-agent list has
/// <see cref="AgentChatCompletionState.Running"/> state, a fresh inner node is appended. Each
/// running sub-agent is rendered as a clickable row with its display name, up to
/// <see cref="MaxActivityLines"/> recent activity lines, and any running nested sub-agents as
/// indented children. An ancestry breadcrumb above the rows allows navigation to each ancestor.
/// </summary>
internal sealed class RunningSubAgentsHtmlTransformer : IDisposable
{
    internal const int MaxActivityLines = 5;

    private readonly IChatOutputHtmlSink sink;
    private readonly IReadOnlyList<IRunningSubAgentDisplay> subAgents;
    private readonly IReadOnlyList<IRunningSubAgent> ancestors;
    private readonly IRunningSubAgentDisplay? parentAgent;
    private readonly Action<Func<Action<IChatOutputHtmlSink>>>? publish;
    private readonly EventHandler? parentActivityHandler;
    private readonly EventHandler? parentCompletionStateHandler;
    private readonly Dictionary<IRunningSubAgentDisplay, EventHandler> activityHandlers = new(ReferenceEqualityComparer<IRunningSubAgentDisplay>.Instance);
    private readonly Dictionary<IRunningSubAgentDisplay, EventHandler> completionStateHandlers = new(ReferenceEqualityComparer<IRunningSubAgentDisplay>.Instance);

    public RunningSubAgentsHtmlTransformer(
        IReadOnlyList<IRunningSubAgentDisplay> subAgents,
        IReadOnlyList<IRunningSubAgent> ancestors,
        IChatOutputHtmlSink sink,
        IRunningSubAgentDisplay? parentAgent = null,
        Action<Func<Action<IChatOutputHtmlSink>>>? publish = null)
    {
        ArgumentNullException.ThrowIfNull(subAgents);
        ArgumentNullException.ThrowIfNull(ancestors);
        ArgumentNullException.ThrowIfNull(sink);

        this.sink = sink;
        this.subAgents = subAgents;
        this.ancestors = ancestors;
        this.parentAgent = parentAgent;
        this.publish = publish;

        if (subAgents is INotifyCollectionChanged notifier)
        {
            notifier.CollectionChanged += this.OnSubAgentsChanged;
        }

        if (parentAgent is not null)
        {
            this.parentActivityHandler = this.OnActivityChanged;
            this.parentCompletionStateHandler = this.OnCompletionStateChanged;
            parentAgent.ActivityChanged += this.parentActivityHandler;
            parentAgent.CompletionStateChanged += this.parentCompletionStateHandler;
        }

        this.SyncActivitySubscriptions();
        this.FullRender();
    }

    private void OnSubAgentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        this.SyncActivitySubscriptions();
        this.FullRender();
    }

    private void OnActivityChanged(object? sender, EventArgs e)
        => this.FullRender();

    private void OnCompletionStateChanged(object? sender, EventArgs e)
        => this.FullRender();

    private void SyncActivitySubscriptions()
    {
        var toRemove = this.activityHandlers.Keys.Where(k => !this.subAgents.Contains(k)).ToList();
        foreach (var agent in toRemove)
        {
            agent.ActivityChanged -= this.activityHandlers[agent];
            this.activityHandlers.Remove(agent);
            
            if (this.completionStateHandlers.TryGetValue(agent, out var completionHandler))
            {
                agent.CompletionStateChanged -= completionHandler;
                this.completionStateHandlers.Remove(agent);
            }
        }

        foreach (var agent in this.subAgents)
        {
            if (this.activityHandlers.ContainsKey(agent))
            {
                continue;
            }

            EventHandler activityHandler = this.OnActivityChanged;
            agent.ActivityChanged += activityHandler;
            this.activityHandlers[agent] = activityHandler;
            
            EventHandler completionHandler = this.OnCompletionStateChanged;
            agent.CompletionStateChanged += completionHandler;
            this.completionStateHandlers[agent] = completionHandler;
        }
    }

    private void FullRender()
    {
        if (this.publish is { } publish) publish(this.CaptureRender);
        else this.CaptureRender()(this.sink);
    }

    private Action<IChatOutputHtmlSink> CaptureRender()
    {
        var agents = this.subAgents.Where(agent => agent.CompletionState == AgentChatCompletionState.Running)
            .Select(CaptureAgent).ToArray();
        var parent = this.parentAgent is { } source ? CaptureAgent(source) : null;
        return sink => Render(sink, agents, parent);
    }

    private static AgentSnapshot CaptureAgent(IRunningSubAgentDisplay agent)
        => new(agent.AgentId, agent.DisplayName, agent.CompletionState,
            agent.RecentActivity.ToArray(), agent.SubAgents
                .Where(child => child.CompletionState == AgentChatCompletionState.Running)
                .Select(CaptureAgent).ToArray());

    private sealed record AgentSnapshot(string AgentId, string DisplayName,
        AgentChatCompletionState CompletionState, IReadOnlyList<SubAgentActivityLine> RecentActivity,
        IReadOnlyList<IRunningSubAgentDisplay> SubAgents) : IRunningSubAgentDisplay
    {
        public string Description => "";
        public event EventHandler? ActivityChanged { add { } remove { } }
        public event EventHandler? CompletionStateChanged { add { } remove { } }
    }

    private static void Render(IChatOutputHtmlSink sink,
        IReadOnlyList<IRunningSubAgentDisplay> agents, IRunningSubAgentDisplay? parent)
    {
        if (sink.SupportsCanonicalSource && sink is IChatOutputSourceSink sourceSink)
        {
            if (parent is not null)
            {
                sink.RemoveContent(ChatOutputHtmlRenderer.ParentAgentPanelInnerId);
                sourceSink.UpdateSource(ChatOutputHtmlRenderer.ParentAgentPanelSentinelId, ChatOutputUpdateLocation.Append,
                    PanelSource([parent], true));
            }
            sink.RemoveContent(ChatOutputHtmlRenderer.SubAgentPanelInnerId);
            if (agents.Any(agent => agent.CompletionState == AgentChatCompletionState.Running))
            {
                sourceSink.UpdateSource(ChatOutputHtmlRenderer.SubAgentPanelSentinelId, ChatOutputUpdateLocation.Append,
                    PanelSource(agents, false));
                sink.ScrollToBottom();
            }
            return;
        }
        RenderParentPanel(sink, parent);

        // The inner panel node is the only removable element; the sentinel wrapper is a persistent
        // shell region that is never replaced or removed. The browser swallows a Remove of a
        // missing id, so Remove-before-Append is always safe.
        sink.RemoveContent(ChatOutputHtmlRenderer.SubAgentPanelInnerId);

        var hasRunning = agents.Any(a => a.CompletionState == AgentChatCompletionState.Running);
        if (!hasRunning)
        {
            return;
        }

        sink.UpdateContent(
            ChatOutputHtmlRenderer.SubAgentPanelSentinelId,
            ChatOutputUpdateLocation.Append,
            BuildPanelHtml(agents, []));

        // Preserve automatic tail following for the independently growing activity panel.
        sink.ScrollToBottom();
    }

        private static IEnumerable<ChatOutputSourceOperation> PanelSource(
            IReadOnlyList<IRunningSubAgentDisplay> agents, bool parent)
        {
            var kind = parent ? "parent-agent" : "subagents";
            yield return new(ChatOutputSourceOperationKind.Open, "div");
            yield return new(ChatOutputSourceOperationKind.Attribute, "class", $"running-{kind}-panel");
            yield return new(ChatOutputSourceOperationKind.Attribute, "id", parent
                ? ChatOutputHtmlRenderer.ParentAgentPanelInnerId : ChatOutputHtmlRenderer.SubAgentPanelInnerId);
            yield return new(ChatOutputSourceOperationKind.Attach);
            yield return new(ChatOutputSourceOperationKind.Open, "h4");
            yield return new(ChatOutputSourceOperationKind.Attribute, "class", $"running-{kind}-header");
            yield return new(ChatOutputSourceOperationKind.Attach);
            yield return new(ChatOutputSourceOperationKind.Text, Value: parent ? "[Parent agent]" : "[Running sub-agents]");
            yield return new(ChatOutputSourceOperationKind.Close);
            foreach (var agent in agents)
                if (parent || agent.CompletionState == AgentChatCompletionState.Running)
                    foreach (var operation in RowSource(agent, 0)) yield return operation;
            yield return new(ChatOutputSourceOperationKind.Close);
        }

        private static IEnumerable<ChatOutputSourceOperation> RowSource(IRunningSubAgentDisplay agent, int depth)
        {
            yield return new(ChatOutputSourceOperationKind.Open, "div");
            yield return new(ChatOutputSourceOperationKind.Attribute, "class", "running-subagent-row");
            if (depth > 0) yield return new(ChatOutputSourceOperationKind.Attribute, "data-depth", depth.ToString(System.Globalization.CultureInfo.InvariantCulture));
            yield return new(ChatOutputSourceOperationKind.Attach);
            yield return new(ChatOutputSourceOperationKind.Open, "button");
            yield return new(ChatOutputSourceOperationKind.Attribute, "class", "running-subagent-link");
            yield return new(ChatOutputSourceOperationKind.Attribute, "data-navigate-agent-id", agent.AgentId);
            yield return new(ChatOutputSourceOperationKind.Attach);
            yield return new(ChatOutputSourceOperationKind.Text, Value: "▷ ");
            yield return new(ChatOutputSourceOperationKind.Text, Value: string.IsNullOrWhiteSpace(agent.DisplayName) ? agent.AgentId : agent.DisplayName);
            yield return new(ChatOutputSourceOperationKind.Close);
            if (agent.RecentActivity.Count > 0)
            {
                yield return new(ChatOutputSourceOperationKind.Open, "ul");
                yield return new(ChatOutputSourceOperationKind.Attribute, "class", "running-subagent-activity");
                yield return new(ChatOutputSourceOperationKind.Attach);
                foreach (var line in agent.RecentActivity)
                {
                    yield return new(ChatOutputSourceOperationKind.Open, "li");
                    yield return new(ChatOutputSourceOperationKind.Attach);
                    yield return new(ChatOutputSourceOperationKind.Text, Value: RenderActivityLine(new(line.Kind, "")));
                    var end = line.Text.IndexOfAny(['\r', '\n']);
                    yield return new(ChatOutputSourceOperationKind.Text, Value: line.Text) { Length = end < 0 ? null : end };
                    yield return new(ChatOutputSourceOperationKind.Close);
                }
                yield return new(ChatOutputSourceOperationKind.Close);
            }
            foreach (var child in agent.SubAgents)
                if (child.CompletionState == AgentChatCompletionState.Running)
                    foreach (var operation in RowSource(child, depth + 1)) yield return operation;
            yield return new(ChatOutputSourceOperationKind.Close);
        }

    private static void RenderParentPanel(IChatOutputHtmlSink sink, IRunningSubAgentDisplay? parent)
    {
        // Root agents (no parent) render nothing and emit no operations, preserving the
        // sub-agent panel's operation stream unchanged.
        if (parent is null)
        {
            return;
        }

        // The inner node is the only removable element; the sentinel wrapper is a persistent shell
        // region. Remove-before-Append is safe: the browser swallows a Remove of a missing id.
        sink.RemoveContent(ChatOutputHtmlRenderer.ParentAgentPanelInnerId);

        sink.UpdateContent(
            ChatOutputHtmlRenderer.ParentAgentPanelSentinelId,
            ChatOutputUpdateLocation.Append,
            BuildParentPanelHtml(parent));
    }

    /// <summary>
    /// Builds the full panel HTML. Exposed as <see langword="internal"/> for unit tests that
    /// verify rendered content without instantiating the transformer.
    /// </summary>
    internal static string BuildPanelHtml(
        IReadOnlyList<IRunningSubAgentDisplay> subAgents,
        IReadOnlyList<IRunningSubAgent> ancestors)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"running-subagents-panel\" id=\"").Append(ChatOutputHtmlRenderer.SubAgentPanelInnerId).Append("\">");
        sb.Append("<h4 class=\"running-subagents-header\">[Running sub-agents]</h4>");

        // Ancestor breadcrumb is now emitted unconditionally in the history container (issue #1046);
        // omit the running-panel duplicate to avoid double breadcrumbs.

        foreach (var agent in subAgents)
        {
            if (agent.CompletionState == AgentChatCompletionState.Running)
            {
                AppendSubAgentRow(sb, agent, depth: 0);
            }
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    /// <summary>
    /// Builds the parent-agent panel HTML rendered above the running sub-agents panel. Exposed as
    /// <see langword="internal"/> for unit tests. The parent's clickable link carries the parent's
    /// navigation id (its session id) in <c>data-navigate-agent-id</c>.
    /// </summary>
    internal static string BuildParentPanelHtml(IRunningSubAgentDisplay parentAgent)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"running-parent-agent-panel\" id=\"").Append(ChatOutputHtmlRenderer.ParentAgentPanelInnerId).Append("\">");
        sb.Append("<h4 class=\"running-parent-agent-header\">[Parent agent]</h4>");
        AppendSubAgentRow(sb, parentAgent, depth: 0);
        sb.Append("</div>");
        return sb.ToString();
    }

    private static void AppendBreadcrumb(StringBuilder sb, IReadOnlyList<IRunningSubAgent> ancestors)
    {
        if (ancestors.Count == 0)
        {
            return;
        }

        sb.Append("<div class=\"running-subagents-breadcrumb\">");
        for (var i = 0; i < ancestors.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(" &gt; ");
            }

            var ancestor = ancestors[i];
            var resolvedName = string.IsNullOrWhiteSpace(ancestor.DisplayName)
                ? ancestor.AgentId
                : ancestor.DisplayName;
            var label = i == 0
                ? resolvedName + " (root)"
                : i == ancestors.Count - 1
                    ? resolvedName + " (current)"
                    : resolvedName;

            sb.Append("<button class=\"running-subagent-link\" data-navigate-agent-id=\"")
              .Append(ChatOutputHtmlRenderer.HtmlEscape(ancestor.AgentId))
              .Append("\">")
              .Append(ChatOutputHtmlRenderer.HtmlEscape(label))
              .Append("</button>");
        }

        sb.Append("</div>");
    }

    private static void AppendSubAgentRow(StringBuilder sb, IRunningSubAgentDisplay agent, int depth)
    {
        if (depth > 0)
        {
            sb.Append("<div class=\"running-subagent-row\" data-depth=\"").Append(depth).Append("\">");
        }
        else
        {
            sb.Append("<div class=\"running-subagent-row\">");
        }

        var displayName = string.IsNullOrWhiteSpace(agent.DisplayName)
            ? agent.AgentId
            : agent.DisplayName;

        sb.Append("<button class=\"running-subagent-link\" data-navigate-agent-id=\"")
          .Append(ChatOutputHtmlRenderer.HtmlEscape(agent.AgentId))
          .Append("\">▷ ")
          .Append(ChatOutputHtmlRenderer.HtmlEscape(displayName))
          .Append("</button>");

        var activity = agent.RecentActivity;
        if (activity.Count > 0)
        {
            sb.Append("<ul class=\"running-subagent-activity\">");
            foreach (var line in activity)
            {
                sb.Append("<li>").Append(RenderActivityLine(line)).Append("</li>");
            }

            sb.Append("</ul>");
        }

        foreach (var subAgent in agent.SubAgents)
        {
            if (subAgent.CompletionState == AgentChatCompletionState.Running)
            {
                AppendSubAgentRow(sb, subAgent, depth + 1);
            }
        }

        sb.Append("</div>");
    }

    /// <summary>
    /// Renders a single activity line as HTML. Exposed as <see langword="internal"/> for unit tests.
    /// </summary>
    internal static string RenderActivityLine(SubAgentActivityLine line)
    {
        var text = TruncateToSingleLine(line.Text);
        return line.Kind switch
        {
            SubAgentActivityKind.ToolCall => "📖 " + ChatOutputHtmlRenderer.HtmlEscape(text),
            SubAgentActivityKind.AgentText => "💬 " + ChatOutputHtmlRenderer.HtmlEscape(text),
            SubAgentActivityKind.SubAgent => "⟳ " + ChatOutputHtmlRenderer.HtmlEscape(text),
            _ => ChatOutputHtmlRenderer.HtmlEscape(text),
        };
    }

    private static string TruncateToSingleLine(string text)
    {
        var index = text.IndexOfAny(['\r', '\n']);
        return index >= 0 ? text[..index] : text;
    }

    public void Dispose()
    {
        if (this.subAgents is INotifyCollectionChanged notifier)
        {
            notifier.CollectionChanged -= this.OnSubAgentsChanged;
        }

        if (this.parentAgent is not null)
        {
            if (this.parentActivityHandler is not null)
            {
                this.parentAgent.ActivityChanged -= this.parentActivityHandler;
            }

            if (this.parentCompletionStateHandler is not null)
            {
                this.parentAgent.CompletionStateChanged -= this.parentCompletionStateHandler;
            }
        }

        foreach (var (agent, handler) in this.activityHandlers)
        {
            agent.ActivityChanged -= handler;
        }
        
        foreach (var (agent, handler) in this.completionStateHandlers)
        {
            agent.CompletionStateChanged -= handler;
        }

        this.activityHandlers.Clear();
        this.completionStateHandlers.Clear();
    }
}
