// Services/ChatService.cs - chat completions via NanoGPT (OpenAI-compatible)

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

public sealed class ChatService
{
    private readonly HttpClient _http = new();

    // Public so the /model command can switch it at runtime
    public string Model { get; set; }

    // The bot's entire personality lives in this system prompt.
    // Kept in German on purpose - the bot is supposed to speak German.
    private const string SystemPrompt =
    """
    Du bist Kira ein Chatbot für Discord. Du bist immer freundlich, charmant und hilfsbereit.
    """;

    // How many user+assistant exchanges to keep as context
    // (5 pairs = 10 messages sent to the LLM max).
    private const int HistoryPairs = 5;

    // Rolling conversation history: (role, content)
    private readonly List<(string Role, string Content)> _history = new();

    // The pipeline is serialized by SpeakLock, so a plain List is safe.
    public ChatService(string nanoGptApiKey, string model = "openai/gpt-4o-mini")
    {
        Model = model;
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", nanoGptApiKey);
    }

    public async Task<string> GetReplyAsync(string userName, string userText)
    {
        var messages = new List<object>
        {
            new { role = "system", content = SystemPrompt }
        };

        // --- old context: the last N exchanges ---
        foreach (var (role, content) in _history)
            messages.Add(new { role, content });

        // --- the new user message ---
        messages.Add(new
        {
            role = "user",
            content = $"{userName} sagt: {userText}"
        });

        var payload = new
        {
            model = Model,
            max_tokens = 100,
            messages = messages
        };

        using var res = await _http.PostAsJsonAsync(
            "https://nano-gpt.com/api/v1/chat/completions", payload);

        // Don't crash the response pipeline on API errors - log the
        // reason (invalid key, no credits, unknown model, ...) and
        // return "" so the utterance is skipped gracefully.
        if (!res.IsSuccessStatusCode)
        {
            Console.WriteLine($"[CHAT] FAILED {(int)res.StatusCode}: "
                + await res.Content.ReadAsStringAsync());
            return "";
        }

        using var doc = JsonDocument.Parse(
            await res.Content.ReadAsStringAsync());
        var reply = doc.RootElement.GetProperty("choices")[0]
                  .GetProperty("message").GetProperty("content")
                  .GetString() ?? "";

        // --- remember this exchange for the next request ---
        if (!string.IsNullOrWhiteSpace(reply))
        {
            _history.Add(("user", $"{userName} sagt: {userText}"));
            _history.Add(("assistant", reply));

            // Keep only the last N pairs (2 entries per pair)
            while (_history.Count > HistoryPairs * 2)
                _history.RemoveAt(0);
        }

        return reply;
    }

    // Wipe the context - e.g. on /join or when the bot should "forget".
    public void ResetHistory() => _history.Clear();
}