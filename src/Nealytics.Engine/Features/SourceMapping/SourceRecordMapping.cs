namespace Nealytics.Engine.Features.SourceMapping;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization;

internal sealed class SourceRecordMapping
{
    private const string DimensionPrefix = "dimensions.";
    private const string MeasurePrefix = "measures.";

    private readonly SourceField[] _fields;

    private SourceRecordMapping(SourceField[] fields) => _fields = fields;

    public static SourceRecordMapping Compile(SourceMappingOptions options)
    {
        if (options.Fields is null || options.Fields.Count is < 5 or > 64)
        {
            throw new InvalidOperationException("Source mapping requires 5–64 field bindings.");
        }
        SourceField[] compiledFields = new SourceField[options.Fields.Count];
        bool[] presentRequired = new bool[5];
        int index = 0;
        foreach (KeyValuePair<string, SourceFieldOptions> entry in options.Fields)
        {
            SourceField compiled = CompileField(entry.Key, entry.Value);
            TrackRequiredBinding(compiled, presentRequired);
            compiledFields[index++] = compiled;
        }
        EnsureAllRequiredPresent(presentRequired);
        return new SourceRecordMapping(compiledFields);
    }

    public GlobalTelemetryPayload Read(JsonElement root, int textByteLimit)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Source mapping requires a JSON object.");
        }
        return Read(new JsonSourceValues(root), textByteLimit);
    }

    public GlobalTelemetryPayload Read(
        IReadOnlyDictionary<string, int> columns, IReadOnlyList<string> cells, int textByteLimit) =>
        Read(new ColumnSourceValues(columns, cells), textByteLimit);

    private static SourceField CompileField(string target, SourceFieldOptions field)
    {
        if (target.Length > 128 || !IsValidDeclaration(field))
        {
            throw InvalidFieldDeclaration();
        }
        foreach (string segment in field.Path)
        {
            if (string.IsNullOrEmpty(segment) || segment.Length > 128)
            {
                throw new InvalidOperationException("Source mapping paths require 1–128 character object keys.");
            }
        }
        string[] path = (string[])field.Path.Clone();
        if (target.StartsWith(DimensionPrefix, StringComparison.Ordinal))
        {
            string key = target[DimensionPrefix.Length..];
            if (key.Length == 0)
            {
                throw InvalidFieldDeclaration();
            }
            return new SourceField(SourceTargetKind.Dimension, key, path, field.Default, true);
        }
        if (target.StartsWith(MeasurePrefix, StringComparison.Ordinal))
        {
            string key = target[MeasurePrefix.Length..];
            if (key.Length == 0)
            {
                throw InvalidFieldDeclaration();
            }
            return new SourceField(SourceTargetKind.Measure, key, path, field.Default, true);
        }
        if (!TryClassifyEnvelopeTarget(target, out SourceTargetKind kind))
        {
            throw InvalidFieldDeclaration();
        }
        return new SourceField(kind, target, path, field.Default, false);
    }

    private static InvalidOperationException InvalidFieldDeclaration() =>
        new InvalidOperationException("Source mapping contains an invalid field declaration.");

    private static InvalidOperationException MissingRequiredBindings() =>
        new InvalidOperationException("Source mapping requires explicit identity/time paths and project, tenant and event bindings.");

    private static bool TryClassifyEnvelopeTarget(string target, out SourceTargetKind kind)
    {
        switch (target)
        {
            case "eventId":
                kind = SourceTargetKind.EventId;
                return true;
            case "timestamp":
                kind = SourceTargetKind.Timestamp;
                return true;
            case "projectId":
                kind = SourceTargetKind.ProjectId;
                return true;
            case "tenantId":
                kind = SourceTargetKind.TenantId;
                return true;
            case "eventType":
                kind = SourceTargetKind.EventType;
                return true;
            case "sessionId":
                kind = SourceTargetKind.SessionId;
                return true;
            case "userId":
                kind = SourceTargetKind.UserId;
                return true;
            case "objectId":
                kind = SourceTargetKind.ObjectId;
                return true;
            case "trafficClass":
                kind = SourceTargetKind.TrafficClass;
                return true;
            case "pagePath":
                kind = SourceTargetKind.PagePath;
                return true;
            case "referrer":
                kind = SourceTargetKind.Referrer;
                return true;
            case "deviceClass":
                kind = SourceTargetKind.DeviceClass;
                return true;
            case "os":
                kind = SourceTargetKind.Os;
                return true;
            case "browser":
                kind = SourceTargetKind.Browser;
                return true;
            case "country":
                kind = SourceTargetKind.Country;
                return true;
            case "metadataJson":
                kind = SourceTargetKind.MetadataJson;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    private static bool IsValidDeclaration(SourceFieldOptions? field) =>
        field is not null
        && field.Path is not null
        && field.Path.Length <= 16
        && field.Default?.Length is not > 4_096
        && (field.Path.Length > 0 || field.Default is not null);

    private static void TrackRequiredBinding(SourceField field, bool[] presentRequired)
    {
        int requiredIndex = field.Kind switch
        {
            SourceTargetKind.EventId => 0,
            SourceTargetKind.Timestamp => 1,
            SourceTargetKind.ProjectId => 2,
            SourceTargetKind.TenantId => 3,
            SourceTargetKind.EventType => 4,
            _ => -1
        };
        if (requiredIndex < 0)
        {
            return;
        }
        if (requiredIndex <= 1 && (field.Path.Length == 0 || field.Default is not null))
        {
            throw MissingRequiredBindings();
        }
        presentRequired[requiredIndex] = true;
    }

    private static void EnsureAllRequiredPresent(bool[] presentRequired)
    {
        foreach (bool present in presentRequired)
        {
            if (!present)
            {
                throw MissingRequiredBindings();
            }
        }
    }

    private GlobalTelemetryPayload Read<T>(T source, int textByteLimit) where T : struct, ISourceValues
    {
        MappedPayloadBuffer buffer = new MappedPayloadBuffer();
        int remaining = textByteLimit;
        foreach (SourceField field in _fields)
        {
            string? value = source.Read(field);
            if (value is null)
            {
                continue;
            }
            int bytes = Encoding.UTF8.GetByteCount(value);
            if (bytes > remaining)
            {
                throw new InvalidDataException("Source mapping exceeds its text byte budget.");
            }
            remaining -= bytes;
            buffer.Assign(field, value);
        }
        return buffer.BuildPayload();
    }

    private struct MappedPayloadBuffer
    {
        private string? _eventId;
        private string? _timestamp;
        private string _projectId;
        private string _tenantId;
        private string _eventType;
        private string _sessionId;
        private string? _userId;
        private string? _objectId;
        private string _trafficClass;
        private string _pagePath;
        private string _referrer;
        private string _deviceClass;
        private string _os;
        private string _browser;
        private string _country;
        private string _metadataJson;
        private readonly Dictionary<string, string> _dimensions;
        private readonly Dictionary<string, string> _measures;

        public MappedPayloadBuffer()
        {
            _projectId = string.Empty;
            _tenantId = string.Empty;
            _eventType = string.Empty;
            _sessionId = string.Empty;
            _trafficClass = string.Empty;
            _pagePath = string.Empty;
            _referrer = string.Empty;
            _deviceClass = string.Empty;
            _os = string.Empty;
            _browser = string.Empty;
            _country = string.Empty;
            _metadataJson = "{}";
            _dimensions = new Dictionary<string, string>(StringComparer.Ordinal);
            _measures = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        public void Assign(SourceField field, string value)
        {
            switch (field.Kind)
            {
                case SourceTargetKind.EventId:
                    _eventId = value;
                    break;
                case SourceTargetKind.Timestamp:
                    _timestamp = value;
                    break;
                case SourceTargetKind.ProjectId:
                    _projectId = value;
                    break;
                case SourceTargetKind.TenantId:
                    _tenantId = value;
                    break;
                case SourceTargetKind.EventType:
                    _eventType = value;
                    break;
                case SourceTargetKind.SessionId:
                    _sessionId = value;
                    break;
                case SourceTargetKind.UserId:
                    _userId = value;
                    break;
                case SourceTargetKind.ObjectId:
                    _objectId = value;
                    break;
                case SourceTargetKind.TrafficClass:
                    _trafficClass = value;
                    break;
                case SourceTargetKind.PagePath:
                    _pagePath = value;
                    break;
                case SourceTargetKind.Referrer:
                    _referrer = value;
                    break;
                case SourceTargetKind.DeviceClass:
                    _deviceClass = value;
                    break;
                case SourceTargetKind.Os:
                    _os = value;
                    break;
                case SourceTargetKind.Browser:
                    _browser = value;
                    break;
                case SourceTargetKind.Country:
                    _country = value;
                    break;
                case SourceTargetKind.MetadataJson:
                    _metadataJson = value;
                    break;
                case SourceTargetKind.Dimension:
                    _dimensions.Add(field.Key, value);
                    break;
                case SourceTargetKind.Measure:
                    _measures.Add(field.Key, value);
                    break;
            }
        }

        public readonly GlobalTelemetryPayload BuildPayload()
        {
            if (!Guid.TryParse(_eventId, out Guid eventId) || eventId == Guid.Empty)
            {
                throw new InvalidDataException(
                    "Source mapping requires a nonzero eventId and UTC-Z timestamp in the storage calendar.");
            }
            if (!DateTime.TryParseExact(_timestamp, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTime timestamp) || timestamp.Year is < 1900 or > 2299)
            {
                throw new InvalidDataException(
                    "Source mapping requires a nonzero eventId and UTC-Z timestamp in the storage calendar.");
            }
            return new GlobalTelemetryPayload
            {
                EventId = eventId,
                Timestamp = timestamp,
                ProjectId = _projectId,
                TenantId = _tenantId,
                EventType = _eventType,
                SessionId = _sessionId,
                UserId = _userId,
                ObjectId = _objectId,
                TrafficClass = _trafficClass,
                PagePath = _pagePath,
                Referrer = _referrer,
                DeviceClass = _deviceClass,
                Os = _os,
                Browser = _browser,
                Country = _country,
                MetadataJson = _metadataJson,
                Dimensions = _dimensions,
                Measures = _measures
            };
        }
    }
}
