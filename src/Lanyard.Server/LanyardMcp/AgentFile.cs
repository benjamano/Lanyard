using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lanyard.Mcp;

// A file in a tool's answer: text as text, a picture as a picture, anything else as an attachment
// the agent's app can save.
internal static class AgentFile
{
    public const int MaxBytes = 5 * 1024 * 1024;
    private const int MaxTextBytes = 200 * 1024;

    public static List<ContentBlock> From(string name, string contentType, byte[] content)
    {
        if (content.Length > MaxBytes)
        {
            throw new McpException($"{name} is too big to send here (over {MaxBytes / 1024 / 1024} MB). Open it in Lanyard instead.");
        }

        TextContentBlock label = new() { Text = name };
        string type = contentType.Split(';')[0].Trim().ToLowerInvariant();

        if (type is "image/png" or "image/jpeg" or "image/gif" or "image/webp")
        {
            return [label, ImageContentBlock.FromBytes(content, type)];
        }

        if ((type.StartsWith("text/", StringComparison.Ordinal) || type == "application/json") && content.Length <= MaxTextBytes)
        {
            return [label, new TextContentBlock { Text = System.Text.Encoding.UTF8.GetString(content) }];
        }

        return [label, new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(content, $"lanyard://files/{Uri.EscapeDataString(name)}", type) }];
    }
}
