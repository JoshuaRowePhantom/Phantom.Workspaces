using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Phantom.Workspaces.Data.Web.Client;

namespace Phantom.Workspaces.ProcessAcceptance;

public sealed class ProcessStageDiagnostics(
    Action<string> write, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private string? stage;
    private long started;
    private bool failed;
    public bool HasFailure => this.failed;
    private readonly HashSet<Exception> failures = new(ReferenceEqualityComparer.Instance);

    public void Report(string nextStage)
    {
        if (this.failed)
            return;
        if (!Regex.IsMatch(nextStage, @"\A[a-zA-Z0-9.-]+\z"))
            throw new ArgumentException("Stage must be a diagnostic identifier.", nameof(nextStage));
        if (nextStage == this.stage)
            return;
        Complete();
        this.stage = nextStage;
        this.started = this.clock.GetTimestamp();
        write($"STAGE {this.clock.GetUtcNow():O} started {nextStage}");
    }

    public void Complete()
    {
        if (this.stage is null)
            return;
        write($"STAGE {this.clock.GetUtcNow():O} completed {this.stage} elapsed-ms "
            + $"{this.clock.GetElapsedTime(this.started).TotalMilliseconds:F0}");
        this.stage = null;
    }

    public void Fail(Exception error)
    {
        this.failures.Add(error);
        if (this.failed)
            return;
        this.failed = true;
        write($"STAGE {this.clock.GetUtcNow():O} failed {this.stage ?? "none"} elapsed-ms "
            + $"{this.clock.GetElapsedTime(this.started).TotalMilliseconds:F0} exception-type {error.GetType().Name}"
            + DescribeFailureMetadata(error));
        this.stage = null;
    }

    public static string DescribeFailureMetadata(Exception error)
    {
        var pending = new Stack<Exception>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var details = new List<string>();
        pending.Push(error);
        while (pending.Count > 0 && details.Count < 8)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
                continue;
            var detail = $"cause-{details.Count} type {current.GetType().Name} hresult {current.HResult:X8}";
            if (current is WebDataAccessRequestException request)
                detail += $" http-status {(request.StatusCode is { } status ? ((int)status).ToString() : "no-response")}";
            if (current is SocketException socket)
                detail += $" socket-code {socket.NativeErrorCode}";
            var methods = new StackTrace(current).GetFrames()
                .Take(12)
                .Select(frame => frame.GetMethod())
                .Where(method => method is not null)
                .Select(method => $"{method!.DeclaringType?.Name}.{method.Name}");
            detail += " methods " + string.Join(",", methods);
            details.Add(detail);
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.Take(8 - details.Count).Reverse())
                    pending.Push(inner);
            }
            else if (current.InnerException is { } inner)
                pending.Push(inner);
        }
        return " metadata " + string.Join(" ; ", details);
    }

    public void CaptureFailure(Exception error, ProcessStageDiagnostics cleanup)
    {
        if (this.failed || cleanup.IsCleanupFailure(error))
            return;
        this.Fail(error);
    }

    private bool IsCleanupFailure(Exception error)
        => this.failures.Contains(error)
            || error is AggregateException aggregate
            && aggregate.InnerExceptions.Count > 0
            && aggregate.InnerExceptions.All(this.IsCleanupFailure);

    public T Run<T>(string operation, Func<T> action)
    {
        this.Report(operation);
        try { return action(); }
        catch (Exception error) { this.Fail(error); throw; }
    }

    public async Task RunAsync(string operation, Func<Task> action)
    {
        this.Report(operation);
        try { await action(); }
        catch (Exception error) { this.Fail(error); throw; }
    }

    public async Task<T> RunAsync<T>(string operation, Func<Task<T>> action)
    {
        this.Report(operation);
        try { return await action(); }
        catch (Exception error) { this.Fail(error); throw; }
    }

    public static string Sanitize(string text, params string[] sensitiveValues)
    {
        foreach (var value in sensitiveValues.Where(value => !string.IsNullOrEmpty(value))
                     .OrderByDescending(value => value.Length))
        {
            text = text.Replace(value, "[redacted]", StringComparison.OrdinalIgnoreCase);
            if (Guid.TryParse(value, out var identifier))
                text = text.Replace(identifier.ToString("N"), "[entity-id]", StringComparison.OrdinalIgnoreCase);
        }
        text = Regex.Replace(text, @"\b(?:https?|wss?)://[^\s""<>]+", "[endpoint]",
            RegexOptions.IgnoreCase);
        return Regex.Replace(text,
            @"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b",
            "[entity-id]", RegexOptions.IgnoreCase);
    }

    public static void RetainRoleLogs(string fixtureDirectory, string artifactDirectory, params string[] sensitiveValues)
        => RetainEvidence(fixtureDirectory, artifactDirectory, [], sensitiveValues);

    public static void RetainEvidence(string fixtureDirectory, string artifactDirectory,
        IReadOnlyList<(string Name, string Text)> metadata, params string[] sensitiveValues)
    {
        const int maximumFiles = 12;
        const int fileBytes = 64 * 1024;
        const string notice = "[diagnostics truncated]\n";
        var files = 0;
        var omitted = false;
        Directory.CreateDirectory(artifactDirectory);
        foreach (var (name, text) in metadata)
        {
            if (!Regex.IsMatch(name, @"\A(?:prepare|caller(?:-child|-failure)?|worker(?:-child|-failure|-stop)?)-protocol\.log\z")
                && name is not ("snapshot-publication.log" or "scenario-failure.log"))
                throw new ArgumentException("Unrecognized split diagnostic metadata.", nameof(metadata));
            using var reader = new StringReader(text);
            if (!Retain(artifactDirectory, name, reader)) break;
        }
        foreach (var role in new[] { "caller", "worker", "hub" })
        {
            var source = Path.Combine(fixtureDirectory, role + "-logs");
            if (!Directory.Exists(source) || File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
                continue;
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(source, "*.log", options))
            {
                if (files == maximumFiles)
                {
                    omitted = true;
                    break;
                }
                var name = Path.GetFileName(file);
                if (Sanitize(name, sensitiveValues) != name)
                    name = $"role-log-{files}.log";
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                Retain(Path.Combine(artifactDirectory, role + "-logs"), name, reader);
            }
        }
        if (omitted)
            File.WriteAllText(Path.Combine(artifactDirectory, "retention.log"), notice);

        bool Retain(string directory, string name, TextReader reader)
        {
            if (files == maximumFiles)
            {
                omitted = true;
                return false;
            }
            files++;
            // Bound input before sanitizing, and do not publish partial records: a
            // credential or endpoint may cross the input limit.
            var input = new char[fileBytes];
            var length = reader.ReadBlock(input, 0, input.Length);
            var truncated = length == input.Length && reader.Peek() != -1;
            if (truncated)
                length = input.AsSpan(0, length).LastIndexOf('\n') + 1;
            Directory.CreateDirectory(directory);
            using var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            var remaining = fileBytes - notice.Length;
            var text = input.AsSpan(0, length);
            foreach (var line in text.Split('\n'))
            {
                if (line.Start.Value == length) break;
                var safe = Sanitize(text[line].ToString(), sensitiveValues);
                var bytes = Encoding.UTF8.GetByteCount(safe) + 1;
                if (bytes > remaining)
                {
                    truncated = true;
                    break;
                }
                writer.Write(safe);
                writer.Write('\n');
                remaining -= bytes;
            }
            if (truncated) writer.Write(notice);
            return true;
        }
    }

    public static string DescribeActiveStartup(IEnumerable<string> lines, DateTimeOffset now)
    {
        var active = new List<(string Stage, DateTimeOffset Started)>();
        foreach (var line in lines)
        {
            var fields = line.Split(' ');
            if (fields.Length < 4 || fields[0] != "STARTUP"
                || !DateTimeOffset.TryParse(fields[1], out var timestamp)
                || !Regex.IsMatch(fields[3], @"\A[a-zA-Z0-9.-]+\z"))
                continue;
            if (fields[2] == "started")
                active.Add((fields[3], timestamp));
            else if (fields[2] == "completed")
            {
                var index = active.FindLastIndex(stage => stage.Stage == fields[3]);
                if (index >= 0)
                    active.RemoveAt(index);
            }
        }
        return active.Count == 0 ? "none"
            : $"{active[^1].Stage}; active elapsed-ms {(now - active[^1].Started).TotalMilliseconds:F0}";
    }
}

public sealed class DiagnosticAsyncLifetime(
    IAsyncDisposable inner, ProcessStageDiagnostics cleanup, string stage) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        cleanup.Report(stage);
        try
        {
            await inner.DisposeAsync();
            cleanup.Complete();
        }
        catch (Exception error)
        {
            cleanup.Fail(error);
            throw;
        }
    }
}
