namespace Nealytics.Engine.Features.IngestTelemetry;

using System;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using Nealytics.Engine.Infrastructure.Serialization;

public enum IngestRejection
{
    None,
    MissingProjectId,
    MissingTenantId,
    MissingSessionId,
    MissingEventType,
    FieldTooLong,
    TimestampTooFarAhead,
    ProjectNotPermittedForKey,
    EventTypeNotPermittedForKey,
    ServerOnlyField,
    AliasWithoutIdentity,
    InvalidControlCharacter,
}

public static class IngestValidation
{
    public const int MaxIdentifierLength = 256;

    public const int MaxEventTypeLength = 128;

    public static readonly TimeSpan MaxClockSkewAhead = TimeSpan.FromHours(24);

    public static string ResolveProjectKey(HttpRequest request)
    {
        if (request.Headers.TryGetValue("X-Project-Key", out StringValues headerValues))
        {
            string? header = headerValues.ToString();
            if (!string.IsNullOrEmpty(header))
            {
                return header;
            }
        }
        if (request.QueryString.HasValue
            && request.Query.TryGetValue("k", out StringValues queryValues))
        {
            string? query = queryValues.ToString();
            if (!string.IsNullOrEmpty(query))
            {
                return query;
            }
        }
        return string.Empty;
    }

    public static string ResolveProjectKey(string? headerValue, string? queryValue)
    {
        if (!string.IsNullOrEmpty(headerValue))
        {
            return headerValue;
        }
        if (!string.IsNullOrEmpty(queryValue))
        {
            return queryValue;
        }
        return string.Empty;
    }

    public static bool IsValidPayload(GlobalTelemetryPayload? payload) =>
        Validate(payload, DateTime.UtcNow) == IngestRejection.None;

    public static IngestRejection Validate(GlobalTelemetryPayload? payload, DateTime utcNow) =>
        Validate(payload, utcNow, sessionRequired: true);

    public static IngestRejection Validate(GlobalTelemetryPayload? payload, DateTime utcNow, bool sessionRequired)
    {
        if (payload is null)
        {
            return IngestRejection.MissingProjectId;
        }

        if (string.IsNullOrEmpty(payload.ProjectId)) return IngestRejection.MissingProjectId;
        if (string.IsNullOrEmpty(payload.TenantId)) return IngestRejection.MissingTenantId;
        if (sessionRequired && string.IsNullOrEmpty(payload.SessionId)) return IngestRejection.MissingSessionId;
        if (string.IsNullOrEmpty(payload.EventType)) return IngestRejection.MissingEventType;

        if (payload.ProjectId.Length > MaxIdentifierLength
            || payload.TenantId.Length > MaxIdentifierLength
            || payload.SessionId?.Length > MaxIdentifierLength
            || payload.EventType.Length > MaxEventTypeLength
            || payload.ObjectId?.Length > MaxIdentifierLength
            || payload.UserId?.Length > MaxIdentifierLength)
        {
            return IngestRejection.FieldTooLong;
        }

        if (HasControlChar(payload.ProjectId)
            || HasControlChar(payload.TenantId)
            || HasControlChar(payload.SessionId)
            || HasControlChar(payload.EventType)
            || HasControlChar(payload.ObjectId)
            || HasControlChar(payload.UserId))
        {
            return IngestRejection.InvalidControlCharacter;
        }

        if (payload.Timestamp - utcNow > MaxClockSkewAhead)
        {
            return IngestRejection.TimestampTooFarAhead;
        }

        return IngestRejection.None;
    }

    public static bool ExceedsBodyLimit(long? contentLength, long maxBytes)
    {
        return contentLength.HasValue && contentLength.Value > maxBytes;
    }

    public static void ApplyBodyLimit(HttpContext context, long maxBytes)
    {
        IHttpMaxRequestBodySizeFeature? feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();

        if (feature is { IsReadOnly: false })
        {
            feature.MaxRequestBodySize = maxBytes;
        }
    }

    public static string Tag(IngestRejection rejection) => rejection switch
    {
        IngestRejection.MissingProjectId => "missing_project_id",
        IngestRejection.MissingTenantId => "missing_tenant_id",
        IngestRejection.MissingSessionId => "missing_session_id",
        IngestRejection.MissingEventType => "missing_event_type",
        IngestRejection.FieldTooLong => "field_too_long",
        IngestRejection.TimestampTooFarAhead => "timestamp_too_far_ahead",
        IngestRejection.ProjectNotPermittedForKey => "project_not_permitted_for_key",
        IngestRejection.EventTypeNotPermittedForKey => "event_type_not_permitted_for_key",
        IngestRejection.ServerOnlyField => "server_only_field",
        IngestRejection.AliasWithoutIdentity => "alias_without_identity",
        IngestRejection.InvalidControlCharacter => "invalid_control_character",
        _ => "none",
    };

    private static bool HasControlChar(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }
        for (int index = 0; index < value.Length; index++)
        {
            char current = value[index];
            if (current == '\0' || (char.IsControl(current) && current is not ('\n' or '\r' or '\t')))
            {
                return true;
            }
        }
        return false;
    }
}
