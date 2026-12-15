using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lumi.Models;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppData))]
[JsonSerializable(typeof(Chat))]
[JsonSerializable(typeof(List<Chat>))]
[JsonSerializable(typeof(ChatTag))]
[JsonSerializable(typeof(List<ChatTag>))]
[JsonSerializable(typeof(UserSettings))]
[JsonSerializable(typeof(JsonDocument))]
[JsonSerializable(typeof(List<ChatMessage>))]
[JsonSerializable(typeof(List<McpServer>))]
[JsonSerializable(typeof(List<BackgroundJob>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Services.UIAutomationStep[]))]
[JsonSerializable(typeof(Microsoft.Copilot.ToolResultAIContent))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(ByokEndpoint))]
[JsonSerializable(typeof(List<ByokEndpoint>))]
[JsonSerializable(typeof(ByokModel))]
[JsonSerializable(typeof(List<ByokModel>))]
[JsonSerializable(typeof(Dictionary<System.Guid, string>))]
internal partial class AppDataJsonContext : JsonSerializerContext;
