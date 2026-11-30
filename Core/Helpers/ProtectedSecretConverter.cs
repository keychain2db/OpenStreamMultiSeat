using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Solo para los DTO de persistencia: DPAPI del usuario del servicio (SYSTEM).
/// Las cadenas antiguas se aceptan al leer para migrarlas; nunca se escriben en claro.
/// Un objeto distingue el formato protegido incluso si una contraseña antigua contiene su nombre.</summary>
public sealed class ProtectedSecretConverter : JsonConverter<string>
{
    private const string Format = "dpapiCurrentUser";

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString();
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Invalid protected secret.");
        using var doc = JsonDocument.ParseValue(ref reader);
        if (doc.RootElement.EnumerateObject().Count() != 1 ||
            !doc.RootElement.TryGetProperty(Format, out var blob) || blob.ValueKind != JsonValueKind.String)
            throw new JsonException("Invalid protected secret format.");
        var encrypted = blob.GetBytesFromBase64();
        var bytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (value.Length == 0) { writer.WriteStringValue(""); return; }
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            var encrypted = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            writer.WriteStartObject();
            writer.WriteBase64String(Format, encrypted);
            writer.WriteEndObject();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static bool IsLegacy(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString());
}
