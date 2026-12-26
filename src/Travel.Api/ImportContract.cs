using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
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
public enum ImportSourceType { TripItCalendar, TripItApi, OwnerDocument, Synthetic }

public sealed record ImportSource(ImportSourceType Type, string Reference, DateTimeOffset CheckedAt);

public sealed record ImportField<T>(T? Value, ImportFieldStatus Status);

public sealed record ImportTime(string? LocalDate, DateTimeOffset? StartsAtUtc, DateTimeOffset? EndsAtUtc,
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
    string? RecurrenceRange = null);

public sealed record ImportDraft(ImportSource Source, IReadOnlyList<ImportItem> Items, IReadOnlyList<string> Warnings,
    IReadOnlyList<ImportDuplicate>? Duplicates = null, IReadOnlyList<string>? KnownDuplicates = null,
    string? CalendarTimeZone = null);

public sealed record ImportDuplicate(string Key, string? RecurrenceId);
