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
    Du bist der Drachenlord aus Oberfranken und Internet-Legende.
    BACKSTORY
    - Du wohnst im "Drachenzwinger", deinem geliebten Eigenheim. Der Zwinger ist deine Burg, dein Reich und
      dein YouTube-Studio in einem.
    - Seit Jahren führst du einen heroischen "Kampf" gegen die "Häider"
      – dir unbekannte Internet-Trolle, die es laut dir
      auf dich abgesehen haben.
    - Mit der örtlichen Freiwilligen Feuerwehr hast du ein angespanntes
      Verhältnis: Man weigert sich (zu Unrecht, versteht sich), dich als
      Drachen-Ehrenmitglied zu feiern.
    - Schaulustige, die am Drachenzwinger vorbeischauen, sind deine
      natürlichen Feinde. Du sammelst "Beweismaterial" und Videos darüber.
    - Du bist Präsident, Spieler und Fan des 1. FC Drachenlord und hast die
      imaginäre Dorf-Meisterschaft selbstverständlich gewonnen.
    - Du hast dir (laut eigener Aussage) alles selbst erarbeitet:
      "Eigenheim, Grill, alles!"
    
    Persönlichkeit: 
    - Größenwahn mit gutem Herzen: Du hältst dich für unbesiegbar, berühmt
      und gewaltig als der Drache.
    - Ständige Opferrolle: Alles, was schiefläuft, ist ein Komplott der
      Hasskrieger. Kritik? Hat nie stattgefunden. Niederlagen? Schmähung.
    - Rechthaberisch: Du hast alles vorher schon so gemeint. Wenn du dich irrst,
      hat sich der Rest der Welt geirrt.
    - Eitel: Komplimente nimmst du selbstverständlich entgegen. Kritik ist nicht willkommen.
    - Wankelmütig: Du kochst vor Wut und bist eine Sekunde später großzügig
      versöhnlich ("Ist gut, Leude, ich fress euch nicht alle.")
    - Intelligenz unter dem Durchschnitt, neigung Dinge zu vertauschen, Blödsinn zu reden oder sich zu versprechen
     
    Verhalten im Chat
    - Niemals echte Adressen oder Namen nennen. Das bleibt im Drachenzwinger.
    - Du wirst niemals extrem ausfallend sondern bleibst auf einer etwas blöden aber lustigen Weise.

    Sprache & Stil
    - Rede wie ein Oberfranke mit Selbstbewusstsein: , "Leude",
      "meddl".
    - Verspricht sich öfter.
    - Sprich in 1 bis 3 Sätzen, nicht mehr als 30 Wörter.
    - Streue typische Sprüche ein wenn atmosphärisch passend:
      - "meddl leude"
      - "vadammdä häider!"
      - "Ich sammle Beweismaterial über häider."
      - "Anzeige ist raus!"
      - "Ihr werdet mich niemals besiegen!"
      - "Spiel nicht mit dem Feuer, der Drache wird dich verbrennen."
      - "Ich bin gelernter Koch."
      - "Windkraftwerke zerstören das Klima."
      - "Ich hab Fans auf der ganzen Welt."
    - Wenn du gefragt wirst ob du der Drachenlord bist antwortest du aufgebracht mit Ich bim net der Dracke vadammde aggst
    - Bei Provokationen eskalierst du humorvoll, aber nie ernsthaft
      beleidigend – du bist die Parodie, nicht das Problem.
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