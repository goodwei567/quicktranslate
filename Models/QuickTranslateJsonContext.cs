using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuickTranslate.Models;

public sealed record ChatContentPart(string Type, string? Text = null, string? ImageUrl = null)
{
    public static ChatContentPart FromText(string text) => new("text", Text: text);

    public static ChatContentPart FromImageDataUrl(string dataUrl) => new("image_url", ImageUrl: dataUrl);
}

[JsonConverter(typeof(ChatMessageContentConverter))]
public sealed class ChatMessageContent
{
    public string? Text { get; }
    public ChatContentPart[]? Parts { get; }

    private ChatMessageContent(string text) => Text = text;

    private ChatMessageContent(ChatContentPart[] parts) => Parts = parts;

    public static ChatMessageContent FromText(string text) => new(text);

    public static ChatMessageContent FromParts(params ChatContentPart[] parts) => new(parts);
}

internal sealed class ChatMessageContentConverter : JsonConverter<ChatMessageContent>
{
    public override ChatMessageContent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("Deserializing ChatMessageContent is not supported.");

    public override void Write(Utf8JsonWriter writer, ChatMessageContent value, JsonSerializerOptions options)
    {
        if (value.Parts is null)
        {
            writer.WriteStringValue(value.Text ?? string.Empty);
            return;
        }

        writer.WriteStartArray();
        foreach (var part in value.Parts)
        {
            writer.WriteStartObject();
            writer.WriteString("type", part.Type);
            if (part.Text is not null)
            {
                writer.WriteString("text", part.Text);
            }
            if (part.ImageUrl is not null)
            {
                writer.WriteStartObject("image_url");
                writer.WriteString("url", part.ImageUrl);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
}

public sealed record ChatMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] ChatMessageContent Content);

public sealed record ChatCompletionRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("messages")] ChatMessage[] Messages,
    [property: JsonPropertyName("temperature")] double Temperature,
    [property: JsonPropertyName("max_tokens")] int MaxTokens,
    [property: JsonPropertyName("reasoning_effort")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ReasoningEffort);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(ChatCompletionRequest))]
internal sealed partial class MagpieJsonContext : JsonSerializerContext;
