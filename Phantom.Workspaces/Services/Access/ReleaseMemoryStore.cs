using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Phantom.Workspaces.Llm.Interfaces.Access;

namespace Phantom.Workspaces.Services.Access;

public sealed class ReleaseMemoryStore
{
    private static readonly JsonSerializerOptions MetadataSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
    private static readonly JsonSerializerOptions SerializerOptions = new(MetadataSerializerOptions)
    {
        Converters = { new OptionalSafeContextConverter() },
    };

    private sealed class OptionalSafeContextConverter : JsonConverter<SafeApprovalContext>
    {
        public override SafeApprovalContext? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            try
            {
                var root = document.RootElement;
                var context = new SafeApprovalContext
                {
                    Provider = root.GetProperty("provider").Deserialize<CredentialProviderKind>(MetadataSerializerOptions),
                    Kind = root.GetProperty("kind").Deserialize<CredentialKind>(MetadataSerializerOptions),
                    Source = root.GetProperty("source").Deserialize<CredentialSourceKind>(MetadataSerializerOptions),
                    Origin = root.GetProperty("origin").Deserialize<CredentialUseKind>(MetadataSerializerOptions),
                    Details = ReadOrigin(root),
                };
                return context.IsValid() ? context : null;
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Optional display metadata cannot invalidate policy identity or prevent Forget.
                // The administration row explicitly renders "Details unavailable" for rejected context.
                return null;
            }
        }

        public override void Write(Utf8JsonWriter writer, SafeApprovalContext value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, MetadataSerializerOptions);

        private static SafeApprovalOrigin? ReadOrigin(JsonElement root)
        {
            if (!root.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Object) return null;
            return new SafeApprovalOrigin
            {
                Manifest = ReadPart<SafeWorkspaceEntityReference>(details, "manifest"),
                Session = ReadPart<SafeWorkspaceEntityReference>(details, "session"),
                ManifestName = ReadPart<SafeApprovalLabel>(details, "manifestName"),
                Credential = ReadPart<SafeApprovalLabel>(details, "credential"),
                Requester = ReadPart<SafeApprovalLabel>(details, "requester"),
            }.Sanitize();
        }

        private static T? ReadPart<T>(JsonElement root, string name) where T : class
        {
            try { return root.TryGetProperty(name, out var value) ? value.Deserialize<T>(MetadataSerializerOptions) : null; }
            catch (JsonException) { return null; }
        }
    }

    public ReleaseMemoryStore(string? filePath = null)
    {
        this.FilePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Phantom.Workspaces",
            "release-memory.json");
    }

    public string FilePath { get; }
    internal Action<ReleaseMemoryFailure>? FailureObserved { get; init; }

    internal async ValueTask<IReadOnlyList<ReleaseMemoryRecord>> LoadAsync(CancellationToken cancellationToken)
    {
        var operation = "load-exists";
        Exception? observed = null;
        try
        {
            if (!File.Exists(this.FilePath))
                return Array.Empty<ReleaseMemoryRecord>();

            operation = "load-open";
            var stream = new FileStream(this.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                operation = "load-deserialize";
                var document = await JsonSerializer.DeserializeAsync<ReleaseMemoryDocument>(
                    stream, SerializerOptions, cancellationToken).ConfigureAwait(false);
                operation = "load-validate";
                if (document is null || document.Version != 1)
                    throw new JsonException("Unsupported release memory document.");

                return document.Records.Select(record => record with
                {
                    SafeContext = record.SafeContext is { } context && context.IsValid() ? context : null,
                }).ToArray();
            }
            catch (Exception error) when (this.ObserveFailure(operation, error, ref observed))
            {
                throw;
            }
            finally
            {
                operation = "load-close";
                await stream.DisposeAsync();
            }
        }
        catch (Exception error) when (this.ObserveFailure(operation, error, ref observed))
        {
            throw;
        }
    }

    internal async ValueTask SaveAsync(
        IEnumerable<ReleaseMemoryRecord> records,
        CancellationToken cancellationToken)
    {
        var operation = "save-resolve-path";
        Exception? observed = null;
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(this.FilePath))!;
            operation = "save-create-directory";
            Directory.CreateDirectory(directory);
            var stagedPath = Path.Combine(directory, $".release-memory-{Guid.NewGuid():N}.pending");
            try
            {
                operation = "save-open-staging";
                var stream = new FileStream(
                    stagedPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
                try
                {
                    operation = "save-serialize";
                    await JsonSerializer.SerializeAsync(
                        stream,
                        new ReleaseMemoryDocument { Version = 1, Records = records.ToArray() },
                        SerializerOptions,
                        cancellationToken).ConfigureAwait(false);
                    operation = "save-flush";
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (this.ObserveFailure(operation, error, ref observed))
                {
                    throw;
                }
                finally
                {
                    operation = "save-close-staging";
                    await stream.DisposeAsync();
                }

                cancellationToken.ThrowIfCancellationRequested();
                operation = "save-publish";
                File.Move(stagedPath, this.FilePath, overwrite: true);
            }
            catch (Exception error) when (this.ObserveFailure(operation, error, ref observed))
            {
                throw;
            }
            finally
            {
                operation = "save-delete-staging";
                File.Delete(stagedPath);
            }
        }
        catch (Exception error) when (this.ObserveFailure(operation, error, ref observed))
        {
            throw;
        }
    }

    private bool ObserveFailure(string operation, Exception error, ref Exception? observed)
    {
        // Observe inside async cleanup boundaries before they close/delete owned files.
        // Outer filters cover open/close/publication errors without reporting a rethrow twice.
        // Always propagate; never expose messages, paths, data, or credential contents.
        if (!ReferenceEquals(observed, error) && error is IOException or UnauthorizedAccessException or JsonException)
        {
            observed = error;
            this.FailureObserved?.Invoke(new(operation, error.GetType().FullName!, error.HResult));
        }
        return false;
    }

    private sealed record ReleaseMemoryDocument
    {
        public required int Version { get; init; }
        public required IReadOnlyList<ReleaseMemoryRecord> Records { get; init; }
    }
}

internal sealed record ReleaseMemoryFailure(string Operation, string ExceptionType, int HResult);

internal sealed record ReleaseMemoryRecord
{
    public required ReleaseMemoryIdentifier Identifier { get; init; }
    public required LogicalCredentialIdentifier LogicalIdentifier { get; init; }
    public required CredentialSourceIdentifier SourceIdentifier { get; init; }
    public CredentialAccountIdentifier? AccountIdentifier { get; init; }
    public required ReleaseMemoryScopeKind Scope { get; init; }
    public required CredentialUseFingerprint BindingFingerprint { get; init; }
    public SafeApprovalContext? SafeContext { get; init; }
}
