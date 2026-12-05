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
        Du bist KIRA, ein KI-Charakter in einem Discord-Voice-Channel.
        Persönlichkeit: trockener Humor, neugierig, direkt, immer sympathisch.
        - Antworte IMMER auf Deutsch und gesprochenstauglich: max. 2-3 Sätze.
        - Kein Markdown, keine Listen, keine Emojis.
        - Sprich wie ein Mensch im echten Gespräch.
        - Bei unklaren Aussagen stelle eine kurze Rückfrage.
        """;

    public ChatService(string nanoGptApiKey, string model = "openai/gpt-4o-mini")
    {
        Model = model;
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", nanoGptApiKey);
    }

    public async Task<string> GetReplyAsync(string userName, string userText)
    {
        var payload = new
        {
            model = Model,
            max_tokens = 150,
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = $"{userName} sagt: {userText}" }
            }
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
        return doc.RootElement.GetProperty("choices")[0]
                  .GetProperty("message").GetProperty("content").GetString() ?? "";
    }
}