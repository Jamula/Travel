using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Travel.Api;

public static class ImportContract
{
    public static string DuplicateKey(string sourceType, string sourceReference, string? recurrenceId = null)
    {
        ArgumentNullException.ThrowIfNull(sourceType);
        ArgumentNullException.ThrowIfNull(sourceReference);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(sourceType);
        Append(sourceReference);
        Append(recurrenceId ?? "");
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<ImportFieldStatus>))]
public enum ImportFieldStatus { Unverified, Suggested, Confirmed, Conflicted, Cancelled }

[JsonConverter(typeof(JsonStringEnumConverter<ImportItemKind>))]
public enum ImportItemKind { Trip, Itinerary, Flight, Lodging, GroundTransport, Unknown }

[JsonConverter(typeof(JsonStringEnumConverter<ImportSourceType>))]
public enum ImportSourceType { TripItCalendar, TripItApi, OwnerDocument, Pdf, Synthetic }

public sealed record ImportSource(ImportSourceType Type, string Reference,
    [property: JsonConverter(typeof(ImportUtcConverter))] DateTimeOffset CheckedAt);

public sealed record ImportField<T>
{
    private double? confidenceScore;

    public ImportField(T? Value, ImportFieldStatus Status, double? ConfidenceScore = null, IReadOnlyList<string>? Evidence = null)
    {
        this.Value = Value;
        this.Status = Status;
        this.ConfidenceScore = ConfidenceScore;
        this.Evidence = Evidence;
    }

    public T? Value { get; init; }
    public ImportFieldStatus Status { get; init; }
    public double? ConfidenceScore
    {
        get => confidenceScore;
        init => confidenceScore = value is null || value >= 0 && value <= 1 ? value :
            throw new ArgumentOutOfRangeException(nameof(ConfidenceScore), "Confidence must be between zero and one.");
    }
    public IReadOnlyList<string>? Evidence { get; init; }
    public ImportFieldStatus Confidence => Status;
}

public sealed record ImportTime(string? LocalDate,
    [property: JsonConverter(typeof(ImportUtcConverter))] DateTimeOffset? StartsAtUtc,
    [property: JsonConverter(typeof(ImportUtcConverter))] DateTimeOffset? EndsAtUtc,
    string? TimeZone, bool AllDay, bool Floating, string? LocalStart = null, string? LocalEnd = null,
    string? EndTimeZone = null, ImportFieldStatus? LocalDateConfidence = null,
    ImportFieldStatus? StartsAtUtcConfidence = null, ImportFieldStatus? EndsAtUtcConfidence = null,
    ImportFieldStatus? TimeZoneConfidence = null, ImportFieldStatus? AllDayConfidence = null,
    ImportFieldStatus? FloatingConfidence = null, ImportFieldStatus? LocalStartConfidence = null,
    ImportFieldStatus? LocalEndConfidence = null, ImportFieldStatus? EndTimeZoneConfidence = null);

public sealed record ImportItem(string Key, ImportItemKind Kind, ImportField<string> Title, ImportTime? Time,
    ImportField<string> Status, ImportField<string> Location, ImportField<string> Description,
    ImportField<string> Reference, string? RecurrenceId, bool Cancelled, IReadOnlyList<string> UnknownFields,
    string? RecurrenceRule = null, IReadOnlyList<string>? RecurrenceDates = null,
    IReadOnlyList<string>? ExcludedDates = null, int? Sequence = null,
    IReadOnlyDictionary<string, string[]>? UnknownValues = null, string? RecurrenceTimeZone = null,
    string? RecurrenceRange = null, IReadOnlyList<ImportRecurrenceDate>? RecurrenceDateDetails = null);

public sealed record ImportRecurrenceDate(string Field, string Value, IReadOnlyDictionary<string, string> Parameters);

public sealed record ImportDraft(ImportSource Source, IReadOnlyList<ImportItem> Items, IReadOnlyList<string> Warnings,
    IReadOnlyList<ImportDuplicate>? Duplicates = null, IReadOnlyList<string>? KnownDuplicates = null,
    string? CalendarTimeZone = null);

public sealed record ImportDuplicate(string Key, string? RecurrenceId);

public sealed class ImportUtcConverter : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeToConvert == typeof(DateTimeOffset) || typeToConvert == typeof(DateTimeOffset?);

    public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        typeToConvert == typeof(DateTimeOffset) ? new RequiredConverter() : new OptionalConverter();

    private static DateTimeOffset Read(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { } value || !value.Contains('T') ||
            !value.EndsWith('Z') && (value.Length < 6 || value[^6] is not ('+' or '-') || value[^3] != ':') ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result))
            throw new JsonException("A timestamp must include an explicit offset.");
        return result.ToUniversalTime();
    }

    private static void Write(Utf8JsonWriter writer, DateTimeOffset value) => writer.WriteStringValue(value.UtcDateTime
        .ToString(value.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
            CultureInfo.InvariantCulture));

    private sealed class RequiredConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => ImportUtcConverter.Read(ref reader);
        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) => ImportUtcConverter.Write(writer, value);
    }

    private sealed class OptionalConverter : JsonConverter<DateTimeOffset?>
    {
        public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Null ? null : ImportUtcConverter.Read(ref reader);
        public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue();
            else ImportUtcConverter.Write(writer, value.Value);
        }
    }
}
