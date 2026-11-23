using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemoteOps.Cloud;

public sealed record LlmReply(JsonObject Message, JsonObject? Usage);

public sealed class LlmException(string message) : Exception(message);

/// <summary>
/// OpenAI 兼容的 Chat Completions 客户端，适用于 DeepSeek 官方 API 和自己部署的模型（vLLM、SGLang 等）。
/// 注意：DeepSeek 思考模式下带工具调用时，必须把模型返回的完整 assistant 消息（含 reasoning_content）
/// 原样放回后续请求，否则会返回 400。所以这里返回整条消息，由调用方直接追加到历史里。
/// </summary>
public sealed class LlmClient(HttpClient http)
{
    private const int MaxAttempts = 3;

    /// <summary>options 由调用方按站点决定（站点可以覆盖全局模型配置）。HttpClient 本身不设超时，按 options 控制。</summary>
    public async Task<LlmReply> ChatAsync(LlmOptions options, JsonArray messages, JsonArray tools, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = options.Model,
            ["messages"] = messages.DeepClone(),
        };
        if (tools.Count > 0)
        {
            body["tools"] = tools.DeepClone();
        }

        if (!string.IsNullOrWhiteSpace(options.Thinking))
        {
            body["thinking"] = new JsonObject { ["type"] = options.Thinking };
        }

        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
        {
            body["reasoning_effort"] = options.ReasoningEffort;
        }

        string json = body.ToJsonString(ContextManager.Json);
        string url = options.BaseUrl.TrimEnd('/') + "/chat/completions";
        string? apiKey = string.IsNullOrWhiteSpace(options.ApiKeyEnv) ? null : Environment.GetEnvironmentVariable(options.ApiKeyEnv);

        for (int attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, timeout.Token);
            }
            catch (HttpRequestException) when (attempt < MaxAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
                continue;
            }
            catch (HttpRequestException ex)
            {
                throw new LlmException("无法连接大模型接口：" + ex.Message);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new LlmException($"调用大模型超时（{options.TimeoutSeconds} 秒）。");
            }

            using (response)
            {
                string text;
                try
                {
                    text = await response.Content.ReadAsStringAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new LlmException($"调用大模型超时（{options.TimeoutSeconds} 秒）。");
                }

                if (IsRetryable(response.StatusCode) && attempt < MaxAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new LlmException($"大模型接口返回 HTTP {(int)response.StatusCode}：{Shorten(text)}");
                }

                JsonObject root;
                try
                {
                    root = JsonNode.Parse(text)?.AsObject() ?? throw new LlmException("大模型返回了空响应。");
                }
                catch (JsonException)
                {
                    throw new LlmException("大模型返回的不是合法 JSON：" + Shorten(text));
                }

                JsonNode? message = root["choices"]?[0]?["message"];
                if (message is not JsonObject messageObject)
                {
                    throw new LlmException("大模型响应里没有 message：" + Shorten(text));
                }

                // DeepClone 让消息脱离原来的父节点，才能加入会话历史。
                return new LlmReply(messageObject.DeepClone().AsObject(), root["usage"]?.DeepClone() as JsonObject);
            }
        }
    }

    private static bool IsRetryable(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static string Shorten(string text) => text.Length <= 800 ? text : text[..800] + "…";
}
