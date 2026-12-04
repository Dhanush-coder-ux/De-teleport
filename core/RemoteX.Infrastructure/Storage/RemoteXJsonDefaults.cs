using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Infrastructure.Storage;

public sealed class DeviceIdJsonConverter : JsonConverter<DeviceId>
{
    public override DeviceId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? value = reader.GetString();
        if (DeviceId.TryParse(value, out var deviceId))
        {
            return deviceId;
        }

        throw new JsonException($"Invalid DeviceId '{value}' in persisted JSON.");
    }

    public override void Write(Utf8JsonWriter writer, DeviceId value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}

internal static class RemoteXJsonDefaults
{
    public static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new DeviceIdJsonConverter());
        return options;
    }
}
