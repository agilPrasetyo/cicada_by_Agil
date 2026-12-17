using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cicada;

public static class InterviewProfile
{
    public static string Load()
    {
        try
        {
            return File.Exists(Paths.CvProfile) ? File.ReadAllText(Paths.CvProfile) : "";
        }
        catch (Exception e)
        {
            Log.Debug($"interview: failed to read cv-profile ({e.GetType().Name})");
            return "";
        }
    }

    public static void Save(string text)
    {
        try
        {
            Directory.CreateDirectory(Paths.Root);
            File.WriteAllText(Paths.CvProfile, text);
        }
        catch (Exception e)
        {
            Log.Debug($"interview: failed to save cv-profile ({e.GetType().Name})");
        }
    }
}

public static class InterviewProviders
{
    public static readonly (string Id, string Name, string? Base, string DefaultModel)[] All =
    [
        ("same", "Sama dengan AI Utama (Cicada)", null, ""),
        ("groq", "Groq (Sangat Cepat · ~0.5-1.5s)", "https://api.groq.com/openai/v1/", "llama-3.3-70b-versatile"),
        ("openrouter", "OpenRouter (Cepat)", "https://openrouter.ai/api/v1/", "google/gemini-2.0-flash-001"),
        ("gemini", "Google Gemini (OpenAI API)", "https://generativelanguage.googleapis.com/v1beta/openai/", "gemini-2.0-flash"),
        ("custom", "Custom (OpenAI-compatible)", null, ""),
    ];

    public static (string? Base, string Model) Resolve(AppSettings s) => s.InterviewAiProvider switch
    {
        "groq" => ("https://api.groq.com/openai/v1/", string.IsNullOrWhiteSpace(s.InterviewAiModel) ? "llama-3.3-70b-versatile" : s.InterviewAiModel.Trim()),
        "openrouter" => ("https://openrouter.ai/api/v1/", string.IsNullOrWhiteSpace(s.InterviewAiModel) ? "google/gemini-2.0-flash-001" : s.InterviewAiModel.Trim()),
        "gemini" => ("https://generativelanguage.googleapis.com/v1beta/openai/", string.IsNullOrWhiteSpace(s.InterviewAiModel) ? "gemini-2.0-flash" : s.InterviewAiModel.Trim()),
        "custom" => (AIProvider.CustomBase(s.InterviewAiBase), s.InterviewAiModel.Trim()),
        _ => (null, ""),
    };
}

public sealed class InterviewHelper
{
    public enum State { Idle, Thinking, Failed }

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
    readonly LingClient ling;
    readonly SessionStore store;
    readonly AppSettings settings;
    readonly AIKey? dedicatedKey;
    readonly object gate = new();
    CancellationTokenSource? inFlight;
    string? lastLineId;
    string? lastLineSrc;

    public State Status { get; private set; } = State.Idle;
    public string? Question { get; private set; }
    public string? AnswerEn { get; private set; }
    public string? MeaningId { get; private set; }
    public string? Error { get; private set; }
    public bool Locked { get; private set; }
    public string? PendingQuestion { get; private set; }
    public int GenerationId { get; private set; }
    public event Action? Changed;

    public InterviewHelper(LingClient ling, SessionStore store, AppSettings settings, AIKey? dedicatedKey = null)
    {
        this.ling = ling;
        this.store = store;
        this.settings = settings;
        this.dedicatedKey = dedicatedKey;
    }

    public bool HasDedicatedProvider => settings.InterviewAiProvider != "same";

    public void Reset()
    {
        lock (gate)
        {
            inFlight?.Cancel();
            inFlight?.Dispose();
            inFlight = null;
            lastLineId = null;
            lastLineSrc = null;
            Status = State.Idle;
            Question = null;
            AnswerEn = null;
            MeaningId = null;
            Error = null;
            Locked = false;
            PendingQuestion = null;
            GenerationId++;
        }
        Changed?.Invoke();
    }

    public void ToggleLock()
    {
        lock (gate)
        {
            Locked = !Locked;
            if (!Locked) PendingQuestion = null;
        }
        Changed?.Invoke();
    }

    public void AnswerPending(string? sessionId)
    {
        lock (gate)
        {
            Locked = false;
            PendingQuestion = null;
        }
        SuggestLatest(sessionId, "auto");
    }

