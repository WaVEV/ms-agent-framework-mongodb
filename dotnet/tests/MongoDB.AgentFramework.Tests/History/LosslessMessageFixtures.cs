using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System.Text.Json;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Messages whose numbers and text the old BsonDocument.Parse path could not keep exactly.</summary>
internal static class LosslessMessageFixtures
{
    public static ChatMessage[] Create() =>
    [
        new(ChatRole.User, "numbers")
        {
            MessageId = "numbers",
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["beyond_double"] = 9007199254740993L,
                ["min_long"] = long.MinValue,
                ["max_ulong"] = ulong.MaxValue,
                ["trailing_zero"] = 1.50m,
                ["one_point_zero"] = 1.0m,
                ["max_decimal"] = decimal.MaxValue,
                ["tiny_decimal"] = 0.0000000000000000000000000001m,
                ["negative_zero"] = -0.0,
                ["epsilon"] = double.Epsilon,
                ["sum"] = 0.1 + 0.2,
                ["big_double"] = 1e300,
            },
        },
        new(ChatRole.User, "héllo 🌍 😀 \u0000 tab\t newline\n quote\" backslash\\")
        {
            MessageId = "text",
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["nested"] = new Dictionary<string, object?>
                {
                    ["list"] = new object?[] { 1, 2.0m, "x", null, new Dictionary<string, object?> { ["deep"] = 3.10m } },
                },
            },
        },
        new(
            ChatRole.Assistant,
            [new FunctionCallContent(
                "call-1",
                "tool",
                new Dictionary<string, object?>
                {
                    ["i"] = 1,
                    ["l"] = long.MaxValue,
                    ["d"] = 1.50m,
                    ["n"] = null,
                })])
        {
            MessageId = "call",
        },
        new(
            ChatRole.Tool,
            [new FunctionResultContent("call-1", new Dictionary<string, object?> { ["amount"] = 12345678901234567890.123456789m })])
        {
            MessageId = "result",
        },
        new(ChatRole.Assistant, new List<AIContent>()) { MessageId = "empty" },
    ];

    public static byte[] ExpectedBytes(ChatMessage message) =>
        JsonSerializer.SerializeToUtf8Bytes(message, AgentAbstractionsJsonUtilities.DefaultOptions);

    /// <summary>Compares by re-serializing with the framework's options, so number text must match exactly.</summary>
    public static void AssertExact(IReadOnlyList<ChatMessage> expected, IReadOnlyList<ChatMessage> actual)
    {
        Assert.Equal(expected.Select(m => m.MessageId), actual.Select(m => m.MessageId));
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.True(
                ExpectedBytes(expected[i]).AsSpan().SequenceEqual(ExpectedBytes(actual[i])),
                $"Message '{expected[i].MessageId}' did not read back exactly:{Environment.NewLine}" +
                $"expected {JsonSerializer.Serialize(expected[i], AgentAbstractionsJsonUtilities.DefaultOptions)}{Environment.NewLine}" +
                $"actual   {JsonSerializer.Serialize(actual[i], AgentAbstractionsJsonUtilities.DefaultOptions)}");
        }
    }
}
