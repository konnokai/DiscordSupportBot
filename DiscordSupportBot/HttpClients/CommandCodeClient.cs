using DiscordSupportBot.Interaction.Translate;
using System.Net.Http.Headers;

namespace DiscordSupportBot.HttpClients
{
    public enum TranslateDirection
    {
        ToZhTw,
        ToEn
    }

    public enum JevStatus
    {
        Success,
        Unauthorized,
        Failed
    }

    public sealed class JevResult
    {
        public JevResult(JevStatus status, string? lang, double worth)
        {
            Status = status;
            Lang = lang;
            Worth = worth;
        }

        public JevStatus Status { get; }
        public string? Lang { get; }
        public double Worth { get; }

        public static JevResult Failed() => new(JevStatus.Failed, null, 0);
        public static JevResult Unauthorized() => new(JevStatus.Unauthorized, null, 0);
    }

    public sealed class JevRequest
    {
        [JsonProperty("model")]
        public string Model { get; set; } = "typesafe/jev";

        [JsonProperty("state")]
        public string State { get; set; } = string.Empty;

        [JsonProperty("questions")]
        public Dictionary<string, JevQuestion> Questions { get; set; } = new();
    }

    public sealed class JevQuestion
    {
        [JsonProperty("type")]
        public string Type { get; set; } = string.Empty;

        [JsonProperty("instructions")]
        public string Instructions { get; set; } = string.Empty;

        [JsonProperty("criteria")]
        public Dictionary<string, string> Criteria { get; set; } = new();
    }

    public sealed class ChatRequest
    {
        [JsonProperty("model")]
        public string Model { get; set; } = "deepseek/deepseek-v4.1-flash";

        [JsonProperty("reasoning_effort")]
        public string ReasoningEffort { get; set; } = "low";

        [JsonProperty("max_tokens")]
        public int MaxTokens { get; set; } = 2000;

        [JsonProperty("messages")]
        public List<ChatMessageDto> Messages { get; set; } = [];
    }

    public sealed class ChatMessageDto
    {
        [JsonProperty("role")]
        public string Role { get; set; } = string.Empty;

        [JsonProperty("content")]
        public string? Content { get; set; }
    }

    public sealed class ChatResponseDto
    {
        [JsonProperty("choices")]
        public List<ChatChoiceDto>? Choices { get; set; }
    }

    public sealed class ChatChoiceDto
    {
        [JsonProperty("message")]
        public ChatReplyMessageDto? Message { get; set; }

        [JsonProperty("finish_reason")]
        public string? FinishReason { get; set; }
    }

    public sealed class ChatReplyMessageDto
    {
        // 用 string 讓 Newtonsoft 走 ReadAsString，像日期的譯文才不會被轉成 DateTime 後遺失
        [JsonProperty("content")]
        public string? Content { get; set; }
    }

    public sealed class JevResponseDto
    {
        [JsonProperty("answers")]
        public JevAnswersDto? Answers { get; set; }
    }

    public sealed class JevAnswersDto
    {
        [JsonProperty("lang")]
        public JevLangDto? Lang { get; set; }

        [JsonProperty("worth")]
        public JevWorthDto? Worth { get; set; }
    }

    public sealed class JevLangDto
    {
        [JsonProperty("choice")]
        public string? Choice { get; set; }
    }

    public sealed class JevWorthDto
    {
        [JsonProperty("noul")]
        public double? Noul { get; set; }
    }

    public class CommandCodeClient
    {
        private const string BaseUrl = "https://api.commandcode.ai/provider/v1";

        // 全程式共用連線池，避免每次建立 HttpClient 造成 socket 耗盡
        private static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private static int _unauthorizedLogged;

        private readonly string _apiKey;

        public CommandCodeClient(string apiKey)
        {
            _apiKey = (apiKey ?? string.Empty).Trim();
        }

        public static JevRequest BuildJevRequest(string maskedText)
        {
            // 參數名稱模型看不到，所以 instructions 必須把語言與佔位符規則寫完整
            var state = "<message>" + EscapeForState(maskedText ?? string.Empty) + "</message>";
            return new JevRequest
            {
                Model = "typesafe/jev",
                State = state,
                Questions = new Dictionary<string, JevQuestion>
                {
                    ["lang"] = new JevQuestion
                    {
                        Type = "choice",
                        Instructions = "Which language is this Discord message mainly written in? Placeholders like ⟦0⟧ stand for links, mentions or code and carry no language.",
                        Criteria = new Dictionary<string, string>
                        {
                            ["zh"] = "Chinese, Traditional or Simplified",
                            ["en"] = "English",
                            ["ja"] = "Japanese",
                            ["ko"] = "Korean",
                            ["other"] = "another language",
                            ["none"] = "no translatable language content, such as only laughter, emoji, a name or gibberish"
                        }
                    },
                    ["worth"] = new JevQuestion
                    {
                        Type = "noul",
                        Instructions = "Is this Discord message worth translating for readers who do not know its language?",
                        Criteria = new Dictionary<string, string>
                        {
                            ["true"] = "it carries real meaning a reader would want to understand",
                            ["false"] = "only laughter, interjections, a single name or title, a command, or gibberish"
                        }
                    }
                }
            };
        }

