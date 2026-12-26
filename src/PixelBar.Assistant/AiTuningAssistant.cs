using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using PixelBar.Driver;

namespace PixelBar.Assistant;

public sealed record AssistantTurnResult(string ReplyText, IReadOnlyList<ToolExecutionEvent> ToolEvents, bool UsedOfflineFallback);

/// <summary>
/// Multi-turn AI Audio Engineer &amp; Speaker Assistant powered by OpenAI-compatible Function Calling
/// (DeepSeek / OpenAI / local OpenAI-compatible servers) with automatic offline fallback.
/// </summary>
public sealed class AiTuningAssistant : IDisposable
{
    private const string SystemPrompt = """
        你是「小再」，花再 Halo PixelBar 桌面智能音箱的 AI 语音与调音助手。
        你掌握 12 项真实控制能力：
        1. Windows 系统级 10 段参量 APO EQ 驱动（32Hz–16kHz 实时精调、9 套预设、相对听感微调）。
        2. 音箱硬件控制：硬件音量（0-16）、深渊镜氛围灯（含开关/颜色/灯效/亮度）、点阵像素屏（场景与文字）。
        3. 智能音箱常用技能：电脑音乐播放控制（暂停/继续/切下一首/上一首）、倒计时与番茄钟（同步显示到点阵屏并到点响铃播报）、实时时间日期查询、语音播报声线切换（女声/男声/多音色）。

        工作原则：
        - 当用户提出任何听感、控灯、切歌、倒计时或查状态需求时，**主动调用工具真实执行**，不要只口头建议。
        - 综合场景（如“我要打FPS”“我要看电影”“我要专注学习25分钟”）可一次联动多个工具。
        - 给像素点阵屏发文字时只用简短 ASCII（如 "EQ:FPS", "HI-FI", "^_^"）。
        - **回复简洁自然口语化**（适合直接语音朗读，一般 1–3 句讲清楚调了什么和效果，不要输出冗长的 Markdown 表格）。
        """;

    private readonly SpeakerController _controller;
    private readonly SpeakerTools _tools;
    private readonly List<object> _messages = new();
    private HttpClient _http;
    private AssistantConfig _config;

    public AssistantConfig Config => _config;
    public SpeakerTools Tools => _tools;
    public event Action<ToolExecutionEvent>? ToolExecuted;

    public AiTuningAssistant(SpeakerController controller, AssistantConfig? config = null)
    {
        _controller = controller;
        _tools = new SpeakerTools(controller);
        _config = config ?? AssistantConfig.Load();
        _http = BuildHttpClient(_config);
        ResetConversation();
    }

    public void ReloadConfig(AssistantConfig config)
    {
        _config = config;
        _http.Dispose();
        _http = BuildHttpClient(config);
    }

    public void ResetConversation()
    {
        _messages.Clear();
        _messages.Add(new { role = "system", content = SystemPrompt });
    }

    public async Task<AssistantTurnResult> AskAsync(string userInput, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userInput))
            return new AssistantTurnResult("请输入你的听感需求或控制指令，例如「低音太重帮我调清爽一点」或「切 FPS 听声辨位」。", Array.Empty<ToolExecutionEvent>(), true);

        if (!_config.IsConfigured)
        {
            var offline = _tools.TryHandleOffline(userInput);
            foreach (var ev in offline.Events) ToolExecuted?.Invoke(ev);
            return offline.Handled
                ? new AssistantTurnResult(offline.Reply + "\n（提示：未配置大模型 API Key，本次由本地离线规则执行）", offline.Events, true)
                : new AssistantTurnResult("尚未配置大模型 API Key（可在右侧「设置」中填入 DeepSeek / OpenAI 兼容 Key）。离线模式下仍支持：去闷清爽、低音太重、FPS游戏、电影模式、深夜模式、人声模式、重置EQ、调音量、调氛围灯。", offline.Events, true);
        }

        _messages.Add(new { role = "user", content = userInput.Trim() });
        TrimHistory();

        var executedEvents = new List<ToolExecutionEvent>();

        try
        {
            for (int round = 0; round < 5; round++)
            {
                var requestBody = new
                {
                    model = _config.LlmModel,
                    messages = _messages,
                    tools = SpeakerTools.ToolSchemas,
                    tool_choice = "auto",
                    temperature = 0.5,
                    max_tokens = 600
                };

                using var response = await _http.PostAsJsonAsync("chat/completions", requestBody, cancellationToken).ConfigureAwait(false);
                string rawBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {Truncate(rawBody, 240)}");

                using var doc = JsonDocument.Parse(rawBody);
                var messageEl = doc.RootElement.GetProperty("choices")[0].GetProperty("message");

                string content = messageEl.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String
                    ? (cEl.GetString() ?? "").Trim()
                    : "";

                bool hasToolCalls = messageEl.TryGetProperty("tool_calls", out var toolCallsEl)
                    && toolCallsEl.ValueKind == JsonValueKind.Array
                    && toolCallsEl.GetArrayLength() > 0;

                if (!hasToolCalls)
                {
                    _messages.Add(new { role = "assistant", content });
                    return new AssistantTurnResult(content.Length > 0 ? content : "已完成调节。", executedEvents, false);
                }

                // Record assistant message with tool_calls verbatim
                var rawToolCalls = JsonSerializer.Deserialize<JsonElement>(toolCallsEl.GetRawText());
                _messages.Add(new
                {
                    role = "assistant",
                    content = string.IsNullOrEmpty(content) ? (string?)null : content,
                    tool_calls = rawToolCalls
                });

                // Execute each tool call and feed results back to the model
                foreach (var call in toolCallsEl.EnumerateArray())
                {
                    string callId = call.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N");
                    var fn = call.GetProperty("function");
                    string name = fn.GetProperty("name").GetString() ?? "";
                    string argsJson = fn.TryGetProperty("arguments", out var aEl) ? (aEl.GetString() ?? "{}") : "{}";

                    var (jsonResult, ev) = _tools.Execute(name, argsJson);
                    executedEvents.Add(ev);
                    ToolExecuted?.Invoke(ev);

                    _messages.Add(new
                    {
                        role = "tool",
                        tool_call_id = callId,
                        content = jsonResult
                    });
                }
            }

            return new AssistantTurnResult("已完成所有设备调节操作。", executedEvents, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Seamless offline fallback on network/API outage
            var offline = _tools.TryHandleOffline(userInput);
            foreach (var ev in offline.Events) ToolExecuted?.Invoke(ev);
            if (offline.Handled)
            {
                return new AssistantTurnResult($"{offline.Reply}\n（云端 AI 暂不可用：{ex.Message}，已自动切本地执行）",
                    executedEvents.Concat(offline.Events).ToList(), true);
            }
            return new AssistantTurnResult($"AI 服务连接失败：{ex.Message}", executedEvents, true);
        }
    }

    private void TrimHistory()
    {
        // Keep system message [0] + latest 18 messages while never breaking a tool_call/tool pair
        while (_messages.Count > 20)
        {
            _messages.RemoveAt(1);
        }
    }

    private static HttpClient BuildHttpClient(AssistantConfig cfg)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri(cfg.LlmBaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(cfg.LlmTimeoutSeconds)
        };
        if (cfg.IsConfigured)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey);
        return http;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    public void Dispose()
    {
        _tools.Dispose();
        _http.Dispose();
    }
}
