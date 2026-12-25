namespace Phantom.Workspaces.Tests;

public sealed partial class ProcessIsolatedSplitAcceptanceTests
{
    [Fact]
    public async Task SplitDiagnosticTail_DrainsOversizedLinesAndKeepsBoundedRecentStages()
    {
        using var reader = new StringReader(new string('x', 2 * 1024 * 1024) + "\n"
            + string.Concat(Enumerable.Repeat(new string('y', 1024) + "\n", 128))
            + "STAGE 2026-12-19T20:00:00Z started repository\n");
        var tail = new DiagnosticTail();
        await tail.DrainAsync(reader, TestContext.Current.CancellationToken);
        var retained = tail.Snapshot();
        Assert.InRange(retained.Sum(line => line.Length + 1), 1, DiagnosticTail.CharacterLimit);
        Assert.All(retained, line => Assert.InRange(line.Length, 1, DiagnosticTail.LineLimit));
        Assert.StartsWith("STAGE ", retained[^1]);
        Assert.DoesNotContain(retained, line => line.Contains('x'));
    }

    private sealed class DiagnosticTail
    {
        internal const int CharacterLimit = 16 * 1024;
        internal const int LineLimit = 2048;
        private readonly Queue<string> lines = new();
        private int size;

        internal void Add(string line)
        {
            if (line.Length > LineLimit) line = "[oversized diagnostic record omitted]";
            lock (this.lines)
            {
                this.lines.Enqueue(line);
                this.size += line.Length + 1;
                while (this.size > CharacterLimit || this.lines.Count > 128)
                    this.size -= this.lines.Dequeue().Length + 1;
            }
        }

        internal string[] Snapshot()
        {
            lock (this.lines) return this.lines.ToArray();
        }

        internal async Task DrainAsync(TextReader reader, CancellationToken cancellationToken)
        {
            var chunk = new char[4096];
            var line = new char[LineLimit];
            var length = 0;
            var oversized = false;
            int read;
            while ((read = await reader.ReadAsync(chunk.AsMemory(), cancellationToken)) != 0)
            {
                for (var index = 0; index < read; index++)
                {
                    var value = chunk[index];
                    if (value == '\n')
                    {
                        Commit();
                        length = 0;
                        oversized = false;
                    }
                    else if (length < line.Length)
                        line[length++] = value;
                    else
                        oversized = true;
                }
            }
            if (length != 0) Commit();

            void Commit() => this.Add(oversized ? "[oversized diagnostic record omitted]"
                : new string(line, 0, length > 0 && line[length - 1] == '\r' ? length - 1 : length));
        }
    }
}