        public static string EscapeForState(string text)
            => text.Replace("<", "‹").Replace(">", "›").Replace("&", "＆");

        public static JevResult ParseJev(string json)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(json))
                    return JevResult.Failed();

                var dto = JsonConvert.DeserializeObject<JevResponseDto>(json);
                var choice = dto?.Answers?.Lang?.Choice;
                var worth = dto?.Answers?.Worth?.Noul;

                if (string.IsNullOrWhiteSpace(choice) || worth is null)
                    return JevResult.Failed();

                var lang = choice.Trim().ToLowerInvariant();
                if (lang is not ("zh" or "en" or "ja" or "ko" or "other" or "none"))
                    return JevResult.Failed();

                if (!double.IsFinite(worth.Value) || worth.Value < 0 || worth.Value > 1)
                    return JevResult.Failed();

                return new JevResult(JevStatus.Success, lang, worth.Value);
            }
            catch
            {
                return JevResult.Failed();
            }
        }

        public static ChatRequest BuildChatRequest(TranslateDirection dir, string userContent)
        {
            return new ChatRequest
            {
                Model = "deepseek/deepseek-v4.1-flash",
                ReasoningEffort = "low",
                MaxTokens = 2000,
                Messages =
                [
                    new ChatMessageDto
                    {
                        Role = "system",
                        Content = dir == TranslateDirection.ToEn ? TranslatePrompts.ToEn : TranslatePrompts.ToZhTw
                    },
                    new ChatMessageDto
                    {
                        Role = "user",
                        Content = userContent
                    }
                ]
            };
        }

        public static string? ParseChat(string json)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(json))
                    return null;

                var dto = JsonConvert.DeserializeObject<ChatResponseDto>(json);
                var choice = dto?.Choices?.FirstOrDefault();
                if (choice is null || choice.FinishReason != "stop")
                    return null;

                return choice.Message?.Content;
            }
            catch
            {
                return null;
            }
        }

        public async Task<JevResult> ClassifyAsync(string maskedText, string logContext = "")
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var request = BuildJevRequest(maskedText);
                using var httpRequest = CreateRequest(HttpMethod.Post, BaseUrl + "/systemone", JsonConvert.SerializeObject(request));
                using var response = await Http.SendAsync(httpRequest, cts.Token).ConfigureAwait(false);
                var statusCode = (int)response.StatusCode;

                if (statusCode is 401 or 402 or 403)
                {
                    // 未授權只記錄第一次，避免每則訊息都刷 log
                    if (Interlocked.Exchange(ref _unauthorizedLogged, 1) == 0)
                        Log.Error($"Jev 判斷未授權：status={statusCode} {logContext}");
                    return JevResult.Unauthorized();
                }

                if (!response.IsSuccessStatusCode)
                {
                    Log.Warn($"Jev 判斷失敗：status={statusCode} {logContext}");
                    return JevResult.Failed();
                }

                var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var result = ParseJev(body);
                if (result.Status == JevStatus.Success)
                    Interlocked.Exchange(ref _unauthorizedLogged, 0);
                return result;
            }
            catch (OperationCanceledException)
            {
                Log.Warn($"Jev 判斷逾時：{logContext}");
                return JevResult.Failed();
            }
            catch (Exception ex)
            {
                Log.Warn($"Jev 判斷失敗：reason={ex.GetType().Name} {logContext}");
                return JevResult.Failed();
            }
        }

        public async Task<string?> TranslateAsync(TranslateDirection dir, string userContent, string logContext = "")
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                var request = BuildChatRequest(dir, userContent);
                using var httpRequest = CreateRequest(HttpMethod.Post, BaseUrl + "/chat/completions", JsonConvert.SerializeObject(request));
                using var response = await Http.SendAsync(httpRequest, cts.Token).ConfigureAwait(false);
                var statusCode = (int)response.StatusCode;

                if (!response.IsSuccessStatusCode)
                {
                    Log.Warn($"翻譯模型呼叫失敗：status={statusCode} {logContext}");
                    return null;
                }

                var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var parsed = ParseChat(body);
                if (parsed is null)
                    Log.Warn($"翻譯模型回應不合法：status={statusCode} {logContext}");
                return parsed;
            }
            catch (OperationCanceledException)
            {
                Log.Warn($"翻譯模型呼叫逾時：{logContext}");
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn($"翻譯模型呼叫失敗：reason={ex.GetType().Name} {logContext}");
                return null;
            }
        }

        private HttpRequestMessage CreateRequest(HttpMethod method, string url, string json)
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return request;
        }
    }
}
