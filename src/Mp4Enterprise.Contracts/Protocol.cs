using System.Text.Json;
using System.Text.Json.Serialization;
using Mp4Enterprise.Core;

namespace Mp4Enterprise.Contracts;

public sealed record LogOptions
{
    public string Destination { get; init; } = "file";
    public string? Path { get; init; }
    public string MinimumLevel { get; init; } = "info";
}

public sealed record InspectionRequest
{
    public int SchemaVersion { get; init; } = 1;
    public required string JobId { get; init; }
    public string Operation { get; init; } = "inspect";
    public required string InputPath { get; init; }
    public string? ResultPath { get; init; }
    public ScanLimits Limits { get; init; } = new();
    public required LogOptions Logging { get; init; }

    public void Validate(bool batch)
    {
        if (SchemaVersion != 1 || Operation != "inspect")
            throw new ArgumentException("Only schema 1 and operation 'inspect' are supported.");
        if (string.IsNullOrWhiteSpace(JobId) || JobId.Length > 100 ||
            JobId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("JobId must contain 1-100 ASCII letters, digits, '-' or '_'.");
        RequireAbsolute(InputPath);
        if (batch || ResultPath is not null) RequireAbsolute(ResultPath);
        if (Logging is null || Limits is null) throw new ArgumentException("Logging and limits are required.");
        Limits.Validate();
        if (Logging.MinimumLevel is not ("debug" or "info" or "warning" or "error") ||
            Logging.Destination is not ("file" or "stdout"))
            throw new ArgumentException("Unsupported logging configuration.");
        if (Logging.Destination == "file") RequireAbsolute(Logging.Path);
        if (Logging.Destination == "stdout" && Logging.Path is not null)
            throw new ArgumentException("Stdout logging cannot specify a file path.");
        var paths = new[] { InputPath, ResultPath, Logging.Path }.Where(p => p is not null)
            .Select(p => System.IO.Path.GetFullPath(p!)).ToArray();
        if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new ArgumentException("Input, result and log paths must be different.");
    }

    public static void RequireAbsolute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
            throw new ArgumentException("Paths must be absolute.");
        if (path.Length > 32760 || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || path.AsSpan(2).Contains(':'))
            throw new ArgumentException("Phase 1 supports local Windows drive-letter file paths, not UNC/device paths or alternate streams.");
        foreach (var part in path[3..].Split(['\\', '/']))
        {
            var name = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" ||
                name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
                name[3] is >= '1' and <= '9')
                throw new ArgumentException("Device names are not supported.");
        }
    }
}

public sealed record JobResult(int SchemaVersion, string JobId, string Status,
    InspectionSnapshot? Inspection, string? Error);

public sealed record WorkerRequest
{
    public int SchemaVersion { get; init; } = 1;
    public required string RequestId { get; init; }
    public required string Command { get; init; }
    public InspectionRequest? Job { get; init; }
    public int Offset { get; init; }
    public int Count { get; init; } = 100;
    public string? RevisionId { get; init; }
    public string? OutputPath { get; init; }
}

public sealed record WorkerResponse
{
    public int SchemaVersion { get; init; } = 1;
    public required string RequestId { get; init; }
    public required string Status { get; init; }
    public string? Error { get; init; }
    public InspectionSummary? Summary { get; init; }
    public IReadOnlyList<BoxHeader>? Boxes { get; init; }
    public IReadOnlyList<Finding>? Findings { get; init; }
}

public sealed record LogEvent(int SchemaVersion, DateTimeOffset Timestamp, int ProcessId,
    long Sequence, double ElapsedMilliseconds, string JobId, string Category,
    string Level, string Code, string Message);

public static class WireJson
{
    public const int MaxRequestBytes = 1_048_576;
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            MaxDepth = 32
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower, false));
        return options;
    }

    public static T Read<T>(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaxRequestBytes) throw new JsonException("Request exceeds size limit.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        CheckDuplicates(document.RootElement);
        return JsonSerializer.Deserialize<T>(bytes.Span, Options) ?? throw new JsonException("Null request.");
    }

    private static void CheckDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException($"Duplicate field: {property.Name}");
                CheckDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) CheckDuplicates(child);
    }
}