    public static bool IsMeaningfulUtterance(string text)
    {
        var t = text.Trim();
        if (t.Length < 8) return false;
        var words = t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 5) return true;
        return words.Length >= 3 && t.EndsWith('?');
    }

    public void OnLineFinished(string sessionId, TranscriptLine line)
    {
        if (!settings.InterviewHelper) return;
        if (!HasDedicatedProvider && !ling.HasKey) return;
        if (line.Speaker != "them" || line.Via == "room") return;
        var text = line.Shown.Trim();
        if (!IsMeaningfulUtterance(text)) return;

        CancellationTokenSource cts;
        lock (gate)
        {
            if (lastLineId == line.Id && lastLineSrc == text) return;
            lastLineId = line.Id;
            lastLineSrc = text;
            if (Locked)
            {
                PendingQuestion = text;
                Changed?.Invoke();
                return;
            }
            inFlight?.Cancel();
            inFlight?.Dispose();
            cts = new CancellationTokenSource();
            inFlight = cts;
            Status = State.Thinking;
            Question = text;
            PendingQuestion = null;
            Error = null;
            GenerationId++;
        }
        Changed?.Invoke();
        _ = GenerateAsync(sessionId, text, "auto", debounceMs: 700, cts);
    }

    public void SuggestLatest(string? sessionId, string lengthMode = "auto")
    {
        if ((!HasDedicatedProvider && !ling.HasKey) || sessionId is null) return;
        var lines = store.Get(sessionId)?.Lines;
        var latest = lines?.LastOrDefault(l => l.Speaker == "them" && l.Via != "room");
        if (latest is null) return;
        var text = latest.Shown.Trim();
        if (text.Length == 0) return;

        CancellationTokenSource cts;
        lock (gate)
        {
            lastLineId = latest.Id;
            lastLineSrc = text;
            Locked = false;
            PendingQuestion = null;
            inFlight?.Cancel();
            inFlight?.Dispose();
            cts = new CancellationTokenSource();
            inFlight = cts;
            Status = State.Thinking;
            Question = text;
            Error = null;
            GenerationId++;
        }
        Changed?.Invoke();
        _ = GenerateAsync(sessionId, text, lengthMode, debounceMs: 0, cts);
    }

    async Task GenerateAsync(string sessionId, string latestText, string lengthMode, int debounceMs, CancellationTokenSource cts)
    {
        try
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, cts.Token);

            var lines = store.Get(sessionId)?.Lines ?? [];
            var recentList = lines.TakeLast(8).ToList();
            var recent = recentList.Select(l =>
            {
                var who = (l.Speaker == "me" || l.Via == "room") ? "Candidate" : "Interviewer";
                return $"{who}: {l.Shown}";
            });
            var context = string.Join("\n", recent);

            var lastInterviewer = recentList
                .Reverse<TranscriptLine>()
                .TakeWhile(l => l.Speaker == "them" && l.Via != "room")
                .Reverse()
                .Select(l => l.Shown.Trim())
                .Where(s => s.Length > 0);
            var combinedQuestion = string.Join(" ", lastInterviewer);
            if (string.IsNullOrWhiteSpace(combinedQuestion)) combinedQuestion = latestText;

            lock (gate)
            {
                if (inFlight != cts) return;
                Question = combinedQuestion;
            }

            var cv = InterviewProfile.Load().Trim();
            var role = string.IsNullOrWhiteSpace(settings.InterviewRole) ? "Software Engineer" : settings.InterviewRole.Trim();
            var instruction = BuildInstruction(role, cv, lengthMode);
            var content = $"Recent conversation:\n{context}\n\nLatest interviewer question/statement to respond to:\n\"{combinedQuestion}\"";

            if (HasDedicatedProvider)
            {
                await StreamDedicatedAsync(content, instruction, cts);
            }
            else
            {
                var reply = await ling.Chat(content, instruction, Priority.Translate, json: false, maxTokens: 700, timeout: 30.0, cancel: cts.Token);
                if (cts.IsCancellationRequested) return;
                var (en, id) = ParseStreamingReply(reply);
                lock (gate)
                {
                    if (inFlight != cts) return;
                    Status = State.Idle;
                    AnswerEn = en;
                    MeaningId = id;
                    Error = null;
                }
                Changed?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Debug($"interview: generate failed ({e.GetType().Name}: {e.Message})");
            lock (gate)
            {
                if (inFlight != cts) return;
                Status = State.Failed;
                Error = e.Message;
            }
            Changed?.Invoke();
        }
    }

    async Task StreamDedicatedAsync(string content, string instruction, CancellationTokenSource cts)
    {
        var (baseUrl, model) = InterviewProviders.Resolve(settings);
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException("URL provider Interview Helper belum diisi di Settings.");
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Nama model Interview Helper belum diisi di Settings.");

        var key = dedicatedKey?.Read();
        if (string.IsNullOrWhiteSpace(key) && !AIProvider.IsNearby(baseUrl))
            throw new InvalidOperationException("API key Interview Helper belum diisi di Settings.");

        var url = new Uri(new Uri(baseUrl), "chat/completions");
        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = true,
            ["max_tokens"] = 700,
            ["temperature"] = 0.4,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = instruction },
                new JsonObject { ["role"] = "user", ["content"] = content },
            },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(key))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            var errText = await resp.Content.ReadAsStringAsync(cts.Token);
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {(errText.Length > 140 ? errText[..140] : errText)}");
        }

        using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var sb = new StringBuilder();
        var lastEmit = DateTime.UtcNow;

        while (!cts.Token.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line[5..].Trim();
            if (payload == "[DONE]") break;
            if (payload.Length == 0) continue;

            try
            {
                var node = JsonNode.Parse(payload);
                var delta = node?["choices"]?[0]?["delta"]?["content"]?.GetValue<string>();
                if (string.IsNullOrEmpty(delta)) continue;
                sb.Append(delta);

                if ((DateTime.UtcNow - lastEmit).TotalMilliseconds >= 80)
                {
                    lastEmit = DateTime.UtcNow;
                    var (en, id) = ParseStreamingReply(sb.ToString());
                    lock (gate)
                    {
                        if (inFlight != cts) return;
                        AnswerEn = en;
                        MeaningId = id;
                    }
                    Changed?.Invoke();
                }
            }
            catch (JsonException) { }
        }

        var (finalEn, finalId) = ParseStreamingReply(sb.ToString());
        lock (gate)
        {
            if (inFlight != cts) return;
            Status = State.Idle;
            AnswerEn = finalEn;
            MeaningId = finalId;
            Error = null;
        }
        Changed?.Invoke();
    }

    public static string BuildInstruction(string role, string cv, string lengthMode = "auto")
    {
        var cvBlock = string.IsNullOrWhiteSpace(cv)
            ? "No CV provided yet. Give a strong, realistic answer tailored for the target role."
            : $"Candidate CV / Background (use ONLY facts from this CV when mentioning experience or projects):\n{cv}";

        var lengthRule = lengthMode switch
        {
            "short" => "LENGTH OVERRIDE (SHORT): Reply concisely in 1-2 natural spoken sentences (5-12 seconds to say). Get straight to the point.",
            "detail" => "LENGTH OVERRIDE (DETAILED): Give a thorough, well-structured answer (30-45 seconds to say) using STAR for behavioral/project questions or clear technical points.",
            _ => """
                ADAPTIVE LENGTH (match how real conversations work):
                - Greeting, small talk, confirmation, or simple yes/no/factual question -> SHORT: 1-2 natural sentences (5-12 seconds).
                - Specific technical or follow-up question -> MEDIUM: 2-3 crisp sentences with 1 concrete example (~15-25 seconds).
                - Open-ended, behavioral, or project deep-dive question -> DETAILED: structured STAR or clear technical points (~30-45 seconds).
                """,
        };

        return $$"""
            You are a real-time conversational interview copilot helping a {{role}} candidate whose English is intermediate.
            {{cvBlock}}

            {{lengthRule}}

            Conversation rules:
            - Answer ALL parts if the interviewer asked a multi-part question.
            - Continue naturally from the recent conversation history; do NOT repeat points the Candidate already just explained unless asked to elaborate.
            - Keep the English natural, clear, and easy to read aloud.
            - Do NOT invent fake companies, projects, or metrics not in the CV.
            - If the interviewer asks for personal facts, numbers, or preferences NOT in the CV (e.g., family names, exact salary, availability date, address), NEVER guess or invent them—give an honest, natural sentence template with a clear bracket placeholder like `[...]` (e.g., "My mother's name is [Your Mother's Name].").

            Reply strictly in this exact plain-text format (no markdown code fences, no JSON):
            EN: <natural spoken English answer>
            ID: <accurate Indonesian translation/meaning of the English answer>
            """;
    }

    public static (string English, string Indonesian) ParseStreamingReply(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith("{", StringComparison.Ordinal))
            return ParseReply(text);

        var enIdx = text.IndexOf("EN:", StringComparison.OrdinalIgnoreCase);
        var idIdx = text.IndexOf("\nID:", StringComparison.OrdinalIgnoreCase);
        if (idIdx < 0 && text.StartsWith("ID:", StringComparison.OrdinalIgnoreCase)) idIdx = 0;

        if (enIdx >= 0)
        {
            var startEn = enIdx + 3;
            var en = idIdx > enIdx ? text[startEn..idIdx].Trim() : text[startEn..].Trim();
            var id = idIdx > enIdx ? text[(idIdx + (text[idIdx] == '\n' ? 4 : 3))..].Trim() : "";
            return (en, id);
        }

        return (text, "");
    }

    public static (string English, string Indonesian) ParseReply(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = text.IndexOf('\n');
            if (firstNl >= 0) text = text[(firstNl + 1)..];
            if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];
            text = text.Trim();
        }
        try
        {
            var node = JsonNode.Parse(text);
            var en = node?["english"]?.GetValue<string>()?.Trim();
            var id = node?["indonesian"]?.GetValue<string>()?.Trim();
            if (!string.IsNullOrEmpty(en)) return (en, id ?? "");
        }
        catch (JsonException) { }
        return (text, "");
    }
}
