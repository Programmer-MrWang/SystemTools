using System.Net;
using System.Text;
using System.Text.Json;
using SystemTools.ConfigHandlers;
using SystemTools.Services;
using SystemTools.Shared;

namespace AiCoreSmoke;

internal static partial class Program
{
    private static async Task TestEndpointPolicyAsync()
    {
        var dir = CreateTempDir("Endpoint");
        var previous = GlobalConstants.MainConfig;
        try
        {
            using var config = new MainConfigHandler(dir);
            using var service = new OpenAiCompatibleService(config);
            foreach (var address in new[] { "http://localhost:8000/", "http://[::1]/v1", "http://127.0.0.1/", "https://example.org/" })
            {
                config.Data.AiApiUrl = address;
                Assert(!config.Data.AiHttpConfirmationRequired && service.BuildEndpoint("models").AbsolutePath.EndsWith("/models"),
                    "Loopback or HTTPS was blocked.");
            }
            config.Data.AiApiUrl = "http://classroom.example/v1";
            var shown = AiEndpoint.NormalizeBaseApiUri(config.Data.AiApiUrl);
            Assert(config.Data.AiHttpConfirmationRequired, "No plaintext warning.");
            await AssertThrowsAsync<InvalidOperationException>(() =>
            {
                service.BuildEndpoint("models");
                return Task.CompletedTask;
            }, "Unconfirmed HTTP endpoint allowed.");
            Assert(config.Data.ConfirmHttpEndpoint(shown) && !config.Data.AiHttpConfirmationRequired, "Cannot accept.");
            config.Save();
            using var reopened = new MainConfigHandler(dir);
            Assert(!reopened.Data.AiHttpConfirmationRequired, "Consent lost on reload.");
            config.Data.AiApiUrl = "http://classroom.example/other";
            Assert(!config.Data.ConfirmHttpEndpoint(shown) && config.Data.AiHttpConfirmationRequired,
                "Stale approval accepted after an endpoint switch.");
            config.Data.AiApiUrl = "http://classroom.example/v1";
            Assert(config.Data.AiHttpConfirmationRequired, "Switching back restored obsolete consent.");
        }
        finally { GlobalConstants.MainConfig = previous; TryDeleteDir(dir); }
    }

    private static async Task TestProtocolLimitsAsync()
    {
        using var scenario = new ChatScenario();
        var server = scenario.Server;
        using var service = new OpenAiCompatibleService(scenario.Config, streamingTotalTimeout: TimeSpan.FromMilliseconds(250));
        var messages = new AiChatMessage[] { new("user", "test") };
        server.Handler = ctx => WriteJsonAsync(ctx.Response, """{"error":{"message":"service busy"}}""");
        foreach (var query in new Func<Task>[] { () => service.GetModelsAsync(), () => service.TestConnectionAsync(),
            () => service.CompleteChatAsync(messages) })
        {
            var ex = await AssertThrowsAsync<HttpRequestException>(query, "HTTP 200 error ignored.");
            Assert(ex.Message.Contains("service busy"), "Provider error hidden.");
        }
        server.Handler = ctx => WriteJsonAsync(ctx.Response, new string('a', 2 * 1024 * 1024 + 1));
        await AssertThrowsAsync<InvalidDataException>(() => service.GetModelsAsync(), "Oversized response accepted.");
        using var reader = new StreamReader(new LimitedResponseStream(new MemoryStream(new byte[100_000]), 4096));
        await AssertThrowsAsync<InvalidDataException>(() => reader.ReadLineAsync(), "Unterminated line bypassed limit.");
        server.Handler = async ctx =>
        {
            ctx.Response.StatusCode = 502;
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(new string('z', 400000)));
            ctx.Response.Close();
        };
        var httpError = await AssertThrowsAsync<HttpRequestException>(() => service.TestConnectionAsync(), "Missing error.");
        Assert(httpError.Message.Length < 600 && httpError.StatusCode == HttpStatusCode.BadGateway, "Unbounded error.");
        async Task Stream()
        {
            await foreach (var _ in service.StreamChatCompletionAsync(messages)) { }
        }
        server.Handler = ctx => WriteSseAsync(ctx.Response, string.Concat(Enumerable.Repeat(": keepalive\n", 514)));
        await AssertThrowsAsync<TimeoutException>(Stream, "Ignored keepalive flood.");
        server.Handler = async ctx =>
        {
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.SendChunked = true;
            for (var n = 0; n < 50; n++)
            {
                await ctx.Response.OutputStream.WriteAsync(": ping\n"u8.ToArray());
                await ctx.Response.OutputStream.FlushAsync();
                await Task.Delay(30);
            }
            ctx.Response.Close();
        };
        var deadline = await AssertThrowsAsync<TimeoutException>(Stream, "Keepalive extended deadline.");
        Assert(deadline.Message.Contains("总时限"), "Wrong timeout source.");
    }

    private static async Task TestGatewayCompatibilityAsync()
    {
        using var scenario = new ChatScenario();
        using var service = new OpenAiCompatibleService(scenario.Config);
        var messages = new AiChatMessage[] { new("user", "test") };
        var tools = new[] { new AiToolDefinition("test", "test", JsonSerializer.SerializeToElement(new { type = "object" })) };
        async Task<AiChatCompletionResult> Read()
        {
            await foreach (var item in service.StreamChatCompletionWithToolsAsync(messages, tools))
                if (item.Completion != null) return item.Completion;
            throw new Exception("No completion");
        }
        scenario.Server.Handler = ctx => WriteJsonAsync(ctx.Response, """
            {"choices":[{"delta":{"content":[{"type":"Reasoning","text":"hidden"},{"type":"refusal","refusal":"declined"}]}}]}
            {"choices":[{"delta":{},"finish_reason":"STOP"}]}
            {"choices":[],"usage":{"total_tokens":8}}
            """);
        var reply = await Read();
        Assert(reply.Content == "declined" && reply.FinishReason == "stop", "NDJSON usage or refusal mismatch.");
        const string chunks = """
            data: {"choices":[{"delta":{"tool_calls":[{"index":3,"id":"b","function":{"name":"test","arguments":"{}"}}]}}]}
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"test","arguments":"{"}}]}}]}
            data: {"choices":[{"delta":{"tool_calls":[{"function":{"arguments":"}"}}]},"finish_reason":"FUNCTION_CALL"}]}
            data: {"choices":[{"delta":{},"finish_reason":"STOP"}]}
            data: [DONE]
            """;
        scenario.Server.Handler = ctx => WriteSseAsync(ctx.Response, chunks);
        var result = await Read();
        Assert(result.FinishReason == "function_call" && result.ToolCalls?.Count == 2 &&
            result.ToolCalls.All(x => x.Arguments == "{}"), "Incomplete tool slot or lost final state.");
        foreach (var reason in new[] { "safety", "MALFORMED_FUNCTION_CALL" })
        {
            scenario.Server.Handler = ctx => WriteSseAsync(ctx.Response, chunks.Replace("FUNCTION_CALL", reason));
            await AssertThrowsAsync<InvalidDataException>(Read, "Incomplete tool request accepted.");
        }
    }
}
